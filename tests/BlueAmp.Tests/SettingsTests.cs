using System.IO;
using BlueAmp.Models;
using BlueAmp.Services;
using BlueAmp.ViewModels;
using Xunit;

namespace BlueAmp.Tests;

/// Uses a temp folder and a fake startup registration — never the real %APPDATA%
/// or the real registry.
public sealed class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "BlueAmp.Tests." + Guid.NewGuid().ToString("N"));
    private readonly FakeStartup _startup = new();

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private SettingsService NewService(bool writeStartupEntry = true) =>
        new(SettingsPath, _startup, writeStartupEntry);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a temp folder left behind is harmless */ }
    }

    [Fact]
    public void Toggles_do_not_touch_the_live_settings_until_save()
    {
        var svc = NewService();
        var vm = new SettingsViewModel(svc);

        vm.LaunchAtStartup = false;
        vm.RememberLastDevice = false;
        vm.AutoReconnect = false;
        vm.KeepLogHistory = true;
        vm.ShowNotifications = false;
        vm.HotkeyEnabled = false;

        // The window shows the edits…
        Assert.False(vm.AutoReconnect);
        Assert.True(vm.KeepLogHistory);
        // …but nothing has changed for the app, on disk, or in the registry.
        Assert.True(svc.Current.LaunchAtStartup);
        Assert.True(svc.Current.RememberLastDevice);
        Assert.True(svc.Current.AutoReconnect);
        Assert.False(svc.Current.KeepLogHistory);
        Assert.True(svc.Current.ShowNotifications);
        Assert.True(svc.Current.HotkeyEnabled);
        Assert.False(File.Exists(SettingsPath));
        Assert.Equal(0, _startup.SetCalls + _startup.RemoveCalls);
    }

    [Fact]
    public void Save_applies_the_edits_persists_them_and_announces_it()
    {
        var svc = NewService();
        var vm = new SettingsViewModel(svc);
        int saved = 0;
        vm.Saved += () => saved++;
        vm.AutoReconnect = false;
        vm.ShowNotifications = false;
        vm.HotkeyEnabled = false;
        vm.LaunchAtStartup = false;

        vm.SaveCommand.Execute(null);

        Assert.False(svc.Current.AutoReconnect);
        Assert.False(svc.Current.ShowNotifications);
        Assert.False(svc.Current.HotkeyEnabled);
        Assert.Equal(1, saved);
        Assert.Equal(1, _startup.RemoveCalls);

        var reloaded = NewService();
        reloaded.Load();
        Assert.False(reloaded.Current.AutoReconnect);
        Assert.False(reloaded.Current.ShowNotifications);
        Assert.False(reloaded.Current.HotkeyEnabled);
        Assert.False(reloaded.Current.LaunchAtStartup);
    }

    [Fact]
    public void Save_keeps_a_last_device_that_changed_while_the_window_was_open()
    {
        var svc = NewService();
        var vm = new SettingsViewModel(svc);
        svc.Current.LastDeviceId = "connected-meanwhile";

        vm.SaveCommand.Execute(null);

        Assert.Equal("connected-meanwhile", svc.Current.LastDeviceId);
    }

    [Fact]
    public void An_abandoned_settings_window_leaves_no_trace_in_the_next_one()
    {
        var svc = NewService();
        new SettingsViewModel(svc).AutoReconnect = false;   // closed without saving

        var next = new SettingsViewModel(svc);

        Assert.True(next.AutoReconnect);
    }

    [Fact]
    public void New_settings_default_to_on_including_for_a_settings_file_from_an_older_version()
    {
        Assert.True(new AppSettings().ShowNotifications);
        Assert.True(new AppSettings().HotkeyEnabled);

        Directory.CreateDirectory(_dir);
        File.WriteAllText(SettingsPath, """{ "LaunchAtStartup": false, "AutoReconnect": false }""");
        var svc = NewService();
        svc.Load();

        Assert.False(svc.Current.AutoReconnect);
        Assert.True(svc.Current.ShowNotifications);
        Assert.True(svc.Current.HotkeyEnabled);
    }

    [Fact]
    public void Launch_at_startup_registers_the_running_executable()
    {
        var svc = NewService();

        svc.ApplyStartup();

        Assert.Equal(1, _startup.SetCalls);
        Assert.Equal(Environment.ProcessPath, _startup.RegisteredPath);
    }

    [Fact]
    public void A_debug_build_never_writes_the_startup_entry_but_may_still_remove_it()
    {
        var svc = NewService(writeStartupEntry: false);

        svc.ApplyStartup();
        Assert.Equal(0, _startup.SetCalls);

        svc.Current.LaunchAtStartup = false;
        svc.ApplyStartup();
        Assert.Equal(1, _startup.RemoveCalls);
    }

    [Fact]
    public void A_registry_failure_cannot_crash_startup_or_save_and_is_logged()
    {
        var diag = new DiagnosticService { VerboseEnabled = true };
        var svc = NewService();
        svc.Diagnostics = diag;
        _startup.Throw = true;

        svc.ApplyStartup();
        svc.Save();

        Assert.True(File.Exists(SettingsPath));   // the settings themselves were still saved
        Assert.Equal(2, diag.Entries.Count(e => e.Level == DiagnosticLevel.Warning));
    }

    [Fact]
    public void A_corrupt_settings_file_falls_back_to_defaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SettingsPath, "{ not json");
        var svc = NewService();

        svc.Load();

        Assert.True(svc.Current.AutoReconnect);
    }
}
