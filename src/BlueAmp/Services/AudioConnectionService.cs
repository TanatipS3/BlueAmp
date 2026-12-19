using BlueAmp.Helpers;
using BlueAmp.Models;
using Windows.Media.Audio;

namespace BlueAmp.Services;

/// How a connect attempt ended.
public enum ConnectResult
{
    Connected,
    Failed,
    /// Cancelled by the user, or replaced by a newer attempt.
    Cancelled
}

/// Things worth telling the user about when they are not looking at the popup.
public enum ConnectionNotice
{
    /// A connect the user (or startup) asked for succeeded.
    Connected,
    /// An automatic reconnect succeeded.
    Reconnected,
    /// The connection dropped and nothing is retrying.
    Dropped,
    /// The connection dropped and automatic reconnect has started.
    DroppedReconnecting,
    /// Every automatic reconnect attempt failed.
    ReconnectFailed,
    /// A connect the user (or startup) asked for failed.
    ConnectFailed
}

/// Delays used by the connection state machine. Injectable so tests don't wait.
internal sealed class ConnectionTimings
{
    /// Increasing delays: the first retry is fast (normal drop), later retries allow
    /// the Bluetooth stack time to reinitialize after sleep/wake.
    public int[] ReconnectDelaysMs { get; init; } = [1500, 4000, 8000, 15000];

    /// Shortest time a connect attempt shows "Connecting", so the UI doesn't flicker.
    public int MinConnectMs { get; init; } = 800;

    /// A drop this recently before wake-up counts as "found dead after wake".
    public int WakeDropWindowMs { get; init; } = 30_000;

    public Func<int, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// Milliseconds on a clock that keeps counting through sleep.
    public Func<long> Now { get; init; } = () => Environment.TickCount64;
}

/// Owns the A2DP connection to the phone.
///
/// Threading: every member runs on the UI thread. Callers are UI code, awaits
/// resume on the UI thread's synchronization context, and the one callback Windows
/// raises on its own thread (the connection closing) is posted over before it
/// touches anything — so no state here needs a lock.
///
/// Cancellation: whoever creates a CancellationTokenSource disposes it when its own
/// work unwinds. Everyone else only cancels it, and always detaches it from its
/// field first — so a cancelled attempt can tell it was replaced, and stays quiet.
public class AudioConnectionService : IDisposable
{
    private readonly DiagnosticService _diag;
    private readonly IPlaybackConnectionFactory _factory;
    private readonly ConnectionTimings _timings;
    private readonly Func<string, CancellationToken, Task> _activateStream;

    private IPlaybackConnection? _connection;       // the currently active (open) connection
    private CancellationTokenSource? _sessionCts;   // lives as long as _connection does
    private CancellationTokenSource? _connectCts;   // the connect attempt in flight
    private CancellationTokenSource? _reconnectCts; // the automatic retry schedule
    private int _userConnects;                      // user-initiated attempts in flight
    private bool _disposed;

    private (string Message, string? Detail)? _lastAttemptFailure;   // why the latest retry failed

    private bool _hasWakeSnapshot;
    private BluetoothDeviceInfo? _wakeTarget;       // who to bring back after sleep
    private (BluetoothDeviceInfo Device, long At)? _lastDrop;

    /// The device whose connection is open (null when nothing is connected).
    public BluetoothDeviceInfo? ActiveDevice { get; private set; }

    /// The device a connect — manual or automatic — is currently trying to reach.
    /// Stays set for the whole retry schedule, including the waits between attempts.
    public BluetoothDeviceInfo? PendingDevice { get; private set; }

    public bool AutoReconnect { get; set; }

    /// True while the automatic retry schedule is running.
    public bool IsReconnecting => _reconnectCts is not null;

    /// True while the link is open.
    public bool IsConnected => _connection is { IsOpen: true };

    /// True once the user pressed Disconnect (or cancelled an automatic reconnect),
    /// until the next successful connect. Nothing automatic may reconnect meanwhile.
    public bool UserDisconnected { get; private set; }

    public event Action<DeviceConnectionState, string?>? StateChanged;

    /// Raised next to StateChanged with what happened, to whom, and (for failures)
    /// the translated reason. Raised on the UI thread.
    public event Action<ConnectionNotice, BluetoothDeviceInfo?, string?>? Notice;

    public AudioConnectionService(DiagnosticService diag) : this(diag, null, null, null) { }

    internal AudioConnectionService(
        DiagnosticService diag,
        IPlaybackConnectionFactory? factory,
        ConnectionTimings? timings,
        Func<string, CancellationToken, Task>? activateStream)
    {
        _diag = diag;
        _factory = factory ?? new WinRtPlaybackConnectionFactory();
        _timings = timings ?? new ConnectionTimings();

        // Some phones don't start streaming until they receive an AVRCP volume
        // command from the PC — see AudioStreamActivator.
        _activateStream = activateStream
            ?? ((name, ct) => AudioStreamActivator.ActivateAsync(name, _diag, ct));
    }

    // ── Connecting ────────────────────────────────────────────────────────────

    /// A connect the user (or app startup) asked for. It takes over from any
    /// background retry, so automatic reconnects can never undo a manual choice.
    public async Task<ConnectResult> ConnectAsync(BluetoothDeviceInfo device)
    {
        StopBackgroundRetries();
        _wakeTarget = null;   // the user chose; wake-up must not override it

        _userConnects++;
        try { return await ConnectCoreAsync(device, background: false); }
        finally { _userConnects--; }
    }

    private async Task<ConnectResult> ConnectCoreAsync(BluetoothDeviceInfo device, bool background)
    {
        var cts = new CancellationTokenSource();
        var token = cts.Token;

        var replaced = _connectCts;
        _connectCts = cts;
        replaced?.Cancel();

        PendingDevice = device;
        if (!background) Raise(DeviceConnectionState.Connecting);
        _diag.Info($"Connecting to {device.Name}…", tags: ["A2DP"]);

        IPlaybackConnection? newConn = null;
        try
        {
            newConn = _factory.TryCreate(device.Id);
            if (newConn is null)
                return AttemptFailed(device, background,
                    "Could not create audio connection. The device may not support A2DP.", null);

            // Subscribed before the link opens so a close can't slip past unseen;
            // HandleDropped ignores it until this becomes the active connection.
            newConn.Closed += OnConnectionClosed;

            var minDelay = _timings.Delay(_timings.MinConnectMs, token);
            await newConn.StartAsync(token);
            token.ThrowIfCancellationRequested();

            var openTask = newConn.OpenAsync(token);
            await Task.WhenAll(openTask, minDelay);
            var result = await openTask;
            token.ThrowIfCancellationRequested();

            if (result.Status != AudioPlaybackConnectionOpenResultStatus.Success)
            {
                DropConn(ref newConn);
                string detail = result.HResult != 0
                    ? $"Status: {result.Status} · {ErrorTranslator.FormatHResult(result.HResult)} · {result.ErrorMessage}"
                    : $"Status: {result.Status}";
                return AttemptFailed(device, background,
                    ErrorTranslator.Translate(result.Status, result.HResult), detail);
            }

            // New connection established — safe to release the old one now.
            DropActive();
            _connection = newConn;
            newConn = null;
            _sessionCts = new CancellationTokenSource();
            var sessionToken = _sessionCts.Token;

            ActiveDevice = device;
            PendingDevice = null;
            UserDisconnected = false;
            _lastDrop = null;
            StopBackgroundRetries();   // any connect succeeding ends the retry schedule

            Raise(DeviceConnectionState.Connected);
            _diag.Success($"Connected to {device.Name}", tags: ["A2DP"]);
            Notice?.Invoke(background ? ConnectionNotice.Reconnected : ConnectionNotice.Connected, device, null);

            _ = _activateStream(device.Name, sessionToken);
            return ConnectResult.Connected;
        }
        catch (OperationCanceledException) when (cts != _connectCts)
        {
            // Cancel(), Disconnect() or a newer attempt took over. They own the
            // state from here, so reporting anything now would only make the UI flicker.
            DropConn(ref newConn);
            _diag.Info($"Connect to {device.Name} cancelled", tags: ["A2DP"]);
            return ConnectResult.Cancelled;
        }
        catch (Exception ex)
        {
            DropConn(ref newConn);
            if (cts != _connectCts) return ConnectResult.Cancelled;
            return AttemptFailed(device, background,
                ErrorTranslator.Translate(AudioPlaybackConnectionOpenResultStatus.UnknownFailure, ex.HResult),
                $"{ErrorTranslator.FormatHResult(ex.HResult)} · {ex.Message}");
        }
        finally
        {
            if (_connectCts == cts)
            {
                _connectCts = null;
                // The retry schedule keeps its target between attempts.
                if (!IsReconnecting) PendingDevice = null;
            }
            cts.Dispose();
        }
    }

    /// One place for every way an attempt can fail (no connection object, Windows
    /// said no, exception) so they all leave the same state behind.
    private ConnectResult AttemptFailed(BluetoothDeviceInfo device, bool background, string message, string? detail)
    {
        // Switching devices: the new one failed but the old one is still playing.
        if (IsConnected)
        {
            PendingDevice = null;
            _diag.Error($"Couldn't switch to {device.Name} — {ActiveDevice?.Name ?? "the previous device"} is still connected. {message}",
                        detail, "A2DP", "Error");
            Raise(DeviceConnectionState.Connected);
            // After the state change, so listeners can mark the failed device.
            if (!background) Notice?.Invoke(ConnectionNotice.ConnectFailed, device, message);
            return ConnectResult.Failed;
        }

        DropActive();

        if (background)
        {
            // The retry schedule decides what to report; between attempts the UI
            // stays on "Connecting" instead of flashing an error.
            _lastAttemptFailure = (message, detail);
            _diag.Warn($"Reconnect attempt failed — {message}", detail, "A2DP");
            return ConnectResult.Failed;
        }

        PendingDevice = null;
        Fail(message, detail);
        Notice?.Invoke(ConnectionNotice.ConnectFailed, device, message);
        return ConnectResult.Failed;
    }

    /// Stops whatever connect is under way — a manual attempt or the automatic retry
    /// schedule (including the wait between attempts). Always leaves a settled state:
    /// Connected if an earlier connection is still playing, otherwise Available.
    public void Cancel()
    {
        bool wasReconnecting = IsReconnecting;
        if (!wasReconnecting && _connectCts is null) return;   // nothing to cancel

        // Cancelling an automatic reconnect means "leave it disconnected".
        if (wasReconnecting) UserDisconnected = true;

        StopBackgroundRetries();
        StopConnectAttempt();
        PendingDevice = null;

        _diag.Info(wasReconnecting ? "Auto-reconnect cancelled" : "Connection cancelled", tags: ["A2DP"]);

        // Cancelling a switch to another device leaves the old connection playing.
        if (IsConnected)
        {
            Raise(DeviceConnectionState.Connected);
        }
        else
        {
            DropActive();
            Raise(DeviceConnectionState.Available);
        }
    }

    public void Disconnect()
    {
        StopBackgroundRetries();
        StopConnectAttempt();
        DropActive();
        PendingDevice = null;
        UserDisconnected = true;
        _wakeTarget = null;
        Raise(DeviceConnectionState.Available);
        _diag.Info("Disconnected", tags: ["A2DP"]);
    }

    private void StopBackgroundRetries()
    {
        var cts = _reconnectCts;
        _reconnectCts = null;
        cts?.Cancel();
    }

    private void StopConnectAttempt()
    {
        var cts = _connectCts;
        _connectCts = null;
        cts?.Cancel();
    }

    private void Raise(DeviceConnectionState state, string? error = null) =>
        StateChanged?.Invoke(state, error);

    private void Fail(string message, string? detail = null)
    {
        Raise(DeviceConnectionState.Error, message);
        _diag.Error(message, detail, "A2DP", "Error");
    }

    // ── Dropped connection / automatic reconnect ──────────────────────────────

    // Raised by Windows on one of its own threads — hop to the UI thread first.
    private void OnConnectionClosed(IPlaybackConnection sender) =>
        Ui.Post(() => HandleDropped(sender));

    private void HandleDropped(IPlaybackConnection sender)
    {
        // Connections we closed ourselves (disconnect, switch, failed attempt) are no
        // longer the active one by the time this runs — only a real drop gets past here.
        if (_disposed || sender != _connection) return;

        var device = ActiveDevice;
        DropActive();
        if (device is not null) _lastDrop = (device, _timings.Now());

        // The user is in the middle of connecting to something else. That attempt
        // owns the outcome; retrying the old device now would fight their choice.
        if (_userConnects > 0)
        {
            _diag.Warn($"Connection to {device?.Name ?? "the previous device"} dropped while connecting to " +
                       $"{PendingDevice?.Name ?? "another device"} — not reconnecting it", tags: ["A2DP"]);
            Raise(DeviceConnectionState.Connecting);   // lets the UI clear the stale "Connected" row
            return;
        }

        if (!AutoReconnect || device is null)
        {
            Fail("Connection dropped unexpectedly.",
                 AutoReconnect ? null : "Auto-reconnect is turned off in Settings.");
            Notice?.Invoke(ConnectionNotice.Dropped, device, null);
            return;
        }

        _diag.Warn($"Connection to {device.Name} dropped — reconnecting", tags: ["A2DP"]);
        Notice?.Invoke(ConnectionNotice.DroppedReconnecting, device, null);
        _ = RunReconnectLoopAsync(device);
    }

    /// Reconnect using the same patient retry schedule as a dropped connection.
    /// Used after wake-from-sleep, when the Bluetooth stack may need several seconds
    /// before a connect can succeed — a single attempt would often just fail.
    /// Does nothing while the user is connecting by hand or a connection is open.
    public Task ReconnectAsync(BluetoothDeviceInfo device)
    {
        if (_userConnects > 0 || IsConnected) return Task.CompletedTask;
        DropActive();   // a dead connection Windows hasn't reported closed yet
        return RunReconnectLoopAsync(device);
    }

    private async Task RunReconnectLoopAsync(BluetoothDeviceInfo device)
    {
        var cts = new CancellationTokenSource();
        var token = cts.Token;

        var replaced = _reconnectCts;
        _reconnectCts = cts;
        replaced?.Cancel();

        // Show "reconnecting" straight away instead of a stale "Connected".
        PendingDevice = device;
        _lastAttemptFailure = null;
        Raise(DeviceConnectionState.Connecting);

        int attempts = _timings.ReconnectDelaysMs.Length;
        try
        {
            for (int i = 0; i < attempts; i++)
            {
                await _timings.Delay(_timings.ReconnectDelaysMs[i], token);
                token.ThrowIfCancellationRequested();

                _diag.Info($"Auto-reconnect attempt {i + 1}/{attempts}…", tags: ["A2DP"]);
                var result = await ConnectCoreAsync(device, background: true);

                if (result == ConnectResult.Connected) return;
                // Cancelled, disconnected, or a manual connect took over: whoever
                // did that owns the state now.
                if (result == ConnectResult.Cancelled || token.IsCancellationRequested) return;
            }
        }
        catch (OperationCanceledException) { return; }
        finally
        {
            // Mark the schedule finished (unless something already detached it).
            if (_reconnectCts == cts) _reconnectCts = null;
            cts.Dispose();
        }

        // Every attempt failed. This is the one Error the whole schedule reports.
        PendingDevice = null;
        string summary = $"Couldn't reconnect to {device.Name} after {attempts} attempts.";
        string message = _lastAttemptFailure is { } last ? $"{summary} {last.Message}" : summary;
        Fail(message, _lastAttemptFailure?.Detail);
        Notice?.Invoke(ConnectionNotice.ReconnectFailed, device, message);
    }

    // ── Sleep / wake ──────────────────────────────────────────────────────────

    /// Call when Windows announces it is going to sleep: remembers whether a device
    /// was connected (or being reconnected), which is what wake-up should restore.
    public void OnSuspending()
    {
        _wakeTarget = CurrentTarget();
        _hasWakeSnapshot = true;
    }

    /// Call when Windows resumes. Windows doesn't always announce sleep (Modern
    /// Standby), so if OnSuspending never ran this takes the snapshot instead —
    /// including a connection that was found dead moments before the resume message.
    public void OnResumed()
    {
        if (_hasWakeSnapshot) return;
        _wakeTarget = CurrentTarget();
        if (_wakeTarget is null && _lastDrop is { } drop
            && _timings.Now() - drop.At <= _timings.WakeDropWindowMs)
            _wakeTarget = drop.Device;
        _hasWakeSnapshot = true;
    }

    private BluetoothDeviceInfo? CurrentTarget() =>
        ActiveDevice ?? (IsReconnecting ? PendingDevice : null);

    /// The device to reconnect now that the system has settled after wake-up, or
    /// null when nothing should happen: nothing was connected before sleep, the user
    /// had disconnected, the connection survived, or a connect is already under way.
    /// Clears the snapshot, so it answers once per sleep.
    public BluetoothDeviceInfo? TakeWakeReconnectTarget()
    {
        var target = _wakeTarget;
        _wakeTarget = null;
        _hasWakeSnapshot = false;

        if (target is null || UserDisconnected) return null;
        if (IsConnected || IsReconnecting || _connectCts is not null) return null;
        return target;
    }

    // ── Teardown ──────────────────────────────────────────────────────────────

    /// Releases the active connection and everything tied to it.
    private void DropActive()
    {
        var session = _sessionCts;
        _sessionCts = null;
        if (session is not null)
        {
            session.Cancel();
            session.Dispose();
        }

        if (_connection is { } connection)
        {
            _connection = null;
            connection.Closed -= OnConnectionClosed;
            connection.Dispose();
        }
        ActiveDevice = null;
    }

    private void DropConn(ref IPlaybackConnection? conn)
    {
        if (conn is null) return;
        conn.Closed -= OnConnectionClosed;
        conn.Dispose();
        conn = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopBackgroundRetries();
        StopConnectAttempt();
        DropActive();
        PendingDevice = null;
    }
}
