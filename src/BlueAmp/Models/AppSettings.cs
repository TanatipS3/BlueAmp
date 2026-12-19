namespace BlueAmp.Models;

public class AppSettings
{
    public bool LaunchAtStartup { get; set; } = true;
    public bool RememberLastDevice { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;
    public bool KeepLogHistory { get; set; } = false;

    /// Tray balloons for connection events that happen while the popup is closed.
    public bool ShowNotifications { get; set; } = true;

    /// Ctrl+Alt+B toggles the connection from anywhere.
    public bool HotkeyEnabled { get; set; } = true;

    public string? LastDeviceId { get; set; }

    /// An independent copy — what the Settings window edits until Save is pressed.
    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}
