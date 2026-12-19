using CommunityToolkit.Mvvm.ComponentModel;

namespace BlueAmp.Models;

public enum DeviceConnectionState
{
    Available,
    Connecting,
    Connected,
    Error
}

public class BluetoothDeviceInfo : ObservableObject
{
    private DeviceConnectionState _state = DeviceConnectionState.Available;
    private bool _isAudioActive;
    private string? _errorMessage;

    private string _name = "";

    public required string Id { get; init; }

    /// Observable: Windows reports a rename (e.g. the phone's Bluetooth name was
    /// changed) as an update to the same device.
    public required string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public DeviceConnectionState State
    {
        get => _state;
        set => SetProperty(ref _state, value);
    }

    public bool IsAudioActive
    {
        get => _isAudioActive;
        set => SetProperty(ref _isAudioActive, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }
}
