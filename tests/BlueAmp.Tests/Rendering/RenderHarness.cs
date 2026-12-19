using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Windows.Forms;
using BlueAmp.Models;
using BlueAmp.Services;
using BlueAmp.ViewModels;
using BlueAmp.Views;
using Xunit;

namespace BlueAmp.Tests.Rendering;

/// Draws every window in every state to PNG files so the UI can be reviewed without
/// a phone, a tray or even a visible window.
///
///     $env:BLUEAMP_RENDER_DIR = "C:\some\folder"; dotnet test BlueAmp.slnx -c Release --filter RenderHarness
///
/// Does nothing unless BLUEAMP_RENDER_DIR is set, so normal test runs and CI skip it.
/// BLUEAMP_RENDER_SCALES (default "1,1.5,2") picks the display scale factors.
///
/// What it cannot show: animation, the DWM rounded corners and shadow, the dark
/// title bars, and where the popup lands on screen — the forms are painted off-screen
/// with DrawToBitmap. WinForms also never lets a window be taller than the desktop,
/// so the tallest 200% renders are cut off at the bottom on a small display.
[Collection("WinForms windows")]
public class RenderHarness
{
    [Fact]
    public void Renders_every_window_state()
    {
        var dir = Environment.GetEnvironmentVariable("BLUEAMP_RENDER_DIR");
        if (string.IsNullOrWhiteSpace(dir)) return;
        Directory.CreateDirectory(dir);

        var scales = (Environment.GetEnvironmentVariable("BLUEAMP_RENDER_SCALES") ?? "1,1.5,2")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();

        // WinForms needs a single-threaded apartment; xUnit's workers are MTA.
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { foreach (var scale in scales) RenderAll(dir, scale); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Xunit.Sdk.XunitException("Render harness failed: " + failure);
    }

    /// Opt-in (BLUEAMP_LIVE_SMOKE=1, plus BLUEAMP_RENDER_DIR for screenshots): shows
    /// the real popup next to the tray for about three seconds, pumps messages and
    /// walks it through connecting → connected → error. Checks what DrawToBitmap
    /// can't — the frame timer, the animated height staying anchored to the tray
    /// corner, Toggle(), and that nothing keeps running once the popup is hidden.
    [Fact]
    public void Live_popup_stays_anchored_and_stops_animating_when_hidden()
    {
        if (Environment.GetEnvironmentVariable("BLUEAMP_LIVE_SMOKE") != "1") return;
        var dir = Environment.GetEnvironmentVariable("BLUEAMP_RENDER_DIR");

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { LiveSmoke(dir); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Xunit.Sdk.XunitException("Live smoke failed: " + failure);
    }

    private static void LiveSmoke(string? dir)
    {
        // Same DPI mode as the app (only takes effect if no window exists yet, i.e.
        // when this test is run on its own with --filter).
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        var diag = new DiagnosticService();
        var bluetooth = new BluetoothService(diag);
        for (int i = 0; i < 3; i++)
            bluetooth.Devices.Add(new BluetoothDeviceInfo { Id = "dev-" + i, Name = DeviceNames[i] });
        var vm = new TrayPopupViewModel(bluetooth, new AudioConnectionService(diag), new AudioMeterService());
        using var form = new PopupForm(vm, diag);
        var scene = new Scene(vm, bluetooth.Devices, form);

        form.Toggle();
        Pump(500);
        Assert.True(form.Visible, "the popup closed itself — another window took the focus during the test; run it again");
        var idle = form.Bounds;
        Capture(form, dir, "live-1-available");

        scene.Devices[0].State = DeviceConnectionState.Connecting;
        Set(vm, nameof(TrayPopupViewModel.OverallState), DeviceConnectionState.Connecting);
        Pump(500);
        Capture(form, dir, "live-2-connecting");

        Connect(scene);
        scene.Devices[0].IsAudioActive = true;
        var rng = new Random(3);
        var heights = new List<int>();
        for (int i = 0; i < 24; i++)
        {
            vm.PeakHistory.RemoveAt(0);
            vm.PeakHistory.Add(0.15 + rng.NextDouble() * 0.7);
            Pump(40);
            heights.Add(form.Height);
            // Whatever the height is mid-animation, the tray-side edge must not move.
            Assert.True(form.Bottom == idle.Bottom || form.Top == idle.Top, $"popup drifted: {form.Bounds} vs {idle}");
            Assert.Equal(idle.Right, form.Right);
        }
        Assert.True(form.Height > idle.Height, "connected popup should be taller than the idle one");
        Assert.True(IsAnimating(form), "level bars should be animating while audio is flowing");
        Capture(form, dir, "live-3-connected");
        if (dir is not null) File.WriteAllText(Path.Combine(dir, "live-heights.txt"), string.Join(" ", heights));

        scene.Devices[0].State = DeviceConnectionState.Available;
        scene.Devices[1].State = DeviceConnectionState.Error;
        Set(vm, nameof(TrayPopupViewModel.ConnectedDevice), null);
        Set(vm, nameof(TrayPopupViewModel.ErrorMessage), "The phone refused the audio connection. (0x8007048F)");
        Set(vm, nameof(TrayPopupViewModel.OverallState), DeviceConnectionState.Error);
        Pump(500);
        Assert.True(form.Bottom == idle.Bottom || form.Top == idle.Top, $"popup drifted: {form.Bounds} vs {idle}");
        Capture(form, dir, "live-4-error");
        Pump(300);
        Assert.False(IsAnimating(form), "nothing is moving in the error state, so the frame timer must be off");

        form.Toggle();
        Pump(100);
        Assert.False(form.Visible);
        Assert.False(IsAnimating(form), "no timer may run while the popup is hidden");

        form.Toggle();   // hidden on purpose, not by the tray click, so this reopens it
        Pump(300);
        Assert.True(form.Visible);
        form.Toggle();
        Pump(50);
        Assert.False(form.Visible);

        // The framed windows, for their dark title bars (nothing is saved or changed).
        using (var settings = new SettingsForm(new SettingsViewModel(new SettingsService()), () => { }))
        {
            settings.Show();
            Pump(400);
            Capture(settings, dir, "live-5-settings");
        }
        var log = new DiagnosticService { VerboseEnabled = true };
        FillLog(log);
        using (var diagnostics = new DiagnosticsForm(new DiagnosticViewModel(log)))
        {
            diagnostics.Show();
            diagnostics.SelectIndex(9);
            Pump(400);
            Capture(diagnostics, dir, "live-6-diagnostics");
        }
    }

    private static bool IsAnimating(CanvasForm form) =>
        (bool)typeof(CanvasForm).GetProperty("IsAnimating", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;

    private static void Pump(int milliseconds)
    {
        var until = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < until)
        {
            Application.DoEvents();
            Thread.Sleep(4);
        }
    }

    private static void Capture(Form form, string? dir, string name)
    {
        if (dir is null) return;
        Directory.CreateDirectory(dir);
        var area = Rectangle.Inflate(form.Bounds, 28, 28);
        using var bitmap = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap)) g.CopyFromScreen(area.Location, Point.Empty, area.Size);
        bitmap.Save(Path.Combine(dir, name + ".png"), ImageFormat.Png);
    }

    private static void RenderAll(string dir, float scale)
    {
        string suffix = Math.Abs(scale - 1f) < 0.001f ? "" : $"@{(int)MathF.Round(scale * 100)}";

        Popup(dir, "popup-empty" + suffix, scale, devices: 0, _ => { });
        Popup(dir, "popup-available" + suffix, scale, devices: 3, _ => { });
        Popup(dir, "popup-connecting" + suffix, scale, devices: 3, s =>
        {
            s.Devices[0].State = DeviceConnectionState.Connecting;
            Set(s.Vm, nameof(TrayPopupViewModel.OverallState), DeviceConnectionState.Connecting);
        });
        Popup(dir, "popup-connected" + suffix, scale, devices: 3, s =>
        {
            Connect(s);
            s.Devices[0].IsAudioActive = true;
            var rng = new Random(7);
            for (int i = 0; i < s.Vm.PeakHistory.Count; i++)
                s.Vm.PeakHistory[i] = Math.Clamp(0.12 + 0.55 * Math.Abs(Math.Sin(i * 0.55)) + rng.NextDouble() * 0.3, 0, 1);
        });
        Popup(dir, "popup-connected-silent" + suffix, scale, devices: 2, s =>
        {
            Connect(s);
            s.Form.SessionSummary = "Connected for 1h 12m · 2 reconnects";
            s.Form.FooterHint = "Ctrl+Alt+B";
        });
        Popup(dir, "popup-error" + suffix, scale, devices: 3, s =>
        {
            s.Devices[1].State = DeviceConnectionState.Error;
            Set(s.Vm, nameof(TrayPopupViewModel.OverallState), DeviceConnectionState.Error);
            Set(s.Vm, nameof(TrayPopupViewModel.ErrorMessage),
                "The phone refused the audio connection. Make sure Bluetooth is on, the phone is unlocked and " +
                "not already playing through another device, then try again. (0x8007048F)");
        });
        Popup(dir, "popup-scroll" + suffix, scale, devices: 9, s =>
        {
            // Keyboard focus: Down three times lands on the third row.
            var key = typeof(CanvasForm).GetMethod("HandleKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (int i = 0; i < 3; i++) key.Invoke(s.Form, [Keys.Down]);
        });

        using (var settings = new SettingsForm(new SettingsViewModel(new SettingsService()), () => { }))
        {
            settings.ScaleOverride = scale;
            Save(settings, dir, "settings" + suffix);
        }

        var diag = new DiagnosticService { VerboseEnabled = true };
        using (var empty = new DiagnosticsForm(new DiagnosticViewModel(diag)))
        {
            empty.ScaleOverride = scale;
            Save(empty, dir, "diagnostics-empty" + suffix);
        }

        FillLog(diag);
        using (var full = new DiagnosticsForm(new DiagnosticViewModel(diag)))
        {
            full.ScaleOverride = scale;
            full.SelectIndex(9);
            Save(full, dir, "diagnostics" + suffix);
        }
        var filteredVm = new DiagnosticViewModel(diag) { ActiveFilter = "Errors" };
        using (var filtered = new DiagnosticsForm(filteredVm))
        {
            filtered.ScaleOverride = scale;
            Save(filtered, dir, "diagnostics-errors" + suffix);
        }
    }

    // ── Popup scenes ──────────────────────────────────────────────────────────

    private sealed record Scene(TrayPopupViewModel Vm, IList<BluetoothDeviceInfo> Devices, PopupForm Form);

    private static readonly string[] DeviceNames =
    [
        "Pixel 8 Pro", "Galaxy S24 Ultra", "iPhone 15", "Tanatip's very long-named work phone (OnePlus 12R)",
        "Xperia 1 VI", "Nothing Phone (2a)", "Redmi Note 13", "Fairphone 5", "Moto Edge 50"
    ];

    private static void Popup(string dir, string name, float scale, int devices, Action<Scene> arrange)
    {
        var diag = new DiagnosticService();
        var bluetooth = new BluetoothService(diag);   // never started: the list is filled by hand
        for (int i = 0; i < devices; i++)
            bluetooth.Devices.Add(new BluetoothDeviceInfo { Id = "dev-" + i, Name = DeviceNames[i] });
        var vm = new TrayPopupViewModel(bluetooth, new AudioConnectionService(diag), new AudioMeterService());

        using var form = new PopupForm(vm, diag) { ScaleOverride = scale };
        arrange(new Scene(vm, bluetooth.Devices, form));
        Save(form, dir, name);
    }

    private static void Connect(Scene s)
    {
        s.Devices[0].State = DeviceConnectionState.Connected;
        Set(s.Vm, nameof(TrayPopupViewModel.ConnectedDevice), s.Devices[0]);
        Set(s.Vm, nameof(TrayPopupViewModel.OverallState), DeviceConnectionState.Connected);
        Set(s.Vm, nameof(TrayPopupViewModel.SampleRateText), "48 kHz");
        Set(s.Vm, nameof(TrayPopupViewModel.BitDepthText), "16-bit");
        Set(s.Vm, nameof(TrayPopupViewModel.ChannelsText), "Stereo");
    }

    /// The view-model's state setters are private (only the services drive them), so
    /// the harness reaches them by reflection rather than widening the view-model.
    private static void Set(object target, string property, object? value) =>
        target.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
              .SetValue(target, value);

    private static void FillLog(DiagnosticService diag)
    {
        diag.Info("BlueAmp started — v1.0.0 · built Dec 19, 14:02", tags: ["System"]);
        diag.Info("Scanning for Bluetooth audio devices…", tags: ["System"]);
        diag.Info("Found: Pixel 8 Pro", tags: ["System"]);
        diag.Info("Found: Galaxy S24 Ultra", tags: ["System"]);
        diag.Info("Restoring last session — connecting to Pixel 8 Pro", tags: ["System"]);
        diag.Info("Opening A2DP sink connection", "Device id: Bluetooth#Bluetoothf4:4e:fc:11:22:33-a0:b1:c2:d3:e4:f5", "A2DP");
        diag.Success("Connected to Pixel 8 Pro", "AudioPlaybackConnection opened in 1.42 s", "A2DP");
        diag.Info("Popup: activated 'settings'", tags: ["UI"]);
        diag.Warn("Audio stream dropped — reconnecting (attempt 1 of 5)", "The phone closed the connection", "A2DP");
        diag.Error("Could not reconnect to Pixel 8 Pro because the phone did not answer the audio connection request in time",
            "System.TimeoutException: The operation has timed out.\r\n" +
            "   at BlueAmp.Services.AudioConnectionService.OpenAsync(BluetoothDeviceInfo device, CancellationToken ct)\r\n" +
            "   at BlueAmp.Services.AudioConnectionService.RunReconnectLoopAsync(BluetoothDeviceInfo device)\r\n" +
            "HRESULT 0x8007048F — The device is not connected.", "A2DP", "System");
        diag.Warn("Memory usage high: 131 MB", tags: ["System"]);
        diag.Success("Connected to Pixel 8 Pro", "Reconnected after 2 attempts", "A2DP");
        diag.Error("Could not open Bluetooth settings", "The system cannot find the file specified.", "UI");
    }

    private static void Save(CanvasForm form, string dir, string name)
    {
        form.SnapForRender();
        using var bitmap = new Bitmap(form.Width, form.Height, PixelFormat.Format32bppArgb);
        form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
        bitmap.Save(Path.Combine(dir, name + ".png"), ImageFormat.Png);
    }
}
