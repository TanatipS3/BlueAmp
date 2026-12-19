using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using BlueAmp.Helpers;
using BlueAmp.Models;
using BlueAmp.Services;
using BlueAmp.ViewModels;

namespace BlueAmp.Views;

/// The tray popup, rendered entirely with GDI+ on one borderless form — no child
/// controls, which keeps the memory footprint tiny.
///
/// Structure, top to bottom: a hero that reflects the connection state (and owns the
/// connected / connecting device), the remaining devices as a quieter scrollable
/// list, and a footer. The layout is measured once per change (Relayout), not per
/// paint; painting only reads the rectangles it produced.
///
/// Nothing runs while the popup is hidden: view-model changes just mark the layout
/// dirty, and the frame timer (CanvasForm) only exists while something is moving.
internal sealed class PopupForm : CanvasForm
{
    private const int Slots = 24;                 // length of the view-model's peak history
    private const int Bars = Slots * 2 - 1;       // mirrored around the newest sample

    private const float OpenSeconds   = 0.14f;
    private const float ResizeSeconds = 0.16f;
    private const float StateSeconds  = 0.22f;
    private const float AttackTau     = 0.030f;   // level bars rise fast…
    private const float DecayTau      = 0.260f;   // …and fall slowly
    private const float SpinDegPerSec = 320f;

    private const int ToggleGuardMs     = 300;    // a click this soon after a deactivate is the same click
    private const int SlowClickGuardMs  = 1500;

    private readonly TrayPopupViewModel _vm;
    private readonly DiagnosticService _diag;
    private readonly List<BluetoothDeviceInfo> _tracked = new();
    private readonly MethodInvoker _relayoutCallback;

    // ── Layout results (device pixels) ────────────────────────────────────────
    private readonly List<BluetoothDeviceInfo> _rows = new();
    private readonly List<string> _rowIds = new();
    private readonly List<int> _rowButtonW = new();
    private readonly ScrollModel _scroll = new();

    private BluetoothDeviceInfo? _heroDevice;
    private string _title = "", _sub = "";
    private string? _heroAction;
    private Rectangle _rHeader, _rIcon, _rTitle, _rSub, _rHeroBtn;
    private Rectangle _rVis, _rBars, _rStats, _rError, _rErrorLink, _rEmptyBtn, _rListLabel, _rList;
    private Rectangle _rSettings, _rDiagnostics;
    private int _heroBottom, _footerH, _rowH, _targetH;
    private int _activeChipW, _silentChipW;
    private string _footerRight = "";
    private bool _layoutDirty = true, _relayoutPosted;

    // ── Animation state ───────────────────────────────────────────────────────
    private float _curH, _hFrom, _hT = 1f;
    private float _openT = 1f;
    private float _stateT = 1f;
    private DeviceConnectionState _shownState = DeviceConnectionState.Available;
    private Color _fromColor = Theme.TextMuted, _heroColor = Theme.TextMuted;
    private float _fromWash, _wash;
    private float _spin, _pulse;
    private readonly float[] _levels = new float[Slots];
    private float _ring;                 // smoothed overall level, drives the hero halo
    private int _staleSlots;             // history slots recorded before this showing
    private bool _lastActive;

    // ── Cached drawing objects ────────────────────────────────────────────────
    private LinearGradientBrush? _washBrush;
    private (int argb, int w, int h) _washKey;
    private LinearGradientBrush? _barBrush;
    private Pen? _barPen, _glowPen;
    private Rectangle _barKey;

    // ── Placement ─────────────────────────────────────────────────────────────
    private bool _placed, _dwmRounded, _hidingOnPurpose;
    private Rectangle _area;
    private Native.Edge _edge = Native.Edge.Bottom;
    private int _monitorDpi;
    private Size _regionSize;
    private long _deactivatedAt = -1;   // TickCount64 of the last hide-by-deactivation, or -1
    private Point _deactivatedCursor;
    private bool _deactivatedByPress;

    public PopupForm(TrayPopupViewModel vm, DiagnosticService diag)
    {
        _vm = vm;
        _diag = diag;
        _relayoutCallback = RelayoutIfDirty;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar   = false;
        StartPosition   = FormStartPosition.Manual;
        BackColor       = Theme.PopupBg;
        Text            = "BlueAmp";

        _vm.PropertyChanged += OnVmChanged;
        _vm.Devices.CollectionChanged += OnDevicesChanged;
        _vm.PeakHistory.CollectionChanged += OnPeakChanged;
        TrackDevices();

        Relayout(snap: true);
    }

    // ── Hooks for the application root ────────────────────────────────────────

    /// One slim line in the connected hero, e.g. "Connected for 1h 12m · 2 reconnects".
    /// Drawn when non-empty; set it whenever the text changes.
    internal string? SessionSummary
    {
        get => _sessionSummary;
        set
        {
            if (_sessionSummary == value) return;
            _sessionSummary = value;
            if (Visible) Invalidate(_rVis);
        }
    }
    private string? _sessionSummary;

    // The view-model builds its summary on every read; a repaint can happen 60 times
    // a second and the text only changes by the minute, so read it once a second.
    private string? _summaryCache;
    private long _summaryReadAt;

    private string SummaryLabel()
    {
        if (!string.IsNullOrWhiteSpace(_sessionSummary)) return _sessionSummary!;
        if (_vm.ConnectedSince is null) return "Audio stream";
        long now = Environment.TickCount64;
        if (_summaryCache is null || now - _summaryReadAt >= 1000)
        {
            _summaryCache = _vm.SessionSummaryText;
            _summaryReadAt = now;
        }
        return _summaryCache;
    }

    /// Short hint on the right of the footer, e.g. "Ctrl+Alt+B". When set it takes
    /// the place of the build time (the version number stays).
    internal string? FooterHint
    {
        get => _footerHint;
        set
        {
            if (_footerHint == value) return;
            _footerHint = value;
            RequestRelayout();
        }
    }
    private string? _footerHint;

    /// Shows the popup next to the tray, on the monitor that has the taskbar.
    public void ShowNearTray()
    {
        MotionEnabled = Native.AnimationsEnabled();
        ResolvePlacement();
        Relayout(snap: true);

        // The meter is paused while hidden, so the history still holds the levels
        // from last time. Treat them as silence until fresh samples replace them.
        _staleSlots = Slots;
        Array.Clear(_levels);
        _ring = 0f;

        _openT = MotionEnabled ? 0f : 1f;
        Opacity = MotionEnabled ? 0d : OpaqueEnough;
        ApplyBounds();
        Show();
        Activate();
        Animate();
    }

    /// For the tray icon's click. Opens the popup, or closes it if it is open — and
    /// does nothing when the popup was closed a moment ago by that very click (the
    /// mouse-down on the tray deactivates the popup before the click arrives, and
    /// reopening it then would make the icon impossible to toggle).
    public void Toggle()
    {
        if (Visible)
        {
            HideOnPurpose();
            return;
        }

        long elapsed = _deactivatedAt < 0 ? long.MaxValue : Environment.TickCount64 - _deactivatedAt;
        bool sameClick = elapsed < ToggleGuardMs;
        // A slow press: the button was already down when we lost activation and the
        // pointer has not moved since.
        if (!sameClick && _deactivatedByPress && elapsed < SlowClickGuardMs)
        {
            var p = Cursor.Position;
            sameClick = Math.Abs(p.X - _deactivatedCursor.X) <= 4 && Math.Abs(p.Y - _deactivatedCursor.Y) <= 4;
        }
        _deactivatedAt = -1;   // one click is forgiven once
        if (sameClick) return;

        ShowNearTray();
    }

    // ── Window plumbing ───────────────────────────────────────────────────────

    // Kept just below 1.0 so the window stays layered: dropping the layered style at
    // the end of every fade-in would rebuild the window frame each time it opens.
    private const double OpaqueEnough = 0.997;

    protected override CreateParams CreateParams
    {
        get
        {
            const int CS_DROPSHADOW = 0x00020000;
            var cp = base.CreateParams;
            // Windows 11 draws its own shadow around DWM-rounded windows.
            if (!Native.IsWindows11) cp.ClassStyle |= CS_DROPSHADOW;
            // A true popup window. Without WS_POPUP Windows creates the borderless form
            // as an overlapped window, briefly gives it a caption, and the form ends
            // up a caption's height taller than the size it was given.
            cp.Style |= unchecked((int)0x80000000);
            cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW — keep out of Alt+Tab
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Real rounded corners (anti-aliased, with the system shadow) where DWM offers
        // them; otherwise the window is clipped to a rounded Region in ApplyBounds.
        _dwmRounded = Native.TryRoundCorners(Handle, Theme.StrokeHi);
        _regionSize = Size.Empty;
        ApplyBounds();
    }

    protected override int EffectiveDpi => _monitorDpi > 0 ? _monitorDpi : DeviceDpi;

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        _monitorDpi = e.DeviceDpiNew;
        base.OnDpiChanged(e);
    }

    protected override void OnScaleChanged(float previous) => Relayout(snap: true);

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        _vm.SetPopupVisible(Visible);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (_hidingOnPurpose || !Visible) return;
        _deactivatedAt = Environment.TickCount64;
        _deactivatedCursor = Cursor.Position;
        _deactivatedByPress = Native.IsLeftButtonDown();
        Hide();
    }

    protected override void OnEscape() => HideOnPurpose();

    private void HideOnPurpose()
    {
        _hidingOnPurpose = true;
        try { Hide(); }
        finally { _hidingOnPurpose = false; }
    }

    private void ResolvePlacement()
    {
        Screen screen;
        if (Native.TryGetTaskbar(out var taskbar, out var edge))
        {
            screen = Screen.FromRectangle(taskbar);
        }
        else
        {
            screen = Screen.PrimaryScreen ?? Screen.FromPoint(Cursor.Position);
            taskbar = Rectangle.Empty;
            edge = Native.InferEdge(screen.Bounds, screen.WorkingArea);
        }

        _area = Native.PopupArea(screen.WorkingArea, taskbar, edge);
        _edge = edge;
        _placed = true;
        _monitorDpi = Native.DpiAt(new Point(_area.Left + _area.Width / 2, _area.Top + _area.Height / 2));
        RefreshScale();
    }

    /// Sizes the window to the (possibly mid-animation) height and re-anchors it, so
    /// the corner nearest the tray stays put whenever the height changes.
    private void ApplyBounds()
    {
        var size = new Size(S(PopupWidth), Math.Max(1, (int)MathF.Round(_curH)));

        if (_placed)
        {
            var at = Native.AnchorPopup(_area, _edge, size, S(12));
            int slide = (int)MathF.Round((1f - Theme.EaseOut(_openT)) * S(10));
            switch (_edge)
            {
                case Native.Edge.Top:   at.Y -= slide; break;
                case Native.Edge.Left:  at.X -= slide; break;
                case Native.Edge.Right: at.X += slide; break;
                default:                at.Y += slide; break;
            }
            var bounds = new Rectangle(at, size);
            if (Bounds != bounds) Bounds = bounds;
        }
        else if (ClientSize != size)
        {
            ClientSize = size;
        }

        if (_dwmRounded || !IsHandleCreated || size == _regionSize) return;
        _regionSize = size;
        var old = Region;
        using (var path = Theme.RoundedRect(new RectangleF(0, 0, size.Width, size.Height), S(Theme.RadiusWindow)))
            Region = new Region(path);
        old?.Dispose();
    }

    // ── Reacting to the view-model ────────────────────────────────────────────

    private void OnVmChanged(object? s, PropertyChangedEventArgs e)
    {
        // The level changes ten times a second and never affects layout; the
        // visualiser follows PeakHistory instead.
        if (e.PropertyName == nameof(TrayPopupViewModel.AudioPeak)) return;
        RequestRelayout();
    }

    private void OnDevicesChanged(object? s, NotifyCollectionChangedEventArgs e)
    {
        TrackDevices();
        RequestRelayout();
    }

    /// A device's own state can change without any view-model property changing, so
    /// listen to each listed device.
    private void TrackDevices()
    {
        foreach (var d in _tracked) d.PropertyChanged -= OnDeviceChanged;
        _tracked.Clear();
        for (int i = 0; i < _vm.Devices.Count; i++)
        {
            var d = _vm.Devices[i];
            d.PropertyChanged += OnDeviceChanged;
            _tracked.Add(d);
        }
    }

    private void OnDeviceChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BluetoothDeviceInfo.IsAudioActive)) { SyncActiveChip(); return; }
        RequestRelayout();
    }

    private void OnPeakChanged(object? s, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && _staleSlots > 0) _staleSlots--;
        if (!Visible) return;
        // The meter shifts the history with a Remove then an Add; act on the Add
        // (and on in-place resets) so each tick is handled once.
        if (e.Action == NotifyCollectionChangedAction.Remove) return;
        SyncActiveChip();
        Animate();
    }

    private void SyncActiveChip()
    {
        bool active = _vm.ConnectedDevice?.IsAudioActive == true;
        if (active == _lastActive) return;
        _lastActive = active;
        if (Visible) Invalidate(_rVis);
    }

    /// Coalesces a burst of changes into one layout pass, run after the current
    /// handler returns — the view-model raises OverallState before it has finished
    /// updating the devices, so laying out synchronously would read a half-way state.
    private void RequestRelayout()
    {
        _layoutDirty = true;
        if (!Visible || !IsHandleCreated || _relayoutPosted || IsDisposed) return;
        _relayoutPosted = true;
        BeginInvoke(_relayoutCallback);
    }

    private void RelayoutIfDirty()
    {
        _relayoutPosted = false;
        if (_layoutDirty && Visible && !IsDisposed) Relayout(snap: false);
    }

    // ── Layout ────────────────────────────────────────────────────────────────

    private const int PopupWidth = 348;
    private const int Pad = 16;

    private static Color StateColor(DeviceConnectionState s) => s switch
    {
        DeviceConnectionState.Connected  => Theme.Accent,
        DeviceConnectionState.Connecting => Theme.Warn,
        DeviceConnectionState.Error      => Theme.Error,
        _                                => Theme.TextMuted
    };

    private static float StateWash(DeviceConnectionState s) => s == DeviceConnectionState.Available ? 0.05f : 0.15f;

    private BluetoothDeviceInfo? FirstInState(DeviceConnectionState state)
    {
        for (int i = 0; i < _vm.Devices.Count; i++)
            if (_vm.Devices[i].State == state) return _vm.Devices[i];
        return null;
    }

    private void Relayout(bool snap)
    {
        if (IsDisposed) return;
        _layoutDirty = false;

        int w = S(PopupWidth), pad = S(Pad), inner = w - 2 * pad;
        var state = _vm.OverallState;

        // The hero owns the device the state is about; everything else is listed.
        _heroDevice = state switch
        {
            DeviceConnectionState.Connecting => FirstInState(DeviceConnectionState.Connecting),
            DeviceConnectionState.Connected  => _vm.ConnectedDevice,
            _                                => null
        };
        _rows.Clear();
        _rowIds.Clear();
        _rowButtonW.Clear();
        var buttonFont = F(Theme.Small, Theme.Face.Semibold);
        for (int i = 0; i < _vm.Devices.Count; i++)
        {
            var d = _vm.Devices[i];
            if (ReferenceEquals(d, _heroDevice)) continue;
            _rows.Add(d);
            _rowIds.Add("dev:" + d.Id);
            _rowButtonW.Add(LineWidth(RowAction(d.State), buttonFont) + S(24));
        }

        (_title, _sub, _heroAction) = state switch
        {
            DeviceConnectionState.Connected  => (_heroDevice?.Name ?? "Connected", "Connected · A2DP", "Disconnect"),
            DeviceConnectionState.Connecting => ("Connecting…", _heroDevice?.Name ?? "Reaching your phone…", "Cancel"),
            DeviceConnectionState.Error      => ("Connection failed",
                                                 FirstInState(DeviceConnectionState.Error)?.Name ?? "See the details below", (string?)null),
            _ when _vm.Devices.Count == 0    => ("No devices found", "Pair your phone with this PC to begin", null),
            _                                => ("Not connected", "Choose a device to start listening", null)
        };

        int y = S(14);
        _rHeader = new Rectangle(pad, y, inner, S(20));
        y += S(20) + S(12);

        _rIcon = new Rectangle(pad, y, S(44), S(44));
        _rHeroBtn = Rectangle.Empty;
        int textRight = w - pad;
        if (_heroAction is not null)
        {
            int bw = LineWidth(_heroAction, buttonFont) + S(26), bh = S(30);
            _rHeroBtn = new Rectangle(w - pad - bw, _rIcon.Y + (_rIcon.Height - bh) / 2, bw, bh);
            textRight = _rHeroBtn.Left - S(10);
        }
        int textX = _rIcon.Right + S(12);
        _rTitle = new Rectangle(textX, y - S(1), textRight - textX, S(26));
        _rSub   = new Rectangle(textX, y + S(25), textRight - textX, S(18));
        y += S(44);
        _heroBottom = y + S(16);

        _rVis = _rBars = _rStats = _rError = _rErrorLink = _rEmptyBtn = Rectangle.Empty;
        if (state == DeviceConnectionState.Connected)
        {
            y += S(16);
            _rVis = new Rectangle(pad, y, inner, S(88));
            _rBars = new Rectangle(_rVis.X + S(14), _rVis.Y + S(36), _rVis.Width - S(28), S(40));
            y += _rVis.Height + S(8);
            _rStats = new Rectangle(pad, y, inner, S(58));
            y += _rStats.Height;

            var chipFont = F(Theme.Caption, Theme.Face.Semibold);
            _activeChipW = Widgets.ChipWidth("Active", chipFont, UiScale);
            _silentChipW = Widgets.ChipWidth("Silent", chipFont, UiScale);
        }
        else if (state == DeviceConnectionState.Error)
        {
            y += S(16);
            int msgH = WrappedHeight(ErrorText, F(Theme.Body), inner - S(28));
            _rError = new Rectangle(pad, y, inner, S(12) + msgH + S(8) + S(20) + S(10));
            _rErrorLink = new Rectangle(_rError.X + S(8), _rError.Bottom - S(10) - S(22),
                LineWidth(ErrorLinkText, F(Theme.Small, Theme.Face.Semibold)) + S(12), S(24));
            y += _rError.Height;
        }
        else if (_vm.Devices.Count == 0)
        {
            y += S(16);
            _rEmptyBtn = new Rectangle(pad, y, inner, S(34));
            y += _rEmptyBtn.Height;
        }

        _rowH = S(48);
        _rListLabel = _rList = Rectangle.Empty;
        _footerH = S(44);
        if (_rows.Count > 0)
        {
            y += S(18);
            _rListLabel = new Rectangle(pad, y, inner, S(14));
            y += S(14) + S(6);

            // Cap the list at five and a half rows — the half row hints that it
            // scrolls — and never let the popup outgrow the screen.
            int content = _rows.Count * _rowH;
            int view = Math.Min(content, _rowH * 11 / 2);
            if (_placed)
            {
                int room = _area.Height - 2 * S(12) - y - S(10) - _footerH;
                view = Math.Min(view, Math.Max(_rowH * 2, room));
            }
            _rList = new Rectangle(0, y, w, view);
            _scroll.SetExtent(content, view);
            y += view;
        }
        else
        {
            _scroll.SetExtent(0, 0);
        }

        y += S(10);
        _targetH = y + _footerH;

        // Footer (positions are relative to the final height).
        var linkFont = F(Theme.Small);
        int fy = _targetH - _footerH + S(1) + (_footerH - S(1) - S(26)) / 2;
        _rSettings = new Rectangle(pad - S(8), fy, LineWidth("Settings", linkFont) + S(16), S(26));
        _rDiagnostics = new Rectangle(_rSettings.Right + S(2), fy, LineWidth("Diagnostics", linkFont) + S(16), S(26));
        _footerRight = string.IsNullOrWhiteSpace(_footerHint)
            ? AppInfo.VersionLabel
            : $"{_footerHint}  ·  v{AppInfo.Version}";

        // State cross-fade and animated height.
        bool animate = !snap && Visible && MotionEnabled;
        if (state != _shownState)
        {
            _fromColor = _heroColor;
            _fromWash = _wash;
            _shownState = state;
            _stateT = animate ? 0f : 1f;
        }
        if (!animate)
        {
            _curH = _targetH;
            _hT = 1f;
            _stateT = 1f;
        }
        else if (Math.Abs(_hFromTarget - _targetH) > 0.5f)
        {
            _hFrom = _curH;
            _hT = 0f;
        }
        _hFromTarget = _targetH;
        UpdateStateColors();

        BuildHots();
        ApplyBounds();
        Invalidate();
        RefreshHover();
        if (Visible) Animate();
    }

    private float _hFromTarget;

    private string ErrorText => string.IsNullOrWhiteSpace(_vm.ErrorMessage) ? "Connection failed" : _vm.ErrorMessage!;
    private const string ErrorLinkText = "Open diagnostics";

    private static string RowAction(DeviceConnectionState s) => s switch
    {
        DeviceConnectionState.Connected  => "Disconnect",
        DeviceConnectionState.Connecting => "Cancel",
        DeviceConnectionState.Error      => "Retry",
        _                                => "Connect"
    };

    private Rectangle RowRect(int index) =>
        new(S(8), _rList.Y + index * _rowH - _scroll.Offset + S(2), S(PopupWidth) - S(16), _rowH - S(4));

    private Rectangle RowButtonRect(int index)
    {
        var row = RowRect(index);
        int bw = _rowButtonW[index], bh = S(28);
        return new Rectangle(S(PopupWidth) - S(Pad) - bw, row.Y + (row.Height - bh) / 2, bw, bh);
    }

    /// Whole-row click targets for the actions that are safe to hit by accident
    /// (Connect, Retry); Disconnect and Cancel need the button itself.
    private static bool RowIsTarget(DeviceConnectionState s) =>
        s is DeviceConnectionState.Available or DeviceConnectionState.Error;

    private void BuildHots()
    {
        ClearHots();

        if (_heroAction is not null)
        {
            bool connected = _vm.OverallState == DeviceConnectionState.Connected;
            AddHot("hero", _rHeroBtn,
                connected ? () => _vm.DisconnectCommand.Execute(null) : () => _vm.CancelCommand.Execute(null),
                arrow: true);
        }
        if (!_rEmptyBtn.IsEmpty) AddHot("bluetooth", _rEmptyBtn, OpenBluetoothSettings, arrow: true);
        if (!_rErrorLink.IsEmpty) AddHot("error-diagnostics", _rErrorLink, () => _vm.OpenDiagnosticsCommand.Execute(null));

        for (int i = 0; i < _rows.Count; i++)
        {
            var d = _rows[i];
            var bounds = Rectangle.Intersect(RowIsTarget(d.State) ? RowRect(i) : RowButtonRect(i), _rList);
            if (bounds.Width <= 0 || bounds.Height <= 0) bounds = Rectangle.Empty;   // scrolled out: keyboard only
            Action click = d.State switch
            {
                DeviceConnectionState.Connected  => () => _vm.DisconnectCommand.Execute(null),
                DeviceConnectionState.Connecting => () => _vm.CancelCommand.Execute(null),
                _                                => () => _vm.ConnectCommand.Execute(d)
            };
            AddHot(_rowIds[i], bounds, click, arrow: true);
        }

        AddHot("settings", _rSettings, () => _vm.OpenSettingsCommand.Execute(null));
        AddHot("diagnostics", _rDiagnostics, () => _vm.OpenDiagnosticsCommand.Execute(null));
    }

    protected override void InvalidateHot(string? id)
    {
        if (id is not null && id.StartsWith("dev:", StringComparison.Ordinal)) Invalidate(_rList);
        else if (id is "settings" or "diagnostics") Invalidate(FooterRect);
        else base.InvalidateHot(id);
    }

    protected override void OnFocusMoved(string id)
    {
        int index = _rowIds.IndexOf(id);
        if (index < 0) return;
        if (_scroll.Reveal(index * _rowH, (index + 1) * _rowH)) OnScrolled();
    }

    protected override void OnHotActivated(string id)
    {
        // Row ids carry the device id, which contains the phone's Bluetooth address.
        int row = _rowIds.IndexOf(id);
        string what = row >= 0 && row < _rows.Count ? $"device row '{_rows[row].Name}'" : $"'{id}'";
        _diag.Info($"Popup: activated {what}", tags: ["UI"]);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_scroll.Needed && _scroll.ScrollBy(-e.Delta * _rowH / 120)) OnScrolled();
    }

    private void OnScrolled()
    {
        BuildHots();
        Invalidate(_rList);
        RefreshHover();
    }

    private void OpenBluetoothSettings()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { _diag.Error("Could not open Bluetooth settings", ex.Message, "UI"); }
    }

    // ── Animation ─────────────────────────────────────────────────────────────

    private Rectangle HeroBand => new(0, 0, ClientSize.Width, _heroBottom);
    private Rectangle FooterRect => new(0, ClientSize.Height - _footerH, ClientSize.Width, _footerH);

    private void UpdateStateColors()
    {
        float t = Theme.EaseOut(_stateT);
        _heroColor = Theme.Mix(_fromColor, StateColor(_shownState), t);
        _wash = _fromWash + (StateWash(_shownState) - _fromWash) * t;
    }

    protected override bool OnFrame(float dt)
    {
        bool more = false, moved = false;

        // "Connected for 12m" moves on by itself; frames arrive with every meter
        // tick while connected, so no timer is needed to keep it current.
        if (_summaryCache is not null && _rVis.Width > 0
            && Environment.TickCount64 - _summaryReadAt >= 15_000)
        {
            string before = _summaryCache;
            _summaryCache = null;
            if (SummaryLabel() != before)
                Invalidate(new Rectangle(_rVis.X, _rVis.Y, _rVis.Width, _rBars.Y - _rVis.Y));
        }

        // Fade + slide in.
        if (_openT < 1f)
        {
            _openT = Math.Min(1f, _openT + dt / OpenSeconds);
            Opacity = Math.Min(OpaqueEnough, Theme.EaseOut(_openT));
            moved = true;
            more |= _openT < 1f;
        }

        // Eased height change, anchored to the tray corner by ApplyBounds.
        if (_hT < 1f)
        {
            _hT = Math.Min(1f, _hT + dt / ResizeSeconds);
            _curH = _hFrom + (_targetH - _hFrom) * Theme.EaseOut(_hT);
            if (_hT >= 1f) _curH = _targetH;
            moved = true;
            more |= _hT < 1f;
        }
        if (moved) ApplyBounds();

        // Hero colour cross-fade between states.
        if (_stateT < 1f)
        {
            _stateT = Math.Min(1f, _stateT + dt / StateSeconds);
            UpdateStateColors();
            Invalidate(HeroBand);
            more |= _stateT < 1f;
        }

        // Connecting: sweep the ring and pulse the status dot.
        bool rowConnecting = false;
        for (int i = 0; i < _rows.Count; i++)
            if (_rows[i].State == DeviceConnectionState.Connecting) { rowConnecting = true; break; }
        if ((_shownState == DeviceConnectionState.Connecting || rowConnecting) && MotionEnabled && dt < SnapDelta)
        {
            _spin = (_spin + SpinDegPerSec * dt) % 360f;
            _pulse += dt;
            if (_shownState == DeviceConnectionState.Connecting) Invalidate(HeroBand);
            if (rowConnecting) Invalidate(_rList);
            more = true;
        }

        // Level bars: chase the newest history, fast up and slow down.
        if (_shownState == DeviceConnectionState.Connected)
        {
            var history = _vm.PeakHistory;
            int n = Math.Min(Slots, history.Count);
            bool changed = false;
            for (int i = 0; i < n; i++)
            {
                float target = i < _staleSlots ? 0f : Math.Clamp((float)history[i], 0f, 1f);
                float cur = _levels[i];
                float diff = target - cur;
                if (Math.Abs(diff) < 0.002f)
                {
                    if (cur != target) { _levels[i] = target; changed = true; }
                    continue;
                }
                _levels[i] = Theme.Approach(cur, target, dt, diff > 0 ? AttackTau : DecayTau);
                changed = true;
                more = true;
            }

            float ringTarget = n > 0 ? _levels[n - 1] : 0f;
            if (Math.Abs(ringTarget - _ring) > 0.004f)
            {
                _ring = Theme.Approach(_ring, ringTarget, dt, ringTarget > _ring ? 0.05f : 0.35f);
                // Painted on its own: left pending, it would merge with the bars into
                // one update rectangle spanning everything between the two.
                Invalidate(Rectangle.Inflate(_rIcon, S(9), S(9)));
                if (dt < SnapDelta) Update();
                more = true;
            }
            if (changed) Invalidate(_rBars);
        }

        return more && MotionEnabled;
    }

    internal override void SnapForRender()
    {
        Relayout(snap: true);
        _staleSlots = 0;
        _lastActive = _vm.ConnectedDevice?.IsAudioActive == true;
        OnFrame(SnapDelta);
    }

    // ── Paint ─────────────────────────────────────────────────────────────────

    protected override void Render(Graphics g, Rectangle clip)
    {
        int w = ClientSize.Width, h = ClientSize.Height;
        g.FillRectangle(Theme.Fill(Theme.PopupBg), clip);

        if (clip.Top < _heroBottom) DrawWash(g, w);
        if (clip.IntersectsWith(HeroBand)) { DrawHeader(g); DrawHero(g); }

        if (!_rVis.IsEmpty && clip.IntersectsWith(_rVis))
        {
            // A level frame invalidates just the bars: repaint those and nothing else.
            if (_rBars.Contains(clip)) { g.FillRectangle(Theme.Fill(Theme.Surface), clip); DrawBars(g, _lastActive); }
            else DrawVisualiser(g);
        }
        if (!_rStats.IsEmpty && clip.IntersectsWith(_rStats)) DrawStats(g);
        if (!_rError.IsEmpty && clip.IntersectsWith(_rError)) DrawError(g);
        if (!_rEmptyBtn.IsEmpty && clip.IntersectsWith(_rEmptyBtn))
            Widgets.Button(g, _rEmptyBtn, "Open Bluetooth settings", F(Theme.Small, Theme.Face.Semibold),
                ButtonKind.Secondary, StateOf("bluetooth"), Theme.PopupBg, UiScale);

        if (!_rList.IsEmpty && clip.Bottom > _rListLabel.Top && clip.Top < _rList.Bottom) DrawList(g, clip);

        // The footer is pinned to the bottom edge and painted last, so while the
        // height animates it simply covers whatever content has not been revealed yet.
        if (clip.IntersectsWith(FooterRect)) DrawFooter(g, w, h);

        if (!_dwmRounded)
            Theme.StrokeRounded(g, new RectangleF(0, 0, w, h), S(Theme.RadiusWindow), Theme.StrokeHi, Math.Max(1f, S(1)));
    }

    /// Soft tint behind the hero in the state's colour, fading out downwards.
    private void DrawWash(Graphics g, int w)
    {
        if (_wash <= 0.001f || _heroBottom <= 0) return;
        var top = Color.FromArgb((int)(_wash * 255), _heroColor);
        var key = (top.ToArgb(), w, _heroBottom);
        if (_washBrush is null || key != _washKey)
        {
            _washBrush?.Dispose();
            _washBrush = new LinearGradientBrush(new Rectangle(0, 0, w, _heroBottom), top, Color.FromArgb(0, _heroColor),
                LinearGradientMode.Vertical) { WrapMode = WrapMode.TileFlipXY };
            _washKey = key;
        }
        g.FillRectangle(_washBrush, 0, 0, w, _heroBottom);
    }

    private void DrawHeader(Graphics g)
    {
        int d = S(8);
        var color = _heroColor;
        if (_shownState == DeviceConnectionState.Connecting && MotionEnabled)
            color = Theme.Mix(Theme.PopupBg, color, 0.45f + 0.55f * (0.5f + 0.5f * MathF.Sin(_pulse * 5.2f)));
        g.FillEllipse(Theme.Fill(color), _rHeader.X, _rHeader.Y + (_rHeader.Height - d) / 2f, d, d);
        DrawLine(g, "BlueAmp", F(Theme.Small, Theme.Face.Semibold),
            new Rectangle(_rHeader.X + S(16), _rHeader.Y, _rHeader.Width - S(16), _rHeader.Height), Theme.TextSecondary);
    }

    private void DrawHero(Graphics g)
    {
        var state = _shownState;
        float fade = 0.35f + 0.65f * Theme.EaseOut(_stateT);

        // Halo that breathes with the audio level while connected.
        if (state == DeviceConnectionState.Connected && _ring > 0.004f)
        {
            float grow = S(2) + MathF.Pow(_ring, 0.6f) * S(6);
            g.FillEllipse(Theme.Fill(Color.FromArgb((int)(28 + 50 * _ring), _heroColor)),
                _rIcon.X - grow, _rIcon.Y - grow, _rIcon.Width + 2 * grow, _rIcon.Height + 2 * grow);
        }

        g.FillEllipse(Theme.Fill(Theme.Tint(Theme.PopupBg, _heroColor, state == DeviceConnectionState.Available ? 0.14f : 0.22f)),
            _rIcon);

        if (state == DeviceConnectionState.Connecting)
        {
            var ring = RectangleF.Inflate(_rIcon, -S(1), -S(1));
            float t = Math.Max(2f, 2f * UiScale);
            g.DrawEllipse(Theme.Line(Theme.Tint(Theme.PopupBg, _heroColor, 0.30f), t), ring);
            g.DrawArc(Theme.Line(_heroColor, t, round: true), ring, MotionEnabled ? _spin - 90f : -90f, 96f);
        }

        var glyph = new RectangleF(_rIcon.X + (_rIcon.Width - S(24)) / 2f, _rIcon.Y + (_rIcon.Height - S(24)) / 2f, S(24), S(24));
        if (state == DeviceConnectionState.Error) DrawAlertGlyph(g, glyph, _heroColor);
        else DrawPhoneGlyph(g, glyph, state == DeviceConnectionState.Available ? Theme.TextSecondary : _heroColor);

        DrawLine(g, _title, F(Theme.Hero, Theme.Face.Display), _rTitle, Theme.Mix(Theme.PopupBg, Theme.TextPrimary, fade));
        var subColor = state == DeviceConnectionState.Connected ? Theme.Accent : Theme.TextSecondary;
        DrawLine(g, _sub, F(Theme.Small), _rSub, Theme.Mix(Theme.PopupBg, subColor, fade));

        if (_heroAction is not null)
            Widgets.Button(g, _rHeroBtn, _heroAction, F(Theme.Small, Theme.Face.Semibold), ButtonKind.Secondary,
                StateOf("hero"), Theme.PopupBg, UiScale);
    }

    private void DrawVisualiser(Graphics g)
    {
        Theme.FillRounded(g, _rVis, S(Theme.RadiusCard), Theme.Surface);
        Theme.StrokeRounded(g, _rVis, S(Theme.RadiusCard), Theme.Stroke, Math.Max(1f, S(1)));

        bool active = _lastActive;
        var chipFont = F(Theme.Caption, Theme.Face.Semibold);
        int chipW = active ? _activeChipW : _silentChipW, chipH = S(20);
        int chipX = _rVis.Right - S(12) - chipW, chipY = _rVis.Y + S(9);
        Widgets.Chip(g, chipX, chipY, chipH, active ? "Active" : "Silent", chipFont,
            active ? Theme.Accent : Theme.TextMuted,
            active ? Theme.Tint(Theme.Surface, Theme.Accent, 0.18f) : Theme.Surface3, UiScale);

        // The session summary takes the label's place when the app supplies one.
        string label = SummaryLabel();
        DrawLine(g, label, F(Theme.Small), new Rectangle(_rVis.X + S(14), chipY, chipX - S(10) - _rVis.X - S(14), chipH), Theme.TextMuted);

        DrawBars(g, active);
    }

    /// Mirrored level bars: the newest sample sits in the centre and history ripples
    /// outwards on both sides, each bar growing up and down from the midline. One
    /// gradient pen draws them all; a wider translucent pen underneath is the glow.
    private void DrawBars(Graphics g, bool active)
    {
        var r = _rBars;
        if (r.Width <= 0) return;
        float pitch = r.Width / (float)Bars;
        float barW = MathF.Max(2f, MathF.Round(pitch * 0.56f));
        EnsureBarPens(r, barW);

        float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
        float maxHalf = r.Height / 2f, dot = barW / 2f;

        // Pass 1 — glow, only under bars that are actually moving.
        for (int k = -(Slots - 1); k < Slots; k++)
        {
            float half = BarHalf(k, maxHalf);
            if (half <= dot + 1f) continue;
            float x = cx + k * pitch;
            g.DrawLine(_glowPen!, x, cy - half + dot, x, cy + half - dot);
        }

        // Pass 2 — the bars. At rest each one is a dot: grey when the stream is
        // silent, accent when audio is flowing but this slot happened to be quiet.
        for (int k = -(Slots - 1); k < Slots; k++)
        {
            float half = BarHalf(k, maxHalf);
            float x = cx + k * pitch;
            if (half <= dot + 0.5f)
            {
                Brush b = active ? _barBrush! : Theme.Fill(Theme.TextFaint);
                g.FillEllipse(b, x - dot, cy - dot, barW, barW);
            }
            else
            {
                g.DrawLine(_barPen!, x, cy - half + dot, x, cy + half - dot);
            }
        }
    }

    private float BarHalf(int k, float maxHalf)
    {
        int age = Math.Abs(k);                                   // 0 = newest
        float level = _levels[Slots - 1 - age];
        float taper = 1f - 0.5f * MathF.Pow(age / (float)(Slots - 1), 1.4f);
        return MathF.Pow(level, 0.65f) * taper * maxHalf;        // lift quiet passages
    }

    private void EnsureBarPens(Rectangle r, float barW)
    {
        if (_barPen is not null && r == _barKey) return;
        DisposeBarPens();
        _barKey = r;
        _barBrush = new LinearGradientBrush(new RectangleF(r.X - 1, r.Y, r.Width + 2, r.Height), Theme.Accent, Theme.Accent, 0f)
        {
            InterpolationColors = new ColorBlend
            {
                Colors = [Color.FromArgb(120, Theme.Accent), Theme.Accent, Theme.AccentLight, Theme.Accent, Color.FromArgb(120, Theme.Accent)],
                Positions = [0f, 0.28f, 0.5f, 0.72f, 1f]
            }
        };
        _barPen = new Pen(_barBrush, barW) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        _glowPen = new Pen(Color.FromArgb(34, Theme.Accent), barW + 4f * UiScale) { StartCap = LineCap.Round, EndCap = LineCap.Round };
    }

    private void DisposeBarPens()
    {
        _barPen?.Dispose();
        _glowPen?.Dispose();
        _barBrush?.Dispose();
        _barPen = _glowPen = null;
        _barBrush = null;
    }

    /// One strip, three cells: the value leads, its label sits quietly underneath.
    private void DrawStats(Graphics g)
    {
        Theme.FillRounded(g, _rStats, S(Theme.RadiusCard), Theme.Surface);
        Theme.StrokeRounded(g, _rStats, S(Theme.RadiusCard), Theme.Stroke, Math.Max(1f, S(1)));

        int cell = _rStats.Width / 3;
        DrawStat(g, new Rectangle(_rStats.X, _rStats.Y, cell, _rStats.Height), _vm.SampleRateText, "Sample rate");
        DrawStat(g, new Rectangle(_rStats.X + cell, _rStats.Y, cell, _rStats.Height), _vm.BitDepthText, "Bit depth");
        DrawStat(g, new Rectangle(_rStats.X + 2 * cell, _rStats.Y, _rStats.Width - 2 * cell, _rStats.Height), _vm.ChannelsText, "Channels");

        int line = Math.Max(1, S(1));
        g.FillRectangle(Theme.Fill(Theme.Stroke), _rStats.X + cell, _rStats.Y + S(14), line, _rStats.Height - S(28));
        g.FillRectangle(Theme.Fill(Theme.Stroke), _rStats.X + 2 * cell, _rStats.Y + S(14), line, _rStats.Height - S(28));
    }

    private void DrawStat(Graphics g, Rectangle r, string value, string label)
    {
        bool known = value != "—";
        DrawLine(g, value, F(15f, Theme.Face.Semibold), new Rectangle(r.X + S(4), r.Y + S(10), r.Width - S(8), S(22)),
            known ? Theme.TextPrimary : Theme.TextMuted, TextFormatFlags.HorizontalCenter);
        DrawLine(g, label, F(Theme.Caption), new Rectangle(r.X + S(4), r.Y + S(33), r.Width - S(8), S(15)),
            Theme.TextMuted, TextFormatFlags.HorizontalCenter);
    }

    private void DrawError(Graphics g)
    {
        Theme.FillRounded(g, _rError, S(Theme.RadiusCard), Theme.Tint(Theme.PopupBg, Theme.Error, 0.10f));
        Theme.StrokeRounded(g, _rError, S(Theme.RadiusCard), Theme.Tint(Theme.PopupBg, Theme.Error, 0.32f), Math.Max(1f, S(1)));
        DrawWrapped(g, ErrorText, F(Theme.Body),
            new Rectangle(_rError.X + S(14), _rError.Y + S(12), _rError.Width - S(28), _rErrorLink.Top - S(4) - _rError.Y - S(12)),
            Theme.ErrorText);
        Widgets.Button(g, _rErrorLink, ErrorLinkText, F(Theme.Small, Theme.Face.Semibold), ButtonKind.Danger,
            StateOf("error-diagnostics"), Theme.Tint(Theme.PopupBg, Theme.Error, 0.10f), UiScale);
    }

    private void DrawList(Graphics g, Rectangle clip)
    {
        DrawLine(g, _heroDevice is null ? "DEVICES" : "OTHER DEVICES", F(Theme.Caption, Theme.Face.Semibold), _rListLabel, Theme.TextMuted);

        g.SetClip(_rList, CombineMode.Intersect);
        int pad = S(Pad);
        var nameFont = F(Theme.Title);
        var subFont = F(Theme.Small);
        var buttonFont = F(Theme.Small, Theme.Face.Semibold);

        for (int i = 0; i < _rows.Count; i++)
        {
            var row = RowRect(i);
            if (row.Bottom <= _rList.Top || row.Top >= _rList.Bottom) continue;

            var d = _rows[i];
            var st = StateOf(_rowIds[i]);
            bool target = RowIsTarget(d.State);
            bool hot = (st & (Ix.Hover | Ix.Pressed)) != 0;
            bool focused = (st & Ix.Focused) != 0;

            if (target && hot)
                Theme.FillRounded(g, row, S(Theme.RadiusCard), (st & Ix.Pressed) != 0 ? Theme.Surface2 : Theme.Surface);
            var backdrop = target && hot ? ((st & Ix.Pressed) != 0 ? Theme.Surface2 : Theme.Surface) : Theme.PopupBg;

            var (status, statusColor, glyphColor) = d.State switch
            {
                DeviceConnectionState.Connecting => ("Connecting…", Theme.Warn, Theme.Warn),
                DeviceConnectionState.Connected  => ("Connected", Theme.Accent, Theme.Accent),
                DeviceConnectionState.Error      => ("Couldn't connect", Theme.ErrorText, Theme.Error),
                _                                => ("Available", Theme.TextMuted, hot || focused ? Theme.TextSecondary : Theme.TextMuted)
            };

            DrawPhoneGlyph(g, new RectangleF(pad, row.Y + (row.Height - S(20)) / 2f, S(20), S(20)), glyphColor);

            var button = RowButtonRect(i);
            int textX = pad + S(32);
            int textW = button.Left - S(10) - textX;
            if (d.State == DeviceConnectionState.Connecting)
            {
                var spin = new RectangleF(button.Left - S(26), row.Y + (row.Height - S(14)) / 2f, S(14), S(14));
                g.DrawArc(Theme.Line(Theme.Warn, Math.Max(1.6f, 1.8f * UiScale), round: true), spin, MotionEnabled ? _spin : 0f, 270f);
                textW -= S(26);
            }

            DrawLine(g, d.Name, nameFont, new Rectangle(textX, row.Y + S(5), textW, S(19)), Theme.TextPrimary);
            DrawLine(g, status, subFont, new Rectangle(textX, row.Y + S(24), textW, S(16)), statusColor);

            // Secondary devices stay quiet: Connect is neutral until the row is pointed
            // at or focused, and only then takes the accent.
            var kind = d.State switch
            {
                DeviceConnectionState.Available => hot || focused ? ButtonKind.Primary : ButtonKind.Secondary,
                DeviceConnectionState.Error     => ButtonKind.Danger,
                _                               => ButtonKind.Secondary
            };
            // The row is the focus target, so the ring goes round the row, not the button.
            var buttonState = target ? st & Ix.Pressed : st & ~Ix.Focused;
            Widgets.Button(g, button, RowAction(d.State), buttonFont, kind, buttonState, backdrop, UiScale);
            if (focused) Widgets.FocusRing(g, Rectangle.Inflate(row, -S(2), 0), S(Theme.RadiusCard), UiScale);
        }

        if (_scroll.Needed)
        {
            var track = new Rectangle(_rList.Right - S(6), _rList.Y + S(3), S(3), _rList.Height - S(6));
            Widgets.Scrollbar(g, _scroll.Thumb(track, S(24)), active: false);
        }
        g.SetClip(clip);
    }

    private void DrawFooter(Graphics g, int w, int h)
    {
        int top = h - _footerH, pad = S(Pad);
        g.FillRectangle(Theme.Fill(Theme.PopupBg), 0, top, w, _footerH);
        g.FillRectangle(Theme.Fill(Theme.Stroke), pad, top, w - 2 * pad, Math.Max(1, S(1)));

        // Hotspots were laid out for the final height; follow the animated bottom edge.
        int dy = h - _targetH;
        var settings = _rSettings; settings.Y += dy;
        var diagnostics = _rDiagnostics; diagnostics.Y += dy;
        var linkFont = F(Theme.Small);
        Widgets.Button(g, settings, "Settings", linkFont, ButtonKind.Ghost, StateOf("settings"), Theme.PopupBg, UiScale);
        Widgets.Button(g, diagnostics, "Diagnostics", linkFont, ButtonKind.Ghost, StateOf("diagnostics"), Theme.PopupBg, UiScale);

        // Version (and build time, or the shortcut hint) so it's clear which build runs.
        int rx = diagnostics.Right + S(10);
        DrawLine(g, _footerRight, F(Theme.Caption), new Rectangle(rx, settings.Y, w - pad - rx, settings.Height),
            Theme.TextMuted, TextFormatFlags.Right);
    }

    /// Phone outline with a home bar, on a 24×24 grid. (Deliberately not the
    /// Bluetooth logo, which is a trademark reserved for certified products.)
    private static void DrawPhoneGlyph(Graphics g, RectangleF box, Color color)
    {
        float s = box.Width / 24f;
        float pw = MathF.Max(1.4f, 1.7f * s);
        var body = new RectangleF(box.X + 7.5f * s, box.Y + 2.5f * s, 9 * s, 19 * s);
        Theme.StrokeRounded(g, RectangleF.Inflate(body, pw / 2f, pw / 2f), 2.6f * s + pw / 2f, color, pw);
        g.DrawLine(Theme.Line(color, pw, round: true), box.X + 10.6f * s, box.Y + 18f * s, box.X + 13.4f * s, box.Y + 18f * s);
    }

    private static void DrawAlertGlyph(Graphics g, RectangleF box, Color color)
    {
        float s = box.Width / 24f, cx = box.X + box.Width / 2f;
        g.DrawLine(Theme.Line(color, 2.4f * s, round: true), cx, box.Y + 6f * s, cx, box.Y + 13.5f * s);
        float d = 2.8f * s;
        g.FillEllipse(Theme.Fill(color), cx - d / 2f, box.Y + 17f * s - d / 2f, d, d);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _vm.PropertyChanged -= OnVmChanged;
            _vm.Devices.CollectionChanged -= OnDevicesChanged;
            _vm.PeakHistory.CollectionChanged -= OnPeakChanged;
            foreach (var d in _tracked) d.PropertyChanged -= OnDeviceChanged;
            _tracked.Clear();
            DisposeBarPens();
            _washBrush?.Dispose();
            Region?.Dispose();
        }
        base.Dispose(disposing);
    }
}
