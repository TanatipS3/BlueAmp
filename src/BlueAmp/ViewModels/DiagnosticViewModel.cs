using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using BlueAmp.Helpers;
using BlueAmp.Models;
using BlueAmp.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BlueAmp.ViewModels;

public sealed class DiagnosticViewModel : ObservableObject
{
    /// Filter names, in toolbar order. Each one matches entries that really exist:
    /// "Connection" = the phone's A2DP link, "System" = app and device-list events.
    public static readonly string[] Filters = ["All", "Connection", "System", "Errors"];

    private readonly DiagnosticService _diag;
    private readonly SettingsService? _settings;
    private readonly TrayPopupViewModel? _connection;

    private string _activeFilter = "All";

    public string ActiveFilter
    {
        get => _activeFilter;
        set
        {
            if (SetProperty(ref _activeFilter, value))
                OnPropertyChanged(nameof(FilteredEntries));
        }
    }

    public ObservableCollection<DiagnosticEntry> Entries => _diag.Entries;

    public IEnumerable<DiagnosticEntry> FilteredEntries => Entries.Where(Matches);

    /// Whether an entry passes the active filter.
    public bool Matches(DiagnosticEntry entry) => ActiveFilter switch
    {
        "Connection" => entry.Tags.Contains("A2DP"),
        "System"     => entry.Tags.Contains("System"),
        "Errors"     => entry.Level == DiagnosticLevel.Error,
        _            => true
    };

    public IRelayCommand ClearCommand { get; }
    public IRelayCommand CopyCommand { get; }
    public IRelayCommand<string> FilterCommand { get; }

    // Note: this view-model deliberately does not subscribe to the log itself. The
    // log outlives every Diagnostics window, so a subscription here would keep each
    // closed window's view-model alive forever. The form listens (and unsubscribes).
    //
    // settings and connection are optional and only feed BuildReport(); without
    // them those report sections say "not available".
    public DiagnosticViewModel(DiagnosticService diag, SettingsService? settings = null,
                               TrayPopupViewModel? connection = null)
    {
        _diag = diag;
        _settings = settings;
        _connection = connection;
        ClearCommand  = new RelayCommand(_diag.Clear);
        CopyCommand   = new RelayCommand(CopyToClipboard);
        FilterCommand = new RelayCommand<string>(f => ActiveFilter = f ?? "All");
    }

    private void CopyToClipboard()
    {
        var lines = FilteredEntries.Select(e =>
        {
            var line = $"[{e.Timestamp:HH:mm:ss}] {e.Level,-7} {e.Message}";
            return e.Detail is { Length: > 0 } d ? line + "\n           " + d : line;
        }).ToList();
        if (lines.Count == 0) return;   // Clipboard.SetText throws on an empty string
        // Same rule as the saved report: Bluetooth addresses never leave the app.
        System.Windows.Forms.Clipboard.SetText(DiagnosticReport.Redact(string.Join("\n", lines)));
    }

    /// Where crash.log lives — overridable so tests don't read the real %APPDATA%.
    internal string CrashLogPath { get; set; } = CrashLog.FilePath;

    /// A plain-text report for a bug report: app and Windows version, settings,
    /// connection state, every log entry (not just the filtered ones), and the tail
    /// of crash.log. Bluetooth addresses are removed — device ids are never included.
    public string BuildReport()
    {
        string? lastDeviceName = null;
        if (_settings?.Current.LastDeviceId is { } lastId)
            lastDeviceName = _connection?.Devices.FirstOrDefault(d => d.Id == lastId)?.Name
                             ?? "(a device that is not in the list right now)";

        return DiagnosticReport.Build(new DiagnosticReportData
        {
            AppVersion          = AppInfo.VersionLabel,
            WindowsVersion      = $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})",
            RuntimeVersion      = RuntimeInformation.FrameworkDescription,
            Settings            = _settings?.Current,
            LastDeviceName      = lastDeviceName,
            ConnectionState     = _connection?.OverallState.ToString() ?? "Unknown",
            ConnectedDeviceName = _connection?.ConnectedDevice?.Name,
            ConnectionError     = _connection?.ErrorMessage,
            SessionSummary      = _connection?.SessionSummaryText,
            Entries             = Entries.ToList(),
            CrashLogTail        = DiagnosticReport.ReadTail(CrashLogPath)
        });
    }

    /// Writes BuildReport() to a file the user picked. Returns false (and logs why)
    /// if the file couldn't be written.
    public bool SaveReport(string filePath)
    {
        try
        {
            File.WriteAllText(filePath, BuildReport());
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException)
        {
            _diag.Error("Couldn't save the diagnostics report", ex.Message, "System");
            return false;
        }
    }
}
