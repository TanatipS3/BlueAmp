using BlueAmp.Services;

namespace BlueAmp.Helpers;

/// The words for a tray balloon, and the decision whether to show one at all.
internal static class NotificationText
{
    /// Whether a notice deserves a balloon. Never while the popup is open — the
    /// user is already looking at the same information there.
    public static bool ShouldShow(bool notificationsEnabled, bool popupVisible) =>
        notificationsEnabled && !popupVisible;

    public static (string Title, string Text, bool IsProblem) For(
        ConnectionNotice notice, string? deviceName, string? reason)
    {
        string device = string.IsNullOrWhiteSpace(deviceName) ? "your device" : deviceName;
        return notice switch
        {
            ConnectionNotice.Connected =>
                ("Connected", $"Connected to {device}.", false),
            ConnectionNotice.Reconnected =>
                ("Reconnected", $"Reconnected to {device}.", false),
            ConnectionNotice.DroppedReconnecting =>
                ("Connection dropped", $"Lost the connection to {device}. Reconnecting…", true),
            ConnectionNotice.Dropped =>
                ("Connection dropped", $"Lost the connection to {device}.", true),
            ConnectionNotice.ReconnectFailed =>
                ("Couldn't reconnect", reason ?? $"Couldn't reconnect to {device}.", true),
            _ =>
                ($"Couldn't connect to {device}", reason ?? "The connection failed.", true)
        };
    }
}
