using BlueAmp.Models;
using BlueAmp.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BlueAmp.ViewModels;

/// Edits a working copy of the settings. Nothing reaches the live settings (or the
/// disk) until SaveCommand runs, so closing the window without saving changes nothing.
public sealed class SettingsViewModel : ObservableObject
{
    private readonly SettingsService _svc;
    private readonly AppSettings _draft;

    public bool LaunchAtStartup
    {
        get => _draft.LaunchAtStartup;
        set { _draft.LaunchAtStartup = value; OnPropertyChanged(); }
    }

    public bool RememberLastDevice
    {
        get => _draft.RememberLastDevice;
        set { _draft.RememberLastDevice = value; OnPropertyChanged(); }
    }

    public bool AutoReconnect
    {
        get => _draft.AutoReconnect;
        set { _draft.AutoReconnect = value; OnPropertyChanged(); }
    }

    public bool KeepLogHistory
    {
        get => _draft.KeepLogHistory;
        set { _draft.KeepLogHistory = value; OnPropertyChanged(); }
    }

    /// Tray balloons for connection events while the popup is closed.
    public bool ShowNotifications
    {
        get => _draft.ShowNotifications;
        set { _draft.ShowNotifications = value; OnPropertyChanged(); }
    }

    /// The global Ctrl+Alt+B connect/disconnect shortcut.
    public bool HotkeyEnabled
    {
        get => _draft.HotkeyEnabled;
        set { _draft.HotkeyEnabled = value; OnPropertyChanged(); }
    }

    /// Shown next to the hotkey toggle.
    public static string HotkeyText => "Ctrl+Alt+B";

    public IRelayCommand SaveCommand { get; }

    public event Action? Saved;

    public SettingsViewModel(SettingsService svc)
    {
        _svc = svc;
        _draft = svc.Current.Clone();
        SaveCommand = new RelayCommand(Save);
    }

    private void Save()
    {
        // Copy only what this window edits: LastDeviceId belongs to the connection
        // code and may have changed while the window was open.
        var live = _svc.Current;
        live.LaunchAtStartup    = _draft.LaunchAtStartup;
        live.RememberLastDevice = _draft.RememberLastDevice;
        live.AutoReconnect      = _draft.AutoReconnect;
        live.KeepLogHistory     = _draft.KeepLogHistory;
        live.ShowNotifications  = _draft.ShowNotifications;
        live.HotkeyEnabled      = _draft.HotkeyEnabled;

        _svc.Save();
        Saved?.Invoke();
    }
}
