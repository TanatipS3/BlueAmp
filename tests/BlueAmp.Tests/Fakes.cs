using BlueAmp.Models;
using BlueAmp.Services;
using Windows.Media.Audio;

namespace BlueAmp.Tests;

/// Stands in for Windows' AudioPlaybackConnection.
internal sealed class FakeConnection : IPlaybackConnection
{
    private static readonly PlaybackOpenResult Success = new(AudioPlaybackConnectionOpenResultStatus.Success);

    public string DeviceId { get; init; } = "";
    public bool IsOpen { get; private set; }
    public bool Disposed { get; private set; }
    public event Action<IPlaybackConnection>? Closed;

    /// What OpenAsync does. Defaults to succeeding straight away.
    public Func<CancellationToken, Task<PlaybackOpenResult>> Open { get; set; } = _ => Task.FromResult(Success);

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task<PlaybackOpenResult> OpenAsync(CancellationToken ct)
    {
        var result = await Open(ct);
        if (result.Status == AudioPlaybackConnectionOpenResultStatus.Success) IsOpen = true;
        return result;
    }

    /// The phone went away: Windows closes the link.
    public void Drop()
    {
        IsOpen = false;
        Closed?.Invoke(this);
    }

    public void Dispose()
    {
        Disposed = true;
        IsOpen = false;
    }

    // ── Scripted behaviours ──────────────────────────────────────────────────

    public static FakeConnection Refused(int hresult = unchecked((int)0x8007048F)) => new()
    {
        Open = _ => Task.FromResult(
            new PlaybackOpenResult(AudioPlaybackConnectionOpenResultStatus.UnknownFailure, hresult, "refused"))
    };

    public static FakeConnection Throwing() => new()
    {
        Open = _ => throw new InvalidOperationException("Bluetooth stack not ready")
    };

    /// OpenAsync stays pending until the returned source is completed (or the
    /// attempt is cancelled).
    public static FakeConnection Hanging(out TaskCompletionSource<PlaybackOpenResult> gate)
    {
        var tcs = new TaskCompletionSource<PlaybackOpenResult>();
        gate = tcs;
        return new FakeConnection
        {
            Open = ct =>
            {
                ct.Register(() => tcs.TrySetCanceled(ct));
                return tcs.Task;
            }
        };
    }

    public static void CompleteOpen(TaskCompletionSource<PlaybackOpenResult> gate) => gate.TrySetResult(Success);
}

/// Hands out connections from a script; once the script runs out, every further
/// connection succeeds.
internal sealed class FakeFactory : IPlaybackConnectionFactory
{
    private readonly Queue<Func<FakeConnection?>> _script = new();

    public List<string> Requests { get; } = [];
    public List<FakeConnection> Created { get; } = [];
    public int Calls => Requests.Count;

    public FakeFactory Then(Func<FakeConnection?> next) { _script.Enqueue(next); return this; }
    public FakeFactory ThenSucceed()  => Then(() => new FakeConnection());
    public FakeFactory ThenNull()     => Then(() => null);
    public FakeFactory ThenThrow()    => Then(FakeConnection.Throwing);
    public FakeFactory ThenRefuse()   => Then(() => FakeConnection.Refused());

    public IPlaybackConnection? TryCreate(string deviceId)
    {
        Requests.Add(deviceId);
        var connection = _script.Count > 0 ? _script.Dequeue()() : new FakeConnection();
        if (connection is not null) Created.Add(connection);
        return connection;
    }
}

/// A delay the test releases by hand. Zero-length delays complete immediately.
internal sealed class ManualDelay
{
    private readonly List<(int Ms, TaskCompletionSource Done)> _pending = [];

    public int PendingCount => _pending.Count(p => !p.Done.Task.IsCompleted);
    public List<int> Requested { get; } = [];

    public Task Delay(int ms, CancellationToken ct)
    {
        if (ms <= 0) return Task.CompletedTask;
        Requested.Add(ms);
        var tcs = new TaskCompletionSource();
        ct.Register(() => tcs.TrySetCanceled(ct));
        _pending.Add((ms, tcs));
        return tcs.Task;
    }

    /// Lets the oldest still-waiting delay elapse. False if nothing is waiting.
    public bool ReleaseNext()
    {
        var next = _pending.FirstOrDefault(p => !p.Done.Task.IsCompleted);
        return next.Done is not null && next.Done.TrySetResult();
    }
}

internal sealed class FakeStartup : IStartupRegistration
{
    public int SetCalls { get; private set; }
    public int RemoveCalls { get; private set; }
    public string? RegisteredPath { get; private set; }
    public bool Throw { get; set; }

    public void Set(string exePath)
    {
        if (Throw) throw new UnauthorizedAccessException("registry locked");
        SetCalls++;
        RegisteredPath = exePath;
    }

    public void Remove()
    {
        if (Throw) throw new UnauthorizedAccessException("registry locked");
        RemoveCalls++;
        RegisteredPath = null;
    }
}

/// An AudioConnectionService wired to fakes, recording everything it reports.
internal sealed class ConnectionHarness
{
    public DiagnosticService Diag { get; } = new() { VerboseEnabled = true };
    public FakeFactory Factory { get; } = new();
    public ManualDelay Delays { get; } = new();
    public AudioConnectionService Service { get; }
    public long Clock { get; set; } = 1_000_000;

    public List<(DeviceConnectionState State, string? Error)> States { get; } = [];
    public List<(ConnectionNotice Notice, string? Device, string? Reason)> Notices { get; } = [];

    public static BluetoothDeviceInfo Device(string name) =>
        new() { Id = $"Bluetooth#Bluetooth00:11:22:33:44:55-{name}", Name = name };

    /// reconnectDelaysMs: 0 = retry immediately (the whole schedule runs inline);
    /// anything else waits for Delays.ReleaseNext().
    public ConnectionHarness(params int[] reconnectDelaysMs)
    {
        // No synchronization context: every continuation runs inline, so a test is
        // a plain sequence of steps with nothing left running in the background.
        SynchronizationContext.SetSynchronizationContext(null);

        Service = new AudioConnectionService(Diag, Factory,
            new ConnectionTimings
            {
                ReconnectDelaysMs = reconnectDelaysMs,
                MinConnectMs = 0,
                Delay = Delays.Delay,
                Now = () => Clock
            },
            activateStream: (_, _) => Task.CompletedTask)
        {
            AutoReconnect = true
        };
        Service.StateChanged += (s, e) => States.Add((s, e));
        Service.Notice += (n, d, r) => Notices.Add((n, d?.Name, r));
    }

    /// The result of a task that must already have finished — with no
    /// synchronization context nothing in these tests is left running.
    public static T Done<T>(Task<T> task)
    {
        if (!task.IsCompleted) throw new InvalidOperationException("The operation is still running.");
        return task.GetAwaiter().GetResult();
    }

    public DeviceConnectionState LastState => States[^1].State;

    public int ErrorStates => States.Count(s => s.State == DeviceConnectionState.Error);

    public int ErrorLogEntries => Diag.Entries.Count(e => e.Level == DiagnosticLevel.Error);

    /// The connection currently open (the one the service is holding).
    public FakeConnection Live => Factory.Created.Last(c => c.IsOpen);
}
