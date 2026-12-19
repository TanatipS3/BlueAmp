using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using BlueAmp.Models;

namespace BlueAmp.Helpers;

/// Everything a diagnostics report is made from, gathered by the caller so that
/// building the text is a pure function (and testable).
internal sealed class DiagnosticReportData
{
    public DateTime GeneratedAt { get; init; } = DateTime.Now;
    public string AppVersion { get; init; } = "";
    public string WindowsVersion { get; init; } = "";
    public string RuntimeVersion { get; init; } = "";

    public AppSettings? Settings { get; init; }
    /// The last device's name — never its id, which contains its Bluetooth address.
    public string? LastDeviceName { get; init; }

    public string ConnectionState { get; init; } = "Unknown";
    public string? ConnectedDeviceName { get; init; }
    public string? ConnectionError { get; init; }
    public string? SessionSummary { get; init; }

    public IReadOnlyList<DiagnosticEntry> Entries { get; init; } = [];
    public IReadOnlyList<string> CrashLogTail { get; init; } = [];
}

/// Builds the plain-text report a user can attach to a bug report.
internal static class DiagnosticReport
{
    public const int CrashLogTailLines = 40;
    private const string Redacted = "[address removed]";

    // A Bluetooth address as it appears in logs and Windows device ids:
    // "AA:BB:CC:DD:EE:FF" / "aa-bb-…", or 12 bare hex digits ("…&0&AABBCCDDEEFF_C0…").
    private static readonly Regex SeparatedAddress =
        new(@"(?<![0-9A-Fa-f])(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}(?![0-9A-Fa-f])", RegexOptions.CultureInvariant);
    private static readonly Regex BareAddress =
        new(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{12}(?![0-9A-Fa-f])", RegexOptions.CultureInvariant);

    /// Removes anything that looks like a Bluetooth address. Addresses identify a
    /// person's phone, and reports get pasted into public issue trackers.
    public static string Redact(string text) =>
        BareAddress.Replace(SeparatedAddress.Replace(text, Redacted), Redacted);

    public static string Build(DiagnosticReportData data)
    {
        var sb = new StringBuilder(4096);

        sb.AppendLine("BlueAmp diagnostics report");
        sb.AppendLine($"Generated: {Stamp(data.GeneratedAt)}");
        sb.AppendLine();

        sb.AppendLine("== App ==");
        sb.AppendLine($"Version: {data.AppVersion}");
        sb.AppendLine($"Windows: {data.WindowsVersion}");
        sb.AppendLine($".NET:    {data.RuntimeVersion}");
        sb.AppendLine();

        sb.AppendLine("== Settings ==");
        if (data.Settings is { } s)
        {
            sb.AppendLine($"Launch at startup:    {OnOff(s.LaunchAtStartup)}");
            sb.AppendLine($"Remember last device: {OnOff(s.RememberLastDevice)}");
            sb.AppendLine($"Auto-reconnect:       {OnOff(s.AutoReconnect)}");
            sb.AppendLine($"Diagnostic logging:   {OnOff(s.KeepLogHistory)}");
            sb.AppendLine($"Notifications:        {OnOff(s.ShowNotifications)}");
            sb.AppendLine($"Hotkey (Ctrl+Alt+B):  {OnOff(s.HotkeyEnabled)}");
            sb.AppendLine($"Last device:          {Redact(data.LastDeviceName ?? "none")}");
        }
        else
        {
            sb.AppendLine("(not available)");
        }
        sb.AppendLine();

        sb.AppendLine("== Connection ==");
        sb.AppendLine(data.ConnectedDeviceName is { Length: > 0 } name
            ? $"State:   {data.ConnectionState} — {Redact(name)}"
            : $"State:   {data.ConnectionState}");
        if (data.SessionSummary is { Length: > 0 } summary) sb.AppendLine($"Session: {summary}");
        if (data.ConnectionError is { Length: > 0 } error)  sb.AppendLine($"Error:   {Redact(error)}");
        sb.AppendLine();

        bool verbose = data.Settings?.KeepLogHistory ?? true;
        sb.AppendLine(verbose
            ? $"== Log ({data.Entries.Count} entries) =="
            : $"== Log ({data.Entries.Count} entries; diagnostic logging is off, so only errors are recorded) ==");
        if (data.Entries.Count == 0) sb.AppendLine("(empty)");
        foreach (var e in data.Entries)
        {
            string tags = e.Tags.Length > 0 ? $" [{string.Join(", ", e.Tags)}]" : "";
            sb.AppendLine($"[{Stamp(e.Timestamp)}] {e.Level.ToString().ToUpperInvariant(),-7}{tags} {Redact(e.Message)}");
            if (e.Detail is { Length: > 0 } detail)
                foreach (var line in detail.Split('\n'))
                    sb.AppendLine($"    {Redact(line.TrimEnd('\r'))}");
        }
        sb.AppendLine();

        sb.AppendLine($"== crash.log (last {CrashLogTailLines} lines) ==");
        if (data.CrashLogTail.Count == 0) sb.AppendLine("(none)");
        foreach (var line in data.CrashLogTail)
            sb.AppendLine(Redact(line));

        return sb.ToString();
    }

    /// The last lines of a text file; empty when it doesn't exist or can't be read.
    public static IReadOnlyList<string> ReadTail(string path, int maxLines = CrashLogTailLines)
    {
        try
        {
            if (!File.Exists(path)) return [];
            var tail = new Queue<string>(maxLines + 1);
            foreach (var line in File.ReadLines(path))
            {
                tail.Enqueue(line);
                if (tail.Count > maxLines) tail.Dequeue();
            }
            return tail.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [$"(crash.log couldn't be read: {ex.Message})"];
        }
    }

    // Always Gregorian, whatever calendar Windows is set to (e.g. Thai Buddhist).
    private static string Stamp(DateTime time) =>
        time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string OnOff(bool value) => value ? "on" : "off";
}
