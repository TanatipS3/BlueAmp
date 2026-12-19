using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BlueAmp.Views;

/// Base for BlueAmp's hand-drawn windows. The whole client area is one GDI+ surface
/// with no child controls; this class supplies what child controls would otherwise
/// give for free:
///
///  • scale    — design pixels (96 DPI) map to device pixels through S(); fonts are
///               sized through F() with the same factor, and both follow DPI changes;
///  • hotspots — clickable rectangles with hover, pressed and keyboard-focus state;
///  • motion   — one ~60 fps timer that runs only while OnFrame() asks for another
///               frame and only while the window is visible, with a real time delta.
internal abstract class CanvasForm : Form
{
    protected sealed class Hot
    {
        public required string Id;
        public required Rectangle Bounds;
        public required Action Click;
        public bool Focusable = true;
        public bool Arrow;          // part of the Up/Down group
        public bool HandCursor = true;
    }

    private readonly List<Hot> _hots = new();
    private string? _hoverId, _pressedId, _focusId;
    private bool _focusVisible;

    private readonly System.Windows.Forms.Timer _frameTimer;
    private readonly Stopwatch _clock = new();
    private float? _scaleOverride;

    protected CanvasForm()
    {
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        KeyPreview = true;

        _frameTimer = new System.Windows.Forms.Timer { Interval = 15 };
        _frameTimer.Tick += OnFrameTick;
        UiScale = DeviceDpi / 96f;
    }

    // ── Scale ─────────────────────────────────────────────────────────────────

    /// Device pixels per design pixel (1.0 at 100% display scaling).
    protected float UiScale { get; private set; } = 1f;

    /// Forces a scale factor regardless of the monitor. For the render harness, which
    /// draws every window at 100/150/200% on whatever display the tests run on.
    internal float? ScaleOverride
    {
        get => _scaleOverride;
        set { _scaleOverride = value; RefreshScale(); }
    }

    /// DPI the window should lay itself out for. The popup overrides this because it
    /// is positioned on the tray's monitor before it is shown.
    protected virtual int EffectiveDpi => DeviceDpi;

    protected void RefreshScale()
    {
        float s = _scaleOverride ?? EffectiveDpi / 96f;
        if (Math.Abs(s - UiScale) < 0.001f) return;
        float previous = UiScale;
        UiScale = s;
        OnScaleChanged(previous);
    }

    /// Scale changed: re-measure everything. `previous` is the old factor, for
    /// windows whose size is the user's rather than derived from their content.
    protected abstract void OnScaleChanged(float previous);

    /// True while Windows is moving the window to a monitor with a different DPI
    /// (it then also supplies the new window size).
    protected bool InDpiChange { get; private set; }

    protected int S(float designPx) => (int)MathF.Round(designPx * UiScale);
    protected Font F(float designPx, Theme.Face face = Theme.Face.Text) => Theme.F(designPx, face, UiScale);

    /// Whether WinForms should apply the size Windows suggests after a DPI change.
    /// Content-sized windows say no and size themselves from their own layout.
    protected virtual bool AcceptSuggestedDpiBounds => false;

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        // Before base: that is where WinForms reads Cancel and applies the bounds.
        if (!AcceptSuggestedDpiBounds) e.Cancel = true;
        base.OnDpiChanged(e);
        InDpiChange = true;
        try { RefreshScale(); }
        finally { InDpiChange = false; }
    }

    // ── Text helpers ──────────────────────────────────────────────────────────

    protected static void DrawLine(Graphics g, string text, Font font, Rectangle r, Color color,
                                   TextFormatFlags extra = TextFormatFlags.Left) =>
        TextRenderer.DrawText(g, text, font, r, color, Widgets.OneLine | extra);

    protected static void DrawWrapped(Graphics g, string text, Font font, Rectangle r, Color color) =>
        TextRenderer.DrawText(g, text, font, r, color, Widgets.Wrapped);

    protected static int LineWidth(string text, Font font) =>
        TextRenderer.MeasureText(text, font, Size.Empty, Widgets.TextBase | TextFormatFlags.SingleLine).Width;

    protected static int WrappedHeight(string text, Font font, int width) =>
        TextRenderer.MeasureText(text, font, new Size(Math.Max(1, width), 0), Widgets.Wrapped).Height;

    // ── Hotspots ──────────────────────────────────────────────────────────────

    protected void ClearHots() => _hots.Clear();

    protected void AddHot(string id, Rectangle bounds, Action click, bool focusable = true, bool arrow = false, bool hand = true) =>
        _hots.Add(new Hot { Id = id, Bounds = bounds, Click = click, Focusable = focusable, Arrow = arrow, HandCursor = hand });

    protected Ix StateOf(string id)
    {
        var s = Ix.None;
        if (_hoverId == id && (_pressedId is null || _pressedId == id)) s |= Ix.Hover;
        if (_pressedId == id && _hoverId == id) s |= Ix.Pressed;
        if (_focusVisible && _focusId == id) s |= Ix.Focused;
        return s;
    }

    protected string? FocusId => _focusVisible ? _focusId : null;

    protected void SetFocus(string? id, bool visible)
    {
        if (_focusId == id && _focusVisible == visible) return;
        InvalidateHot(_focusId);
        _focusId = id;
        _focusVisible = visible && id is not null;
        InvalidateHot(_focusId);
        if (_focusVisible && id is not null) OnFocusMoved(id);
    }

    /// Keyboard focus landed on a hotspot — a list scrolls it into view here.
    protected virtual void OnFocusMoved(string id) { }

    /// How far outside a hotspot its hover/focus visuals may draw, in device pixels.
    protected virtual int HotBleed => S(5);

    /// Repaints the area a hotspot's state affects. Lists override this to repaint a
    /// whole row when only part of it is the click target.
    protected virtual void InvalidateHot(string? id)
    {
        if (id is null) return;
        foreach (var h in _hots)
            if (h.Id == id) Invalidate(Rectangle.Inflate(h.Bounds, HotBleed, HotBleed));
    }

    private Hot? Find(string? id)
    {
        if (id is null) return null;
        foreach (var h in _hots) if (h.Id == id) return h;
        return null;
    }

    private Hot? HitTest(Point p)
    {
        for (int i = _hots.Count - 1; i >= 0; i--)      // later hotspots sit on top
            if (_hots[i].Bounds.Contains(p)) return _hots[i];
        return null;
    }

    /// Re-evaluates hover after the layout moved under a stationary mouse.
    protected void RefreshHover()
    {
        if (!IsHandleCreated || !Visible) return;
        UpdateHover(PointToClient(Cursor.Position));
    }

    private void UpdateHover(Point p)
    {
        var hit = ClientRectangle.Contains(p) ? HitTest(p) : null;
        Cursor = hit is { HandCursor: true } ? Cursors.Hand : Cursors.Default;
        if (hit?.Id == _hoverId) return;
        InvalidateHot(_hoverId);
        _hoverId = hit?.Id;
        InvalidateHot(_hoverId);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        UpdateHover(e.Location);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverId is null) return;
        InvalidateHot(_hoverId);
        _hoverId = null;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        UpdateHover(e.Location);
        if (_focusVisible) SetFocus(_focusId, visible: false);   // the mouse takes over
        _pressedId = _hoverId;
        InvalidateHot(_pressedId);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        var pressed = _pressedId;
        _pressedId = null;
        InvalidateHot(pressed);
        UpdateHover(e.Location);
        if (pressed is not null && pressed == _hoverId)
            Fire(Find(pressed));
        else if (pressed is null)
            OnBackgroundClick(e.Location);
    }

    /// A click that landed on no hotspot.
    protected virtual void OnBackgroundClick(Point p) { }

    private void Fire(Hot? hot)
    {
        if (hot is null) return;
        OnHotActivated(hot.Id);
        hot.Click();
    }

    /// Called just before a hotspot's action runs (mouse or keyboard).
    protected virtual void OnHotActivated(string id) { }

    // ── Keyboard ──────────────────────────────────────────────────────────────

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (HandleKey(keyData)) return true;
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// Default keys: Tab / Shift+Tab walk every focusable hotspot, Up / Down walk the
    /// arrow group, Enter / Space activate, Esc closes. Override to add more.
    protected virtual bool HandleKey(Keys key)
    {
        switch (key)
        {
            case Keys.Escape:
                OnEscape();
                return true;
            case Keys.Tab:
                MoveFocus(+1, arrowsOnly: false);
                return true;
            case Keys.Tab | Keys.Shift:
                MoveFocus(-1, arrowsOnly: false);
                return true;
            case Keys.Down:
                MoveFocus(+1, arrowsOnly: true);
                return true;
            case Keys.Up:
                MoveFocus(-1, arrowsOnly: true);
                return true;
            case Keys.Enter:
            case Keys.Space:
                if (!_focusVisible) return false;
                Fire(Find(_focusId));
                return true;
        }
        return false;
    }

    protected virtual void OnEscape() => Close();

    protected void MoveFocus(int direction, bool arrowsOnly)
    {
        int count = _hots.Count;
        if (count == 0) return;

        int current = -1;
        if (_focusVisible)
            for (int i = 0; i < count; i++)
                if (_hots[i].Id == _focusId) { current = i; break; }

        // From "no focus", Down/Tab land on the first target and Up/Shift+Tab on the last.
        int index = current < 0 ? (direction > 0 ? -1 : count) : current;
        for (int step = 0; step < count; step++)
        {
            index += direction;
            if (index < 0 || index >= count)
            {
                if (arrowsOnly) return;                 // arrows stop at the ends
                index = direction > 0 ? 0 : count - 1;  // Tab wraps
            }
            var h = _hots[index];
            if (!h.Focusable || (arrowsOnly && !h.Arrow)) continue;
            SetFocus(h.Id, visible: true);
            return;
        }
    }

    // ── Motion ────────────────────────────────────────────────────────────────

    /// False when Windows' "Animation effects" setting is off; every animation then
    /// jumps straight to its end state and the frame timer never starts.
    protected bool MotionEnabled { get; set; } = true;

    protected bool IsAnimating => _frameTimer.Enabled;

    /// Requests frames. OnFrame() is then called about 60 times a second until it
    /// returns false. With motion off (or the window hidden) nothing is scheduled —
    /// OnFrame runs once with a long delta so every animation lands on its end state.
    protected void Animate()
    {
        if (IsDisposed) return;
        if (!MotionEnabled || !Visible)
        {
            OnFrame(SnapDelta);
            return;
        }
        if (_frameTimer.Enabled) return;
        _clock.Restart();
        _frameTimer.Start();
    }

    /// A delta long enough to finish any animation in one step.
    protected const float SnapDelta = 60f;

    /// Advance animations by `dt` seconds and invalidate what changed. Return true to
    /// be called again next frame.
    protected virtual bool OnFrame(float dt) => false;

    private void OnFrameTick(object? sender, EventArgs e)
    {
        // Real elapsed time, capped so a stall (debugger, busy UI thread) doesn't
        // make everything jump.
        float dt = Math.Min((float)_clock.Elapsed.TotalSeconds, 0.05f);
        _clock.Restart();
        if (!Visible || !OnFrame(dt)) StopFrames();
    }

    private void StopFrames()
    {
        _frameTimer.Stop();
        _clock.Reset();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
        {
            MotionEnabled = Native.AnimationsEnabled();
        }
        else
        {
            StopFrames();   // nothing runs while the window is hidden
            _hoverId = _pressedId = null;
            _focusVisible = false;
        }
    }

    // ── Paint ─────────────────────────────────────────────────────────────────

    protected sealed override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;      // integer rectangles fill crisply
        Render(g, e.ClipRectangle);
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    /// Paint everything that intersects `clip`.
    protected abstract void Render(Graphics g, Rectangle clip);

    /// Lay out and finish every animation so a DrawToBitmap shows the settled state.
    internal virtual void SnapForRender() => OnFrame(SnapDelta);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _frameTimer.Dispose();
        base.Dispose(disposing);
    }
}
