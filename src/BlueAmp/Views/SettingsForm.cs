using System.Drawing;
using System.Windows.Forms;
using BlueAmp.Helpers;
using BlueAmp.ViewModels;

namespace BlueAmp.Views;

/// Settings: grouped cards of toggles, drawn by hand like the popup.
///
/// Changes are held in the window until Save — Cancel, Esc or closing the window
/// discards them. Tab / arrows move between toggles, Space or Enter flips the
/// focused one, Enter with nothing focused saves.
internal sealed class SettingsForm : CanvasForm
{
    /// One toggle row. Add a setting by adding one line to BuildSettings().
    private sealed record Setting(string Section, string Title, string Description, Func<bool> Get, Action<bool> Set);

    private Setting[] BuildSettings() =>
    [
        new("General", "Launch at startup",
            "Start BlueAmp automatically when Windows starts.",
            () => _vm.LaunchAtStartup, v => _vm.LaunchAtStartup = v),
        new("General", "Remember last device",
            "Connect to the last used Bluetooth device on launch.",
            () => _vm.RememberLastDevice, v => _vm.RememberLastDevice = v),
        new("General", "Auto-reconnect on drop",
            "Retry automatically if the audio stream drops.",
            () => _vm.AutoReconnect, v => _vm.AutoReconnect = v),
        new("General", "Show notifications",
            "Tell me when the phone connects, drops or fails to reconnect while the popup is closed.",
            () => _vm.ShowNotifications, v => _vm.ShowNotifications = v),
        new("General", $"Global shortcut ({SettingsViewModel.HotkeyText})",
            "Connect to the last phone, or disconnect, from anywhere.",
            () => _vm.HotkeyEnabled, v => _vm.HotkeyEnabled = v),
        new("Diagnostics", "Enable diagnostic logging",
            "Off by default to stay lightweight. Errors are always recorded; turn this on to capture full activity.",
            () => _vm.KeepLogHistory, v => _vm.KeepLogHistory = v),
    ];

    private const int ClientW = 480;
    private const int Pad = 20;
    private const float KnobSeconds = 0.12f;

    private readonly SettingsViewModel _vm;
    private readonly Action _onSaved;
    private readonly Setting[] _settings;
    private readonly string[] _ids;
    private readonly bool[] _value;        // pending values, applied on Save
    private readonly float[] _knob;        // animated toggle positions
    private readonly Rectangle[] _rowRect;
    private readonly List<(string title, Rectangle label, Rectangle card)> _sections = new();
    private Rectangle _rSave, _rCancel, _rFooter;

    public SettingsForm(SettingsViewModel vm, Action onSaved)
    {
        _vm = vm;
        _onSaved = onSaved;
        _settings = BuildSettings();
        _ids = new string[_settings.Length];
        _value = new bool[_settings.Length];
        _knob = new float[_settings.Length];
        _rowRect = new Rectangle[_settings.Length];
        for (int i = 0; i < _settings.Length; i++)
        {
            _ids[i] = "row:" + i;
            _value[i] = _settings[i].Get();
            _knob[i] = _value[i] ? 1f : 0f;
        }

        Text            = "Settings — BlueAmp";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox     = false;
        MinimizeBox     = false;
        ShowIcon        = false;
        StartPosition   = FormStartPosition.CenterScreen;
        ShowInTaskbar   = false;
        BackColor       = Theme.WindowBg;

        Relayout();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.UseDarkTitleBar(Handle, Theme.WindowBg);
        RefreshScale();
    }

    protected override void OnScaleChanged(float previous) => Relayout();

    // ── Layout ────────────────────────────────────────────────────────────────

    private int ToggleW => S(40);
    private int ToggleH => S(22);
    private int DescriptionWidth => S(ClientW) - 2 * S(Pad) - 2 * S(16) - ToggleW - S(20);

    private void Relayout()
    {
        int w = S(ClientW), pad = S(Pad);
        _sections.Clear();
        ClearHots();

        int y = S(18);
        int i = 0;
        while (i < _settings.Length)
        {
            string section = _settings[i].Section;
            var label = new Rectangle(pad + S(2), y, w - 2 * pad, S(16));
            y += S(16) + S(8);
            int cardTop = y;

            for (; i < _settings.Length && _settings[i].Section == section; i++)
            {
                int descH = WrappedHeight(_settings[i].Description, F(Theme.Small), DescriptionWidth);
                int rowH = S(13) + S(19) + S(3) + descH + S(13);
                _rowRect[i] = new Rectangle(pad, y, w - 2 * pad, rowH);
                int index = i;
                AddHot(_ids[i], _rowRect[i], () => Flip(index), arrow: true);
                y += rowH;
            }

            _sections.Add((section.ToUpperInvariant(), label, new Rectangle(pad, cardTop, w - 2 * pad, y - cardTop)));
            y += S(20);
        }

        int footerH = S(64);
        _rFooter = new Rectangle(0, y, w, footerH);
        int bh = S(32), bw = S(92);
        _rSave = new Rectangle(w - pad - bw, y + (footerH - bh) / 2, bw, bh);
        _rCancel = new Rectangle(_rSave.Left - S(8) - bw, _rSave.Y, bw, bh);
        AddHot("cancel", _rCancel, Close);
        AddHot("save", _rSave, Save);

        var size = new Size(w, y + footerH);
        if (ClientSize != size) ClientSize = size;
        Invalidate();
    }

    // ── Behaviour ─────────────────────────────────────────────────────────────

    private void Flip(int index)
    {
        _value[index] = !_value[index];
        Animate();
    }

    private void Save()
    {
        for (int i = 0; i < _settings.Length; i++) _settings[i].Set(_value[i]);
        _vm.SaveCommand.Execute(null);
        _onSaved();
        Close();
    }

    protected override bool HandleKey(Keys key)
    {
        if (base.HandleKey(key)) return true;
        if (key == Keys.Enter) { Save(); return true; }   // nothing focused: the default button
        return false;
    }

    protected override bool OnFrame(float dt)
    {
        bool more = false;
        for (int i = 0; i < _knob.Length; i++)
        {
            float target = _value[i] ? 1f : 0f;
            if (_knob[i] == target) continue;
            float step = dt / KnobSeconds;
            _knob[i] = target > _knob[i] ? Math.Min(target, _knob[i] + step) : Math.Max(target, _knob[i] - step);
            Invalidate(Rectangle.Inflate(ToggleRect(i), S(4), S(4)));
            more |= _knob[i] != target;
        }
        return more;
    }

    // ── Paint ─────────────────────────────────────────────────────────────────

    private Rectangle ToggleRect(int i)
    {
        var row = _rowRect[i];
        return new Rectangle(row.Right - S(16) - ToggleW, row.Y + (row.Height - ToggleH) / 2, ToggleW, ToggleH);
    }

    protected override void Render(Graphics g, Rectangle clip)
    {
        g.FillRectangle(Theme.Fill(Theme.WindowBg), clip);
        int line = Math.Max(1, S(1));

        foreach (var (title, label, card) in _sections)
        {
            DrawLine(g, title, F(Theme.Caption, Theme.Face.Semibold), label, Theme.TextMuted);
            Theme.FillRounded(g, card, S(Theme.RadiusCard), Theme.Surface);
            Theme.StrokeRounded(g, card, S(Theme.RadiusCard), Theme.Stroke, line);
        }

        for (int i = 0; i < _settings.Length; i++)
        {
            var row = _rowRect[i];
            if (!clip.IntersectsWith(row)) continue;
            var st = StateOf(_ids[i]);
            var inner = Rectangle.Inflate(row, -S(4), -S(4));

            if ((st & (Ix.Hover | Ix.Pressed)) != 0)
                Theme.FillRounded(g, inner, S(Theme.RadiusCtl), (st & Ix.Pressed) != 0 ? Theme.Surface3 : Theme.Surface2);

            // Hairline between rows of the same card.
            if (i > 0 && _settings[i - 1].Section == _settings[i].Section && (st & (Ix.Hover | Ix.Pressed)) == 0
                && (StateOf(_ids[i - 1]) & (Ix.Hover | Ix.Pressed)) == 0)
                g.FillRectangle(Theme.Fill(Theme.Stroke), row.X + S(16), row.Y, row.Width - S(32), line);

            int x = row.X + S(16);
            DrawLine(g, _settings[i].Title, F(Theme.Title), new Rectangle(x, row.Y + S(13), DescriptionWidth, S(19)), Theme.TextPrimary);
            DrawWrapped(g, _settings[i].Description, F(Theme.Small),
                new Rectangle(x, row.Y + S(13) + S(19) + S(3), DescriptionWidth, row.Height - S(13) - S(19) - S(3) - S(8)),
                Theme.TextSecondary);

            float k = _knob[i];
            Widgets.Toggle(g, ToggleRect(i), k * k * (3f - 2f * k), st, UiScale);   // smoothstep: eases both ways
            if ((st & Ix.Focused) != 0) Widgets.FocusRing(g, Rectangle.Inflate(inner, -S(2), -S(2)), S(Theme.RadiusCtl), UiScale);
        }

        if (clip.IntersectsWith(_rFooter))
        {
            g.FillRectangle(Theme.Fill(Theme.Stroke), 0, _rFooter.Y, _rFooter.Width, line);
            DrawLine(g, AppInfo.VersionLabel, F(Theme.Caption),
                new Rectangle(S(Pad) + S(2), _rCancel.Y, _rCancel.Left - S(Pad) - S(14), _rCancel.Height), Theme.TextMuted);
            var font = F(Theme.Small, Theme.Face.Semibold);
            Widgets.Button(g, _rCancel, "Cancel", font, ButtonKind.Secondary, StateOf("cancel"), Theme.WindowBg, UiScale);
            Widgets.Button(g, _rSave, "Save", font, ButtonKind.Primary, StateOf("save"), Theme.WindowBg, UiScale);
        }
    }

    protected override void InvalidateHot(string? id)
    {
        // A row's hover also hides the hairlines above and below it.
        if (id is not null && id.StartsWith("row:", StringComparison.Ordinal))
        {
            int i = Array.IndexOf(_ids, id);
            if (i >= 0) Invalidate(Rectangle.Inflate(_rowRect[i], 0, _rowRect[i].Height));
            return;
        }
        base.InvalidateHot(id);
    }
}
