using System.IO;
using BlueAmp.Helpers;
using BlueAmp.Models;
using BlueAmp.Services;
using BlueAmp.ViewModels;
using Xunit;

namespace BlueAmp.Tests;

public sealed class DiagnosticReportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "BlueAmp.Tests." + Guid.NewGuid().ToString("N"));

    public DiagnosticReportTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a temp folder left behind is harmless */ }
    }

    private static DiagnosticReportData Sample() => new()
    {
        GeneratedAt = new DateTime(2026, 12, 19, 14, 3, 22),
        AppVersion = "v1.2.3 · built Dec 19, 14:00",
        WindowsVersion = "Microsoft Windows 10.0.26300 (X64)",
        RuntimeVersion = ".NET 8.0.11",
        Settings = new AppSettings { AutoReconnect = false, KeepLogHistory = true, LastDeviceId = "Bluetooth#Bluetooth00:11:22:33:44:55-aa:bb:cc:dd:ee:ff" },
        LastDeviceName = "Pixel 8",
        ConnectionState = "Connected",
        ConnectedDeviceName = "Pixel 8",
        SessionSummary = "Connected for 1h 12m · 2 reconnects",
        Entries =
        [
            new DiagnosticEntry
            {
                Timestamp = new DateTime(2026, 12, 19, 13, 0, 5), Level = DiagnosticLevel.Info,
                Message = "Connecting to Pixel 8…", Tags = ["A2DP"]
            },
            new DiagnosticEntry
            {
                Timestamp = new DateTime(2026, 12, 19, 13, 0, 9), Level = DiagnosticLevel.Error,
                Message = "The phone isn't reachable.", Detail = "Status: UnknownFailure · 0x8007048F\r\nsecond line",
                Tags = ["A2DP", "Error"]
            }
        ],
        CrashLogTail = ["[2026-12-18 08:00:00] UI thread exception", "System.InvalidOperationException: boom"]
    };

    [Fact]
    public void Report_has_every_section_in_order()
    {
        string report = DiagnosticReport.Build(Sample());

        string[] headings = ["BlueAmp diagnostics report", "== App ==", "== Settings ==", "== Connection ==", "== Log (2 entries) ==", "== crash.log (last 40 lines) =="];
        int at = -1;
        foreach (var heading in headings)
        {
            int next = report.IndexOf(heading, StringComparison.Ordinal);
            Assert.True(next > at, $"\"{heading}\" is missing or out of order");
            at = next;
        }
    }

    [Fact]
    public void Report_states_version_windows_settings_and_connection()
    {
        var lines = DiagnosticReport.Build(Sample()).Split(Environment.NewLine);

        Assert.Contains("Generated: 2026-12-19 14:03:22", lines);
        Assert.Contains("Version: v1.2.3 · built Dec 19, 14:00", lines);
        Assert.Contains("Windows: Microsoft Windows 10.0.26300 (X64)", lines);
        Assert.Contains("Auto-reconnect:       off", lines);
        Assert.Contains("Diagnostic logging:   on", lines);
        Assert.Contains("Notifications:        on", lines);
        Assert.Contains("Hotkey (Ctrl+Alt+B):  on", lines);
        Assert.Contains("Last device:          Pixel 8", lines);
        Assert.Contains("State:   Connected — Pixel 8", lines);
        Assert.Contains("Session: Connected for 1h 12m · 2 reconnects", lines);
    }

    [Fact]
    public void Log_entries_show_timestamp_level_tags_message_and_indented_detail()
    {
        var lines = DiagnosticReport.Build(Sample()).Split(Environment.NewLine);

        Assert.Contains("[2026-12-19 13:00:05] INFO    [A2DP] Connecting to Pixel 8…", lines);
        Assert.Contains("[2026-12-19 13:00:09] ERROR   [A2DP, Error] The phone isn't reachable.", lines);
        Assert.Contains("    Status: UnknownFailure · 0x8007048F", lines);
        Assert.Contains("    second line", lines);
    }

    [Fact]
    public void Report_never_contains_a_device_id_or_bluetooth_address()
    {
        var data = Sample();
        var withAddresses = new DiagnosticReportData
        {
            Settings = data.Settings,
            LastDeviceName = data.LastDeviceName,
            Entries =
            [
                new DiagnosticEntry { Message = "Device removed", Detail = "Bluetooth#Bluetooth00:11:22:33:44:55-aa:bb:cc:dd:ee:ff" },
                new DiagnosticEntry { Message = @"BTHENUM\Dev_AABBCCDDEEFF\8&2f1e&0&AABBCCDDEEFF_C00000000 failed" }
            ],
            CrashLogTail = ["at device 00-11-22-33-44-55"]
        };

        string report = DiagnosticReport.Build(withAddresses);

        Assert.DoesNotContain("00:11:22:33:44:55", report);
        Assert.DoesNotContain("aa:bb:cc:dd:ee:ff", report);
        Assert.DoesNotContain("AABBCCDDEEFF", report);
        Assert.DoesNotContain("00-11-22-33-44-55", report);
        Assert.Contains("[address removed]", report);
    }

    [Fact]
    public void Redaction_leaves_error_codes_and_times_alone()
    {
        const string text = "[2026-12-19 13:00:09] error 0x8007048F after 15000 ms";
        Assert.Equal(text, DiagnosticReport.Redact(text));
    }

    [Fact]
    public void Report_says_when_only_errors_are_being_recorded_and_when_sections_are_empty()
    {
        string report = DiagnosticReport.Build(new DiagnosticReportData { Settings = new AppSettings() });

        Assert.Contains("== Log (0 entries; diagnostic logging is off, so only errors are recorded) ==", report);
        Assert.Contains("(empty)", report);
        Assert.Contains("(none)", report);
        Assert.Contains("Last device:          none", report);
    }

    [Fact]
    public void Crash_log_tail_is_the_last_40_lines()
    {
        string path = Path.Combine(_dir, "crash.log");
        File.WriteAllLines(path, Enumerable.Range(1, 100).Select(i => $"line {i}"));

        var tail = DiagnosticReport.ReadTail(path);

        Assert.Equal(40, tail.Count);
        Assert.Equal("line 61", tail[0]);
        Assert.Equal("line 100", tail[^1]);
        Assert.Empty(DiagnosticReport.ReadTail(Path.Combine(_dir, "missing.log")));
    }

    [Fact]
    public void View_model_report_covers_all_entries_regardless_of_filter_and_reads_the_crash_log()
    {
        var diag = new DiagnosticService { VerboseEnabled = true };
        diag.Info("device found", tags: ["System"]);
        diag.Error("connect failed", "detail text", "A2DP", "Error");
        string crashLog = Path.Combine(_dir, "crash.log");
        File.WriteAllText(crashLog, "crash line one" + Environment.NewLine);
        var vm = new DiagnosticViewModel(diag) { CrashLogPath = crashLog, ActiveFilter = "Errors" };

        string report = vm.BuildReport();

        Assert.Contains("== Log (2 entries) ==", report);
        Assert.Contains("[System] device found", report);
        Assert.Contains("[A2DP, Error] connect failed", report);
        Assert.Contains("    detail text", report);
        Assert.Contains("crash line one", report);
        Assert.Contains(AppInfo.VersionLabel, report);
    }

    [Fact]
    public void View_model_report_names_the_last_device_but_never_its_id()
    {
        var h = new ConnectionHarness(0);
        var bt = new BluetoothService(h.Diag);
        const string id = "Bluetooth#Bluetooth00:11:22:33:44:55-aa:bb:cc:dd:ee:ff";
        bt.HandleAdded(id, "Pixel 8");
        var popup = new TrayPopupViewModel(bt, h.Service, new AudioMeterService());
        var settings = new SettingsService(Path.Combine(_dir, "settings.json"), new FakeStartup());
        settings.Current.LastDeviceId = id;
        popup.ConnectCommand.Execute(bt.Devices[0]);
        var vm = new DiagnosticViewModel(h.Diag, settings, popup) { CrashLogPath = Path.Combine(_dir, "none.log") };

        string report = vm.BuildReport();

        Assert.Contains("Last device:          Pixel 8", report);
        Assert.Contains("State:   Connected — Pixel 8", report);
        Assert.DoesNotContain("00:11:22:33:44:55", report);
        Assert.DoesNotContain("Bluetooth#", report);
    }

    [Fact]
    public void Save_report_writes_the_file_and_reports_failure_instead_of_throwing()
    {
        var diag = new DiagnosticService();
        var vm = new DiagnosticViewModel(diag) { CrashLogPath = Path.Combine(_dir, "none.log") };
        string path = Path.Combine(_dir, "report.txt");

        Assert.True(vm.SaveReport(path));
        Assert.StartsWith("BlueAmp diagnostics report", File.ReadAllText(path));

        Assert.False(vm.SaveReport(Path.Combine(_dir, "no-such-folder", "report.txt")));
        Assert.Contains(diag.Entries, e => e.Message.Contains("Couldn't save the diagnostics report"));
    }
}
