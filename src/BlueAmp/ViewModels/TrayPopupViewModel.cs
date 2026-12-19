using System.Collections.ObjectModel;
using BlueAmp.Helpers;
using BlueAmp.Interop;
using BlueAmp.Models;
using BlueAmp.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BlueAmp.ViewModels;

public sealed class TrayPopupViewModel : ObservableObject
{
    private readonly BluetoothService _bt;
    private readonly AudioConnectionService _audio;
    private readonly AudioMeterService _meter;

    private BluetoothDeviceInfo? _connectedDevice;
    private BluetoothDeviceInfo? _pendingDevice;   // device being connected to (may differ from connected)
    private DeviceConnectionState _overallState = DeviceConnectionState.Available;
    private string? _errorMessage;
    private float _audioPeak;
    private bool _popupVisible;

    private const int WaveformSlots = 24;

    // Session facts (this app run). Data only — no timer here; the popup repaints
    // while it is visible and reads SessionSummaryText fresh each time.
    private DateTime? _connectedSince;
    private DateTime? _lastDropAt;
    private int _reconnectCount;

    /// Clock, replaceable in tests.
    internal Func<DateTime> Now { get; set; } = () => DateTime.Now;

    /// When the current connection was established (null while not connected).
    public DateTime? ConnectedSince
    {
        get => _connectedSince;
        private set { if (SetProperty(ref _connectedSince, value)) OnPropertyChanged(nameof(SessionSummaryText)); }
    }

    /// When the connection last dropped unexpectedly in this app run.
    public DateTime? LastDropAt
    {
        get => _lastDropAt;
        private set { if (SetProperty(ref _lastDropAt, value)) OnPropertyChanged(nameof(SessionSummaryText)); }
    }

    /// Successful automatic reconnects in this app run.
    public int ReconnectCount
    {
        get => _reconnectCount;
        private set { if (SetProperty(ref _reconnectCount, value)) OnPropertyChanged(nameof(SessionSummaryText)); }
    }

    /// One line about the session, e.g. "Connected for 1h 12m · 2 reconnects".
    /// Computed when read, so it is always current.
    public string SessionSummaryText
    {
        get
        {
            var parts = new List<string>(3)
            {
                ConnectedSince is { } since ? $"Connected for {FormatDuration(Now() - since)}" : "Not connected"
            };
            if (ReconnectCount > 0)
                parts.Add(ReconnectCount == 1 ? "1 reconnect" : $"{ReconnectCount} reconnects");
            if (ConnectedSince is null && LastDropAt is { } drop)
                parts.Add($"last drop {drop:HH:mm}");
            return string.Join(" · ", parts);
        }
    }

    internal static string FormatDuration(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1)) return "less than a minute";
        if (span < TimeSpan.FromHours(1))   return $"{span.Minutes}m";
        if (span < TimeSpan.FromDays(1))    return $"{span.Hours}h {span.Minutes}m";
        return $"{(int)span.TotalDays}d {span.Hours}h";
    }

    public BluetoothDeviceInfo? ConnectedDevice
    {
        get => _connectedDevice;
        private set => SetProperty(ref _connectedDevice, value);
    }

    public DeviceConnectionState OverallState
    {
        get => _overallState;
        private set => SetProperty(ref _overallState, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public float AudioPeak
    {
        get => _audioPeak;
        private set => SetProperty(ref _audioPeak, value);
    }

    private string _sampleRateText = "—";
    private string _bitDepthText   = "—";

    /// Sample rate of the phone's stream when Windows exposes it, else of the
    /// PC output device it plays through (e.g. "48 kHz").
    public string SampleRateText
    {
        get => _sampleRateText;
        private set => SetProperty(ref _sampleRateText, value);
    }

    /// Real bit depth of the connected render endpoint (e.g. "16-bit").
    public string BitDepthText
    {
        get => _bitDepthText;
        private set => SetProperty(ref _bitDepthText, value);
    }

    private string _channelsText = "—";

    /// Channel layout of the stream (e.g. "Stereo").
    public string ChannelsText
    {
        get => _channelsText;
        private set => SetProperty(ref _channelsText, value);
    }

    public ObservableCollection<double> PeakHistory { get; } =
        new(Enumerable.Repeat(0.0, WaveformSlots));

    public ObservableCollection<BluetoothDeviceInfo> Devices => _bt.Devices;

    public IAsyncRelayCommand<BluetoothDeviceInfo> ConnectCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand DisconnectCommand { get; }
    public IRelayCommand OpenSettingsCommand { get; }
    public IRelayCommand OpenDiagnosticsCommand { get; }

    public event Action? SettingsRequested;
    public event Action? DiagnosticsRequested;
    public event Action<DeviceConnectionState>? TrayIconStateChanged;

    public TrayPopupViewModel(BluetoothService bt, AudioConnectionService audio, AudioMeterService meter)
    {
        _bt = bt;
        _audio = audio;
        _meter = meter;

        ConnectCommand         = new AsyncRelayCommand<BluetoothDeviceInfo>(ConnectAsync);
        CancelCommand          = new RelayCommand(Cancel);
        DisconnectCommand      = new RelayCommand(Disconnect);
        OpenSettingsCommand    = new RelayCommand(() => SettingsRequested?.Invoke());
        OpenDiagnosticsCommand = new RelayCommand(() => DiagnosticsRequested?.Invoke());

        _audio.StateChanged += OnAudioStateChanged;
        _audio.Notice       += OnConnectionNotice;
        _audio.Notice       += OnAudioNotice;
        _meter.PeakChanged  += OnPeakChanged;
    }

    private void OnPeakChanged(float peak)
    {
        Ui.Post(() =>
        {
            AudioPeak = peak;
            if (ConnectedDevice is not null)
                ConnectedDevice.IsAudioActive = peak > 0.01f;
            PeakHistory.RemoveAt(0);
            PeakHistory.Add(peak);
        });
    }

    /// Called by the view when the tray popup is shown/hidden. The waveform only
    /// matters while the popup is visible, so we run the 100 ms meter loop only
    /// then — when the popup is closed the metering timer is fully stopped.
    public void SetPopupVisible(bool visible)
    {
        _popupVisible = visible;
        UpdateMeterState();

        // The BT render endpoint can appear a moment after the connection opens,
        // so re-read the real format each time the popup is shown.
        if (visible && OverallState == DeviceConnectionState.Connected)
            RefreshEndpointFormat();

        // The popup just closed — a good moment to hand idle heap back to the OS.
        if (!visible)
            MemoryHelper.TrimNow();
    }

    private void UpdateMeterState()
    {
        if (_popupVisible && OverallState == DeviceConnectionState.Connected)
            _meter.Resume();
        else
            _meter.Pause();
    }

    private async Task ConnectAsync(BluetoothDeviceInfo? device)
    {
        if (device is null) return;
        // One manual connect at a time — but an automatic reconnect never blocks
        // the user from picking a device; their choice replaces it.
        // Picking another device while one is connecting replaces that attempt.
        if (OverallState == DeviceConnectionState.Connecting && device == _pendingDevice) return;
        if (device == ConnectedDevice && OverallState == DeviceConnectionState.Connected) return;

        await _audio.ConnectAsync(device);
    }

    /// What ToggleConnection did.
    public enum ToggleOutcome { Disconnected, Cancelled, Connecting, NoDevice }

    /// The global hotkey / tray middle-click action: connected → disconnect,
    /// connecting → cancel, otherwise connect to the given device (the last one
    /// used) if it is in the device list.
    public ToggleOutcome ToggleConnection(string? lastDeviceId)
    {
        switch (OverallState)
        {
            case DeviceConnectionState.Connected:
                Disconnect();
                return ToggleOutcome.Disconnected;
            case DeviceConnectionState.Connecting:
                Cancel();
                return ToggleOutcome.Cancelled;
        }

        var device = lastDeviceId is null ? null : Devices.FirstOrDefault(d => d.Id == lastDeviceId);
        if (device is null) return ToggleOutcome.NoDevice;

        _ = ConnectCommand.ExecuteAsync(device);
        return ToggleOutcome.Connecting;
    }

    private void OnAudioNotice(ConnectionNotice notice, BluetoothDeviceInfo? device, string? reason)
    {
        Ui.Post(() =>
        {
            switch (notice)
            {
                case ConnectionNotice.Reconnected:
                    ReconnectCount++;
                    break;
                case ConnectionNotice.Dropped:
                case ConnectionNotice.DroppedReconnecting:
                    LastDropAt = Now();
                    break;
            }
        });
    }

    /// Marks the row of the device a connect is aiming at, and un-marks the row a
    /// previous attempt was aiming at.
    private void SetPending(BluetoothDeviceInfo? device)
    {
        if (_pendingDevice is not null && _pendingDevice != device
            && _pendingDevice.State == DeviceConnectionState.Connecting)
            _pendingDevice.State = DeviceConnectionState.Available;

        _pendingDevice = device;
        if (device is not null)
        {
            device.ErrorMessage = null;
            device.State = DeviceConnectionState.Connecting;
        }
    }

    /// The row that said "Connected" no longer is (dropped, or replaced).
    private void ClearConnectedDevice()
    {
        if (ConnectedDevice is null) return;
        if (ConnectedDevice.State == DeviceConnectionState.Connected)
            ConnectedDevice.State = DeviceConnectionState.Available;
        ConnectedDevice.IsAudioActive = false;
        ConnectedDevice = null;
        ConnectedSince = null;
    }

    private void Cancel() => _audio.Cancel();

    private void Disconnect() => _audio.Disconnect();

    private void OnAudioStateChanged(DeviceConnectionState state, string? error)
    {
        Ui.Post(() =>
        {
            OverallState = state;
            ErrorMessage = error;

            // A new attempt, a connection or a disconnect makes an older failure on
            // another row stale; only a fresh Error keeps rows red.
            if (state != DeviceConnectionState.Error) ClearStaleErrors();

            switch (state)
            {
                case DeviceConnectionState.Connecting:
                    // The service says who the attempt — manual or an automatic
                    // reconnect — is aiming at; that row shows the spinner and Cancel.
                    // A connected device stays as it is while switching to another,
                    // but not once its connection is gone (drop → reconnecting).
                    if (ConnectedDevice is not null && _audio.ActiveDevice != ConnectedDevice)
                    {
                        ClearConnectedDevice();
                        _meter.Stop();
                        ResetWaveform();
                    }
                    SetPending(_audio.PendingDevice ?? _pendingDevice);
                    break;

                case DeviceConnectionState.Connected:
                    // AudioConnectionService.ActiveDevice tells us which device is now live
                    var newActive = _audio.ActiveDevice;

                    // Reset the old connected device if we're switching
                    if (ConnectedDevice is not null && ConnectedDevice != newActive)
                    {
                        ConnectedDevice.State = DeviceConnectionState.Available;
                        ConnectedDevice.IsAudioActive = false;
                    }

                    // Reset the pending device if it wasn't the one that ended up connected
                    // (happens on restore: B failed, A is restored)
                    if (_pendingDevice is not null && _pendingDevice != newActive)
                        _pendingDevice.State = DeviceConnectionState.Available;

                    bool sameSession = newActive is not null && newActive == ConnectedDevice && ConnectedSince is not null;
                    ConnectedDevice = newActive;
                    if (ConnectedDevice is not null)
                        ConnectedDevice.State = DeviceConnectionState.Connected;
                    _pendingDevice = null;
                    if (!sameSession)
                        ConnectedSince = newActive is null ? null : Now();

                    _meter.Start(ConnectedDevice?.Name);
                    UpdateMeterState();   // resumes only if the popup is currently open
                    // Reading the format is Core Audio work nobody sees while the popup
                    // is closed; SetPopupVisible reads it again when the popup opens.
                    if (_popupVisible) RefreshEndpointFormat();
                    break;

                case DeviceConnectionState.Error:
                    if (_pendingDevice is not null)
                    {
                        _pendingDevice.State = DeviceConnectionState.Error;
                        _pendingDevice.ErrorMessage = error;
                        _pendingDevice = null;
                    }
                    // If the active connection also died, clear it
                    if (_audio.ActiveDevice is null)
                        ClearConnectedDevice();
                    _meter.Stop();
                    ResetWaveform();
                    break;

                case DeviceConnectionState.Available:
                    _meter.Stop();
                    ClearConnectedDevice();
                    if (_pendingDevice is not null)
                    {
                        _pendingDevice.State = DeviceConnectionState.Available;
                        _pendingDevice = null;
                    }
                    ResetWaveform();
                    break;
            }

            TrayIconStateChanged?.Invoke(state);
        });
    }

    private void ClearStaleErrors()
    {
        var devices = _bt.Devices;
        for (int i = 0; i < devices.Count; i++)
            if (devices[i].State == DeviceConnectionState.Error)
            {
                devices[i].State = DeviceConnectionState.Available;
                devices[i].ErrorMessage = null;
            }
    }

    /// A switch to another device failed while the current one kept playing: the
    /// overall state stays Connected, so the failed row is the only place to say so.
    private void OnConnectionNotice(ConnectionNotice notice, BluetoothDeviceInfo? device, string? reason)
    {
        if (notice != ConnectionNotice.ConnectFailed || device is null) return;
        if (OverallState != DeviceConnectionState.Connected || device == ConnectedDevice) return;
        device.ErrorMessage = reason;
        device.State = DeviceConnectionState.Error;
    }

    private void ResetWaveform()
    {
        for (int i = 0; i < PeakHistory.Count; i++)
            PeakHistory[i] = 0.0;
    }

    /// Reads the actual shared-mode format from the device's render endpoint.
    /// Falls back to "—" whenever the endpoint (or the format) isn't available.
    private void RefreshEndpointFormat()
    {
        string sr = "—", bd = "—", ch = "—";
        if (ConnectedDevice?.Name is { } name)
        {
            // Best source is the phone's own incoming stream, which Windows exposes
            // as an endpoint named after the phone — that is the format the phone is
            // really sending. Otherwise fall back to the PC's output device, which
            // is where the audio ends up playing.
            using var endpoint = AudioDevices.FindPhoneStream(name)
                                 ?? AudioDevices.FindActiveRenderByName(name)
                                 ?? AudioDevices.GetDefaultRender();
            if (endpoint is not null && endpoint.TryGetDeviceFormat(out int hz, out int bits, out int channels))
            {
                sr = hz % 1000 == 0 ? $"{hz / 1000} kHz" : $"{hz / 1000.0:0.#} kHz";
                bd = $"{bits}-bit";
                ch = channels switch { 1 => "Mono", 2 => "Stereo", _ => $"{channels} ch" };
            }
        }
        SampleRateText = sr;
        BitDepthText   = bd;
        ChannelsText   = ch;
    }
}
