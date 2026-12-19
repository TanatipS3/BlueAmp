using Windows.Media.Audio;

namespace BlueAmp.Services;

/// What Windows answered when asked to open the A2DP link.
internal readonly record struct PlaybackOpenResult(
    AudioPlaybackConnectionOpenResultStatus Status, int HResult = 0, string? ErrorMessage = null);

/// The slice of Windows' AudioPlaybackConnection that AudioConnectionService uses.
/// It exists so the connection state machine can be driven by a fake in tests —
/// the real one needs a paired phone.
internal interface IPlaybackConnection : IDisposable
{
    /// True while the link is open (audio can flow).
    bool IsOpen { get; }

    /// Raised when the link closes. May be raised on any thread.
    event Action<IPlaybackConnection>? Closed;

    Task StartAsync(CancellationToken ct);
    Task<PlaybackOpenResult> OpenAsync(CancellationToken ct);
}

internal interface IPlaybackConnectionFactory
{
    /// Null when Windows can't create a connection for this device.
    IPlaybackConnection? TryCreate(string deviceId);
}

/// The real thing: a thin wrapper over Windows.Media.Audio.AudioPlaybackConnection.
internal sealed class WinRtPlaybackConnectionFactory : IPlaybackConnectionFactory
{
    public IPlaybackConnection? TryCreate(string deviceId)
    {
        var connection = AudioPlaybackConnection.TryCreateFromId(deviceId);
        return connection is null ? null : new WinRtPlaybackConnection(connection);
    }

    private sealed class WinRtPlaybackConnection : IPlaybackConnection
    {
        private readonly AudioPlaybackConnection _connection;
        private bool _disposed;

        public WinRtPlaybackConnection(AudioPlaybackConnection connection)
        {
            _connection = connection;
            _connection.StateChanged += OnStateChanged;
        }

        public event Action<IPlaybackConnection>? Closed;

        public bool IsOpen
        {
            get
            {
                if (_disposed) return false;
                try { return _connection.State == AudioPlaybackConnectionState.Opened; }
                catch { return false; }   // the underlying object is already gone
            }
        }

        public Task StartAsync(CancellationToken ct) => _connection.StartAsync().AsTask(ct);

        public async Task<PlaybackOpenResult> OpenAsync(CancellationToken ct)
        {
            var result = await _connection.OpenAsync().AsTask(ct);

            // Windows returns a specific error next to the (often generic) status —
            // carry it along instead of throwing it away.
            var extended = result.ExtendedError;
            return new PlaybackOpenResult(result.Status, extended?.HResult ?? 0, extended?.Message);
        }

        // Raised by Windows on one of its own threads.
        private void OnStateChanged(AudioPlaybackConnection sender, object args)
        {
            if (sender.State == AudioPlaybackConnectionState.Closed)
                Closed?.Invoke(this);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _connection.StateChanged -= OnStateChanged;
            _connection.Dispose();
        }
    }
}
