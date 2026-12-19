using System.IO;
using System.Text.Json;
using BlueAmp.Models;
using Microsoft.Win32;

namespace BlueAmp.Services;

/// Where "launch at startup" is recorded. An interface so tests never touch the
/// real registry.
internal interface IStartupRegistration
{
    void Set(string exePath);
    void Remove();
}

/// The per-user Run key: HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run.
internal sealed class RegistryStartupRegistration : IStartupRegistration
{
    private const string StartupRegKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupRegValue = "BlueAmp";

    public void Set(string exePath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRegKey, writable: true);
        key?.SetValue(StartupRegValue, $"\"{exePath}\"");
    }

    public void Remove()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRegKey, writable: true);
        key?.DeleteValue(StartupRegValue, throwOnMissingValue: false);
    }
}

public class SettingsService
{
    private static readonly string DefaultSettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "BlueAmp", "settings.json");

    // A debug run (dotnet run) must not re-point the startup entry at bin\Debug.
#if DEBUG
    private const bool DefaultWriteStartupEntry = false;
#else
    private const bool DefaultWriteStartupEntry = true;
#endif

    private readonly string _settingsPath;
    private readonly IStartupRegistration _startup;
    private readonly bool _writeStartupEntry;

    public AppSettings Current { get; private set; } = new();

    /// Where problems get logged (a save that failed, a registry error). Optional.
    public DiagnosticService? Diagnostics { get; set; }

    public SettingsService()
        : this(DefaultSettingsPath, new RegistryStartupRegistration(), DefaultWriteStartupEntry) { }

    internal SettingsService(string settingsPath, IStartupRegistration startup, bool writeStartupEntry = true)
    {
        _settingsPath = settingsPath;
        _startup = startup;
        _writeStartupEntry = writeStartupEntry;
    }

    public void Load()
    {
        if (!File.Exists(_settingsPath)) return;
        try
        {
            var json = File.ReadAllText(_settingsPath);
            Current = JsonSerializer.Deserialize<AppSettings>(json) ?? new();
        }
        catch (Exception ex)
        {
            // corrupt or unreadable settings — use defaults
            Diagnostics?.Warn("Settings file couldn't be read — using defaults", ex.Message, "System");
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            var json = JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true });

            // Write to a side file and swap it in, so a crash or power loss mid-save
            // can never leave a half-written settings.json (which would silently reset
            // every setting to its default).
            var temp = _settingsPath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _settingsPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Disk full / file locked — keep running with the in-memory settings.
            Diagnostics?.Error("Settings couldn't be saved — they will be lost when BlueAmp exits",
                               ex.Message, "System");
        }
        ApplyStartupRegistry();
    }

    // Call on every app launch to keep the registry entry in sync with the current exe path.
    public void ApplyStartup() => ApplyStartupRegistry();

    private void ApplyStartupRegistry()
    {
        // The registry can refuse (policy, permissions, a locked hive). That must
        // never take down startup or a settings save.
        try
        {
            if (!Current.LaunchAtStartup)
            {
                _startup.Remove();
                return;
            }

            if (!_writeStartupEntry) return;   // debug build: removing is fine, writing is not

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath)) return;
            _startup.Set(exePath);
        }
        catch (Exception ex)
        {
            Diagnostics?.Warn("Couldn't update the \"launch at startup\" registry entry", ex.Message, "System");
        }
    }
}
