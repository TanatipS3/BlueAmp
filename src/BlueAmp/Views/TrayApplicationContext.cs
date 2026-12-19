using System.Drawing;
using System.IO;
using System.Windows.Forms;
using BlueAmp.Helpers;
using BlueAmp.Models;
using BlueAmp.Services;
using BlueAmp.ViewModels;

namespace BlueAmp.Views;

/// The application's root — owns the tray icon, services, view-model, and the
/// lazily-created popup/settings/diagnostics windows. Replaces the old WPF App.
internal sealed class TrayApplicationContext : ApplicationContext
{
    private const int WakeSettleMs = 4000;
    private const int BalloonMs = 4000;

    private readonly DiagnosticService _diag;
    private readonly SettingsService _settings;
    private readonly BluetoothService _bluetooth;
    private readonly AudioConnectionService _audioConn;
    private readonly AudioMeterService _audioMeter;
    private readonly TrayPopupViewModel _vm;

    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly MessageWindow _msg;

    // Loaded once at the tray's real icon size and reused for every state change.
    private readonly Icon _iconIdle;
    private readonly Icon _iconConnected;
    private readonly Icon _iconError;

    private PopupForm? _popup;
    private SettingsForm? _settingsForm;
    private DiagnosticsForm? _diagForm;

    private bool _wakeCheckPending;
    private bool _restoringLastSession;
    private bool _cleanedUp;
    private bool _hotkeyActive;

    public TrayApplicationContext()
    {
        _diag = new DiagnosticService();
        _msg  = new MessageWindow();
        Ui.Initialize(_msg);

        // Each of these also goes to crash.log on disk — the in-memory log is gone
        // the moment the process dies, which is exactly when it's needed.
        Application.ThreadException += (_, e) =>
        {
            CrashLog.Write("UI thread exception", e.Exception);
            _diag.Error(e.Exception.Message, e.Exception.ToString(), "System", "Crash");
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            CrashLog.Write("Unhandled exception (fatal)", e.ExceptionObject);
            _diag.Error((e.ExceptionObject as Exception)?.Message ?? "Fatal error",
                        e.ExceptionObject?.ToString(), "System", "Crash");
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write("Unobserved task exception", e.Exception);
            _diag.Error(e.Exception.Message, e.Exception.ToString(), "System", "Crash");
            e.SetObserved();
        };

        _settings = new SettingsService { Diagnostics = _diag };
        _settings.Load();
        _diag.VerboseEnabled = _settings.Current.KeepLogHistory;
        _settings.ApplyStartup();

        _bluetooth    = new BluetoothService(_diag);
        _audioConn    = new AudioConnectionService(_diag)
        {
            AutoReconnect = _settings.Current.AutoReconnect
        };
        _audioMeter   = new AudioMeterService();

        _vm = new TrayPopupViewModel(_bluetooth, _audioConn, _audioMeter);
        _vm.SettingsRequested    += ShowSettings;
        _vm.DiagnosticsRequested += ShowDiagnostics;
        _vm.TrayIconStateChanged += OnTrayIconStateChanged;
        _audioConn.Notice        += OnConnectionNotice;

        _iconIdle      = LoadIcon("tray-idle.ico");
        _iconConnected = LoadIcon("tray-connected.ico");
        _iconError     = LoadIcon("tray-error.ico");

        _menu = BuildMenu();
        _tray = new NotifyIcon
        {
            Visible          = true,
            Text             = "BlueAmp — No device connected",
            Icon             = _iconIdle,
            ContextMenuStrip = _menu
        };
        _tray.MouseClick += OnTrayClick;
        _tray.MouseClick += OnTrayMiddleClick;

        _bluetooth.EnumerationCompleted += OnEnumerationCompleted;
        _bluetooth.Start();

        _msg.Suspending    += OnSystemSuspending;
        _msg.Resumed       += OnSystemResumed;
        _msg.HotkeyPressed += () => ToggleConnection("hotkey");
        _msg.ShowRequested += OnShowRequested;
        ApplyHotkey();

        _diag.Info($"BlueAmp started — {AppInfo.VersionLabel}", tags: ["System"]);
    }

    // ── Tray interaction ──────────────────────────────────────────────────────

    private void OnTrayClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        // Toggle knows when this very click already closed the popup (the mouse-down
        // on the tray deactivates it first), so the icon really does open and close it.
        EnsurePopup().Toggle();
    }

    private PopupForm EnsurePopup()
    {
        _popup ??= new PopupForm(_vm, _diag);
        _popup.FooterHint = HotkeyHint();
        return _popup;
    }

    /// Shown in the popup footer only while the shortcut is really registered.
    private string? HotkeyHint() => _hotkeyActive ? SettingsViewModel.HotkeyText : null;

    private void OnTrayMiddleClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Middle) ToggleConnection("tray middle-click");
    }

    /// A second launch asked the running instance to show itself. Opens the popup
    /// the way a left click on the tray icon does (but never closes an open one).
    private void OnShowRequested()
    {
        _diag.Info("BlueAmp was launched again — showing the running instance", tags: ["System"]);
        if (_popup is { Visible: true }) { _popup.Activate(); return; }
        EnsurePopup().ShowNearTray();
    }

    /// Hotkey and middle-click: connected → disconnect, otherwise connect to the
    /// last device used.
    private void ToggleConnection(string source)
    {
        var outcome = _vm.ToggleConnection(_settings.Current.LastDeviceId);
        _diag.Info(outcome switch
        {
            TrayPopupViewModel.ToggleOutcome.Disconnected => $"Disconnected by {source}",
            TrayPopupViewModel.ToggleOutcome.Cancelled    => $"Connect cancelled by {source}",
            TrayPopupViewModel.ToggleOutcome.Connecting   => $"Connecting to the last device by {source}",
            _ => _settings.Current.LastDeviceId is null
                ? $"Nothing to connect to by {source} — no device has been connected yet"
                : $"Nothing to connect to by {source} — the last device isn't in the device list"
        }, tags: ["System"]);

        // Pressing a shortcut and seeing nothing happen looks broken — say why.
        if (outcome == TrayPopupViewModel.ToggleOutcome.NoDevice
            && NotificationText.ShouldShow(_settings.Current.ShowNotifications, _popup is { Visible: true }))
            _tray.ShowBalloonTip(BalloonMs, "No phone to connect to",
                _settings.Current.LastDeviceId is null
                    ? "Connect a phone from the BlueAmp popup once; the shortcut will use it from then on."
                    : "The last phone isn't in the paired device list. Open BlueAmp to pick one.",
                ToolTipIcon.Info);
    }

    /// Registers or releases Ctrl+Alt+B to match the setting.
    private void ApplyHotkey()
    {
        if (!_settings.Current.HotkeyEnabled)
        {
            _msg.UnregisterToggleHotkey();
            _hotkeyActive = false;
        }
        else if (!(_hotkeyActive = _msg.RegisterToggleHotkey()))
            _diag.Warn($"Couldn't register the {SettingsViewModel.HotkeyText} hotkey — another program is using it, or Ctrl+Alt+B types a character on this keyboard layout",
                       tags: ["System"]);

        if (_popup is not null) _popup.FooterHint = HotkeyHint();
    }

    // ── Tray menu ─────────────────────────────────────────────────────────────

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true };
        menu.Items.Add("Settings",    null, (_, _) => ShowSettings());
        menu.Items.Add("Diagnostics", null, (_, _) => ShowDiagnostics());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit",        null, (_, _) => ExitApp());

        // The device list is built when the menu opens, so it costs nothing while closed.
        menu.Opening += (_, _) => RebuildDeviceItems();
        return menu;
    }

    private static readonly object DeviceItemTag = new();

    private void RebuildDeviceItems()
    {
        for (int i = _menu.Items.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(_menu.Items[i].Tag, DeviceItemTag)) continue;
            var old = _menu.Items[i];
            _menu.Items.RemoveAt(i);
            old.Dispose();
        }

        int at = 0;
        foreach (var device in _bluetooth.Devices)
        {
            var target = device;
            bool connected  = device == _vm.ConnectedDevice && device.State == DeviceConnectionState.Connected;
            bool connecting = device.State == DeviceConnectionState.Connecting;

            var item = new ToolStripMenuItem(connecting ? $"{device.Name} (connecting…)" : device.Name)
            {
                Checked = connected,
                Tag     = DeviceItemTag
            };
            item.Click += (_, _) =>
            {
                // Clicking the connected device disconnects it; one that is still
                // connecting gets cancelled; anything else connects.
                if (target == _vm.ConnectedDevice && target.State == DeviceConnectionState.Connected)
                    _vm.DisconnectCommand.Execute(null);
                else if (target.State == DeviceConnectionState.Connecting)
                    _vm.CancelCommand.Execute(null);
                else
                    _vm.ConnectCommand.Execute(target);
            };
            _menu.Items.Insert(at++, item);
        }

        if (at == 0)
            _menu.Items.Insert(at++, new ToolStripMenuItem("No paired devices") { Enabled = false, Tag = DeviceItemTag });
        _menu.Items.Insert(at, new ToolStripSeparator { Tag = DeviceItemTag });
    }

    // ── Notifications ─────────────────────────────────────────────────────────

    private void OnConnectionNotice(ConnectionNotice notice, BluetoothDeviceInfo? device, string? reason)
    {
        if (!NotificationText.ShouldShow(_settings.Current.ShowNotifications, _popup is { Visible: true })) return;

        // Restoring the last session at startup is the app's idea, not the user's:
        // a phone that isn't around must not greet every login with a failure balloon.
        if (_restoringLastSession && notice == ConnectionNotice.ConnectFailed) return;

        var (title, text, isProblem) = NotificationText.For(notice, device?.Name, reason);
        _tray.ShowBalloonTip(BalloonMs, title, text, isProblem ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }

    // ── Auto-connect / last device / sleep-wake (ported from WPF App) ──────────

    private void OnEnumerationCompleted()
    {
        // For trying a build without it grabbing the phone (e.g. while another
        // BlueAmp is playing): BLUEAMP_NO_AUTOCONNECT=1 skips the startup restore.
        if (Environment.GetEnvironmentVariable("BLUEAMP_NO_AUTOCONNECT") == "1")
        {
            _diag.Info("Startup restore skipped (BLUEAMP_NO_AUTOCONNECT=1)", tags: ["System"]);
            return;
        }
        if (_settings.Current.RememberLastDevice != true) return;
        if (_settings.Current.LastDeviceId is null) return;

        var device = _bluetooth.Devices.FirstOrDefault(d => d.Id == _settings.Current.LastDeviceId);
        if (device is null) return;

        _diag.Info($"Restoring last session — connecting to {device.Name}", tags: ["System"]);
        Ui.Post(() => _ = RestoreLastSessionAsync(device));
    }

    private async Task RestoreLastSessionAsync(BluetoothDeviceInfo device)
    {
        _restoringLastSession = true;
        try { await _vm.ConnectCommand.ExecuteAsync(device); }
        finally { _restoringLastSession = false; }
    }

    private void OnTrayIconStateChanged(DeviceConnectionState state)
    {
        // Always recorded: the shortcut and middle-click connect to "the last phone"
        // even when reconnecting at startup (Remember last device) is turned off.
        if (state == DeviceConnectionState.Connected
            && _vm.ConnectedDevice is { } dev
            && _settings.Current.LastDeviceId != dev.Id)
        {
            _settings.Current.LastDeviceId = dev.Id;
            _settings.Save();
        }

        UpdateTrayIcon(state);
    }

    private void OnSystemSuspending()
    {
        _diag.Info("System is going to sleep", tags: ["System"]);
        _audioConn.OnSuspending();
    }

    private void OnSystemResumed()
    {
        _diag.Info("System resumed from sleep", tags: ["System"]);
        _audioConn.OnResumed();

        // Windows sends two resume messages for one wake-up; one check is enough.
        if (_wakeCheckPending) return;
        _wakeCheckPending = true;

        // Give Windows a moment to notice the old connection died during sleep; if it
        // does, the dropped-connection handler is already reconnecting on its own.
        Task.Delay(WakeSettleMs).ContinueWith(_ => Ui.Post(() =>
        {
            _wakeCheckPending = false;
            if (_cleanedUp) return;

            // Null unless a device was connected (or reconnecting) when the system
            // went to sleep and isn't any more — and never after the user disconnected.
            var device = _audioConn.TakeWakeReconnectTarget();
            if (device is null) return;
            if (!_settings.Current.AutoReconnect && !_settings.Current.RememberLastDevice) return;
            if (!_bluetooth.Devices.Contains(device))
            {
                _diag.Warn($"Not reconnecting after wake — {device.Name} is no longer in the paired device list",
                           tags: ["System"]);
                return;
            }

            _diag.Info($"Reconnecting after wake — {device.Name}", tags: ["System"]);
            // Retries on a schedule: the Bluetooth stack is often not ready yet.
            _ = _audioConn.ReconnectAsync(device);
        }));
    }

    // ── Tray icon visuals ─────────────────────────────────────────────────────

    private void UpdateTrayIcon(DeviceConnectionState state)
    {
        var tooltip = state switch
        {
            DeviceConnectionState.Connected  => $"BlueAmp — {_vm.ConnectedDevice?.Name ?? "Connected"}",
            DeviceConnectionState.Connecting => "BlueAmp — Connecting…",
            DeviceConnectionState.Error      => "BlueAmp — Connection failed",
            _                                => "BlueAmp — No device connected"
        };

        _tray.Icon = state switch
        {
            DeviceConnectionState.Connected => _iconConnected,
            DeviceConnectionState.Error     => _iconError,
            _                               => _iconIdle
        };
        _tray.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
    }

    /// Loads an icon at the size the tray actually draws (16 px at 100%, larger on
    /// high-DPI screens) so Windows doesn't have to scale it. Always returns an icon
    /// this class owns and may dispose.
    private static Icon LoadIcon(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        try { if (File.Exists(path)) return new Icon(path, SystemInformation.SmallIconSize); }
        catch { /* unreadable icon file — fall back below */ }
        // A private copy: disposing the shared SystemIcons.Application would break
        // it for everything else in the process.
        return (Icon)SystemIcons.Application.Clone();
    }

    // ── Windows ───────────────────────────────────────────────────────────────

    private void ShowSettings()
    {
        if (_settingsForm is null || _settingsForm.IsDisposed)
        {
            _settingsForm = new SettingsForm(new SettingsViewModel(_settings), OnSettingsSaved);
        }
        _settingsForm.Show();
        _settingsForm.WindowState = FormWindowState.Normal;
        _settingsForm.Activate();
    }

    private void OnSettingsSaved()
    {
        _diag.VerboseEnabled     = _settings.Current.KeepLogHistory;
        _audioConn.AutoReconnect = _settings.Current.AutoReconnect;
        ApplyHotkey();
    }

    private void ShowDiagnostics()
    {
        if (_diagForm is null || _diagForm.IsDisposed)
        {
            var vm = new DiagnosticViewModel(_diag, _settings, _vm);
            _diagForm = new DiagnosticsForm(vm);
            _diagForm.SaveReportRequested += () => SaveReport(vm);
        }
        _diagForm.Show();
        _diagForm.WindowState = FormWindowState.Normal;
        _diagForm.Activate();
    }

    private void SaveReport(DiagnosticViewModel vm)
    {
        using var dialog = new SaveFileDialog
        {
            Title      = "Save BlueAmp diagnostics report",
            Filter     = "Text file (*.txt)|*.txt",
            FileName   = $"BlueAmp-report-{DateTime.Now:yyyyMMdd-HHmm}.txt",
            DefaultExt = "txt"
        };
        if (dialog.ShowDialog(_diagForm) != DialogResult.OK) return;
        if (vm.SaveReport(dialog.FileName))
            _diag.Info("Diagnostics report saved", dialog.FileName, "System");
    }

    // ── Lifetime ──────────────────────────────────────────────────────────────

    private void ExitApp()
    {
        Cleanup();
        ExitThread();
    }

    /// Safe to call more than once: Exit runs it, and so does Dispose afterwards.
    private void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;

        _audioConn.Notice -= OnConnectionNotice;
        _bluetooth.Dispose();
        _audioConn.Dispose();
        _audioMeter.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _menu.Dispose();
        _popup?.Dispose();
        _settingsForm?.Dispose();
        _diagForm?.Dispose();
        _msg.Dispose();   // also releases the hotkey
        _iconIdle.Dispose();
        _iconConnected.Dispose();
        _iconError.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Cleanup();
        base.Dispose(disposing);
    }
}
