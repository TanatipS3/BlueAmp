using System.Collections.Specialized;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using BlueAmp.Models;
using BlueAmp.ViewModels;

namespace BlueAmp.Views;

/// The diagnostics log: a toolbar of filter pills and actions, a hand-drawn
/// virtualised list, and a footer with the event count.
///
/// Rows show one line of message (plus one of detail) until selected; the selected
/// row expands to the full wrapped message, its tags and the whole detail text.
/// Click or Up/Down selects, Esc clears the selection and then closes the window.
internal sealed class DiagnosticsForm : CanvasForm
{
    /// Raised by the "Save report…" button. The application root decides what a
    /// report contains and where it goes.
    public event Action? SaveReportRequested;

    private const int ToolbarH = 52;
    private const int FooterH = 32;
    private const int TextLeft = 104;      // where the message column starts
    private const int TextRight = 22;      // room for the scrollbar

    private readonly DiagnosticViewModel _vm;
    private readonly List<DiagnosticEntry> _rows = new();
    private readonly List<int> _tops = new();          // _tops[i] = y of row i; one extra = total height
    private readonly ScrollModel _scroll = new();
    private readonly Dictionary<string, int> _chipWidths = new();
    private readonly string[] _filterIds;
    private readonly Rectangle[] _filterRects;

    private DiagnosticEntry? _selected;
    private int _hoverRow = -1;
    private Rectangle _rList, _rCopy, _rClear, _rSave;
    private string _countText = "", _status = "";
    private bool _draggingThumb;
    private int _thumbGrab;

    public DiagnosticsForm(DiagnosticViewModel vm)
    {
        _vm = vm;
        _filterIds = DiagnosticViewModel.Filters.Select(f => "filter:" + f).ToArray();
        _filterRects = new Rectangle[_filterIds.Length];

        Text          = "Diagnostics — BlueAmp";
        ShowIcon      = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor     = Theme.WindowBg;
        ClientSize    = new Size(S(680), S(520));
        ApplyMinimumSize();

        _vm.PropertyChanged += OnVmChanged;
        _vm.Entries.CollectionChanged += OnEntriesChanged;
        Reload();
    }

    protected override bool AcceptSuggestedDpiBounds => true;   // user-sized window: keep its proportions

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.UseDarkTitleBar(Handle, Theme.WindowBg);
        RefreshScale();
    }

    protected override void OnScaleChanged(float previous)
    {
        _chipWidths.Clear();
        // On a DPI change Windows hands over the rescaled window size itself;
        // otherwise keep the window's proportions by scaling it here.
        if (!InDpiChange && previous > 0f)
        {
            float k = UiScale / previous;
            ClientSize = new Size((int)MathF.Round(ClientSize.Width * k), (int)MathF.Round(ClientSize.Height * k));
        }
        ApplyMinimumSize();
        Relayout(stickToEnd: _scroll.AtEnd);
    }

    private void ApplyMinimumSize() => MinimumSize = SizeFromClientSize(new Size(S(600), S(340)));

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_tops.Count > 0) Relayout(stickToEnd: _scroll.AtEnd);
    }

    // ── Data ──────────────────────────────────────────────────────────────────

    /// The log gains one entry at a time and trims one from the front when full, so
    /// apply just that change instead of re-filtering up to 500 entries per log line.
    private void OnEntriesChanged(object? s, NotifyCollectionChangedEventArgs e)
    {
        if (IsDisposed) return;
        bool atEnd = _scroll.AtEnd;
        int removedAbove = 0;

        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is not null:
                foreach (DiagnosticEntry entry in e.NewItems)
                    if (_vm.Matches(entry)) _rows.Add(entry);
                break;

            case NotifyCollectionChangedAction.Remove when e.OldItems is not null:
                foreach (DiagnosticEntry entry in e.OldItems)
                {
                    int at = _rows.IndexOf(entry);
                    if (at < 0) continue;
                    if (at + 1 < _tops.Count) removedAbove += _tops[at + 1] - _tops[at];
                    _rows.RemoveAt(at);
                    _hoverRow = -1;
                    if (ReferenceEquals(entry, _selected)) _selected = null;
                }
                break;

            default:   // cleared, or anything unusual
                Reload();
                return;
        }

        // Only the rows changed: skip the toolbar layout and repaint below it.
        LayoutRows(stickToEnd: atEnd);
        // Rows trimmed from the front would otherwise slide the text being read.
        if (!atEnd && removedAbove > 0) _scroll.ScrollBy(-removedAbove);
        Invalidate(new Rectangle(0, _rList.Top, ClientSize.Width, ClientSize.Height - _rList.Top));
    }

    private void OnVmChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DiagnosticViewModel.FilteredEntries)) Reload();
    }

    private void Reload()
    {
        if (IsDisposed) return;
        _rows.Clear();
        foreach (var entry in _vm.FilteredEntries) _rows.Add(entry);
        if (_selected is not null && !_rows.Contains(_selected)) _selected = null;
        _hoverRow = -1;
        Relayout(stickToEnd: true);
    }

    // ── Layout ────────────────────────────────────────────────────────────────

    private int TextWidth => Math.Max(S(120), ClientSize.Width - S(TextLeft) - S(TextRight));

    private int CollapsedHeight(DiagnosticEntry e) =>
        string.IsNullOrEmpty(e.Detail) ? S(34) : S(52);

    private int ExpandedHeight(DiagnosticEntry e)
    {
        int h = S(8) + Math.Max(S(18), WrappedHeight(e.Message, F(Theme.Body), TextWidth));
        if (e.Tags.Length > 0) h += S(6) + S(18);
        if (!string.IsNullOrEmpty(e.Detail))
            h += S(8) + S(8) + WrappedHeight(e.Detail, F(Theme.Caption, Theme.Face.Mono), TextWidth - S(20)) + S(8);
        return h + S(10);
    }

    private void Relayout(bool stickToEnd)
    {
        LayoutRows(stickToEnd);
        LayoutToolbar();
        Invalidate();
    }

    private void LayoutRows(bool stickToEnd)
    {
        int w = ClientSize.Width, h = ClientSize.Height;
        _rList = new Rectangle(0, S(ToolbarH), w, Math.Max(0, h - S(ToolbarH) - S(FooterH)));

        _tops.Clear();
        int y = S(6);
        for (int i = 0; i < _rows.Count; i++)
        {
            _tops.Add(y);
            y += ReferenceEquals(_rows[i], _selected) ? ExpandedHeight(_rows[i]) : CollapsedHeight(_rows[i]);
        }
        _tops.Add(y);
        _scroll.SetExtent(y + S(6), _rList.Height);
        if (stickToEnd) _scroll.ScrollTo(_scroll.Max);

        int total = _vm.Entries.Count;
        _countText = _rows.Count == total
            ? (total == 1 ? "1 event" : $"{total} events")
            : $"{_rows.Count} of {total} events";
    }

    private void LayoutToolbar()
    {
        int w = ClientSize.Width;
        // Toolbar: filter pills on the left, actions on the right.
        ClearHots();
        var pillFont = F(Theme.Small, Theme.Face.Semibold);
        int x = S(16), by = (S(ToolbarH) - S(28)) / 2;
        for (int i = 0; i < _filterIds.Length; i++)
        {
            string filter = DiagnosticViewModel.Filters[i];
            _filterRects[i] = new Rectangle(x, by, LineWidth(filter, pillFont) + S(24), S(28));
            AddHot(_filterIds[i], _filterRects[i], () => SetFilter(filter));
            x += _filterRects[i].Width + S(6);
        }

        int right = w - S(16);
        _rSave = RightButton("Save report…", pillFont, ref right, by);
        _rClear = RightButton("Clear", pillFont, ref right, by);
        _rCopy = RightButton("Copy", pillFont, ref right, by);
        AddHot("copy", _rCopy, Copy);
        AddHot("clear", _rClear, () => { _status = ""; _vm.ClearCommand.Execute(null); });
        AddHot("save-report", _rSave, () => SaveReportRequested?.Invoke());
    }

    private Rectangle RightButton(string text, Font font, ref int right, int y)
    {
        int bw = LineWidth(text, font) + S(26);
        right -= bw;
        var r = new Rectangle(right, y, bw, S(28));
        right -= S(8);
        return r;
    }

    // ── Behaviour ─────────────────────────────────────────────────────────────

    private void SetFilter(string filter)
    {
        _status = "";
        _vm.FilterCommand.Execute(filter);     // raises FilteredEntries → Reload
        Invalidate();
    }

    private void Copy()
    {
        _vm.CopyCommand.Execute(null);
        _status = _rows.Count == 0 ? "Nothing to copy" : _rows.Count == 1 ? "Copied 1 event" : $"Copied {_rows.Count} events";
        Invalidate(FooterRect);
    }

    private Rectangle FooterRect => new(0, ClientSize.Height - S(FooterH), ClientSize.Width, S(FooterH));

    private int RowAt(Point p)
    {
        if (!_rList.Contains(p) || p.X >= ScrollZoneLeft) return -1;
        int y = p.Y - _rList.Y + _scroll.Offset;
        int i = FirstRowAt(y);
        return i >= 0 && i < _rows.Count && y < _tops[i + 1] ? i : -1;
    }

    /// Index of the row containing content-y (binary search over the row tops).
    private int FirstRowAt(int y)
    {
        int lo = 0, hi = _rows.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_tops[mid] <= y) { found = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return found;
    }

    private void SelectRow(int index, bool toggle)
    {
        if (index < 0 || index >= _rows.Count) return;
        var entry = _rows[index];
        _selected = toggle && ReferenceEquals(entry, _selected) ? null : entry;
        Relayout(stickToEnd: false);
        _scroll.Reveal(_tops[index] - S(6), _tops[index + 1] + S(6));
        Invalidate();
    }

    private int SelectedIndex => _selected is null ? -1 : _rows.IndexOf(_selected);

    internal void SelectIndex(int index) => SelectRow(index, toggle: false);   // render harness

    protected override void OnBackgroundClick(Point p)
    {
        int row = RowAt(p);
        if (row >= 0) SelectRow(row, toggle: true);
    }

    protected override void OnEscape()
    {
        if (_selected is null) { Close(); return; }
        _selected = null;
        Relayout(stickToEnd: false);
    }

    protected override bool HandleKey(Keys key)
    {
        int page = Math.Max(1, _rList.Height - S(40));
        switch (key)
        {
            case Keys.Down:     MoveSelection(+1); return true;
            case Keys.Up:       MoveSelection(-1); return true;
            case Keys.Home:     if (_rows.Count > 0) SelectRow(0, false); return true;
            case Keys.End:      if (_rows.Count > 0) SelectRow(_rows.Count - 1, false); return true;
            case Keys.PageDown: if (_scroll.ScrollBy(page)) Invalidate(_rList); return true;
            case Keys.PageUp:   if (_scroll.ScrollBy(-page)) Invalidate(_rList); return true;
        }
        return base.HandleKey(key);
    }

    private void MoveSelection(int delta)
    {
        if (_rows.Count == 0) return;
        int current = SelectedIndex;
        int next = current < 0 ? (delta > 0 ? FirstVisibleRow() : _rows.Count - 1) : Math.Clamp(current + delta, 0, _rows.Count - 1);
        if (next != current) SelectRow(next, toggle: false);
    }

    private int FirstVisibleRow() => Math.Max(0, FirstRowAt(_scroll.Offset + S(6)));

    // ── Mouse: list hover, wheel, scrollbar drag ──────────────────────────────

    private int ScrollZoneLeft => ClientSize.Width - S(14);

    private Rectangle ScrollTrack => new(ClientSize.Width - S(9), _rList.Y + S(4), S(5), Math.Max(0, _rList.Height - S(8)));

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_scroll.ScrollBy(-e.Delta * S(60) / 120)) { Invalidate(_rList); UpdateHoverRow(PointToClient(Cursor.Position)); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && _scroll.Needed && _rList.Contains(e.Location) && e.X >= ScrollZoneLeft)
        {
            var track = ScrollTrack;
            var thumb = _scroll.Thumb(track, S(28));
            // Grab the thumb where it was hit; a click on the track centres it there.
            _thumbGrab = thumb.Contains(new Point(thumb.X, e.Y)) ? e.Y - thumb.Y : thumb.Height / 2;
            _draggingThumb = true;
            DragThumb(e.Y);
            return;
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_draggingThumb) { DragThumb(e.Y); return; }
        base.OnMouseMove(e);
        UpdateHoverRow(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_draggingThumb)
        {
            _draggingThumb = false;
            Invalidate(_rList);
            return;
        }
        base.OnMouseUp(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        UpdateHoverRow(new Point(-1, -1));
    }

    private void DragThumb(int mouseY)
    {
        var track = ScrollTrack;
        int len = _scroll.Thumb(track, S(28)).Height;
        if (_scroll.ScrollTo(_scroll.OffsetForThumb(track, len, mouseY - _thumbGrab))) Invalidate(_rList);
    }

    private void UpdateHoverRow(Point p)
    {
        int row = RowAt(p);
        if (row == _hoverRow) return;
        // Only the row the pointer left and the one it entered change.
        var before = RowBounds(_hoverRow);
        _hoverRow = row;
        var after = RowBounds(row);
        if (!before.IsEmpty) Invalidate(Rectangle.Intersect(before, _rList));
        if (!after.IsEmpty) Invalidate(Rectangle.Intersect(after, _rList));
    }

    // ── Paint ─────────────────────────────────────────────────────────────────

    protected override void Render(Graphics g, Rectangle clip)
    {
        int w = ClientSize.Width, h = ClientSize.Height, line = Math.Max(1, S(1));
        g.FillRectangle(Theme.Fill(Theme.WindowBg), clip);

        if (clip.IntersectsWith(_rList))
        {
            if (_rows.Count == 0) DrawEmpty(g);
            else DrawRows(g, clip);
        }

        if (clip.Top < S(ToolbarH))
        {
            g.FillRectangle(Theme.Fill(Theme.WindowBg), 0, 0, w, S(ToolbarH));
            g.FillRectangle(Theme.Fill(Theme.Stroke), 0, S(ToolbarH) - line, w, line);
            var font = F(Theme.Small, Theme.Face.Semibold);
            for (int i = 0; i < _filterIds.Length; i++)
            {
                bool on = DiagnosticViewModel.Filters[i] == _vm.ActiveFilter;
                DrawPill(g, _filterRects[i], DiagnosticViewModel.Filters[i], font, on, StateOf(_filterIds[i]));
            }
            Widgets.Button(g, _rCopy, "Copy", font, ButtonKind.Secondary, StateOf("copy"), Theme.WindowBg, UiScale);
            Widgets.Button(g, _rClear, "Clear", font, ButtonKind.Secondary, StateOf("clear"), Theme.WindowBg, UiScale);
            Widgets.Button(g, _rSave, "Save report…", font, ButtonKind.Secondary, StateOf("save-report"), Theme.WindowBg, UiScale);
        }

        var footer = FooterRect;
        if (clip.IntersectsWith(footer))
        {
            g.FillRectangle(Theme.Fill(Theme.WindowBg), footer);
            g.FillRectangle(Theme.Fill(Theme.Stroke), 0, footer.Y, w, line);
            var text = new Rectangle(S(16), footer.Y + line, w - S(32), footer.Height - line);
            DrawLine(g, _countText, F(Theme.Small), text, Theme.TextSecondary);
            string hint = _status.Length > 0 ? _status : _rows.Count > 0 ? "Select an entry to read it in full" : "";
            DrawLine(g, hint, F(Theme.Small), text, Theme.TextMuted, TextFormatFlags.Right);
        }
    }

    private void DrawPill(Graphics g, Rectangle r, string text, Font font, bool selected, Ix state)
    {
        bool hover = (state & (Ix.Hover | Ix.Pressed)) != 0;
        Color fill = selected ? Theme.Tint(Theme.WindowBg, Theme.Accent, hover ? 0.24f : 0.17f)
                   : hover ? Theme.Surface2 : Theme.WindowBg;
        Color fg = selected ? Theme.Accent : hover ? Theme.TextPrimary : Theme.TextSecondary;
        Theme.FillRounded(g, r, r.Height / 2f, fill);
        if (!selected) Theme.StrokeRounded(g, r, r.Height / 2f, Theme.StrokeHi, Math.Max(1, S(1)));
        TextRenderer.DrawText(g, text, font, r, fg, Widgets.Centered);
        if ((state & Ix.Focused) != 0) Widgets.FocusRing(g, r, r.Height / 2f, UiScale);
    }

    private void DrawEmpty(Graphics g)
    {
        bool filtered = _vm.Entries.Count > 0;
        string title = filtered ? "Nothing matches this filter" : "No events yet";
        string sub = filtered
            ? "Choose All to see every recorded event."
            : "Enable diagnostic logging in Settings to record full activity.";
        int cy = _rList.Y + _rList.Height / 2;
        DrawLine(g, title, F(16f, Theme.Face.Semibold), new Rectangle(_rList.X + S(16), cy - S(26), _rList.Width - S(32), S(24)),
            Theme.TextSecondary, TextFormatFlags.HorizontalCenter);
        DrawLine(g, sub, F(Theme.Body), new Rectangle(_rList.X + S(16), cy + S(2), _rList.Width - S(32), S(20)),
            Theme.TextMuted, TextFormatFlags.HorizontalCenter);
    }

    // Strings a row draws on every paint, made once per entry. Weakly keyed, so they
    // go when the log trims or clears the entry.
    private sealed class RowText
    {
        public required string Time { get; init; }
        public string? DetailLine { get; init; }
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<DiagnosticEntry, RowText> _rowText = new();

    private static RowText MakeRowText(DiagnosticEntry e) => new()
    {
        Time = e.Timestamp.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
        DetailLine = string.IsNullOrEmpty(e.Detail) ? null : FirstLine(e.Detail)
    };

    private Rectangle RowBounds(int row) =>
        row < 0 || row + 1 >= _tops.Count
            ? Rectangle.Empty
            : new Rectangle(0, _rList.Y + _tops[row] - _scroll.Offset, ClientSize.Width, _tops[row + 1] - _tops[row]);

    private void DrawRows(Graphics g, Rectangle clip)
    {
        g.SetClip(_rList, CombineMode.Intersect);
        int textX = S(TextLeft), textW = TextWidth;
        var timeFont = F(Theme.Caption, Theme.Face.Mono);
        var msgFont = F(Theme.Body);
        var detailFont = F(Theme.Small);
        var monoFont = F(Theme.Caption, Theme.Face.Mono);
        var chipFont = F(Theme.Caption);

        int first = Math.Max(0, FirstRowAt(_scroll.Offset));
        for (int i = first; i < _rows.Count; i++)
        {
            int top = _rList.Y + _tops[i] - _scroll.Offset;
            if (top >= _rList.Bottom) break;
            int height = _tops[i + 1] - _tops[i];
            // Rows outside the area being repainted (a hover change repaints two).
            if (top + height <= clip.Top || top >= clip.Bottom) continue;
            var entry = _rows[i];
            bool selected = ReferenceEquals(entry, _selected);

            var card = new Rectangle(S(8), top, ScrollZoneLeft - S(8) - S(2), height);
            var back = Theme.WindowBg;
            if (selected) back = Theme.Surface;
            else if (i == _hoverRow) back = Theme.Tint(Theme.WindowBg, Theme.Surface, 0.7f);
            if (back != Theme.WindowBg) Theme.FillRounded(g, Rectangle.Inflate(card, 0, -S(1)), S(Theme.RadiusCard), back);
            if (selected) Theme.StrokeRounded(g, Rectangle.Inflate(card, 0, -S(1)), S(Theme.RadiusCard), Theme.Stroke, Math.Max(1, S(1)));

            var level = entry.Level switch
            {
                DiagnosticLevel.Success => Theme.Accent,
                DiagnosticLevel.Warning => Theme.Warn,
                DiagnosticLevel.Error   => Theme.Error,
                _                       => Theme.TextFaint
            };

            int y = top + S(8);
            var text = _rowText.GetValue(entry, MakeRowText);
            DrawLine(g, text.Time, timeFont, new Rectangle(S(20), y, S(60), S(18)), Theme.TextMuted);
            g.FillEllipse(Theme.Fill(level), S(86), y + S(5), S(8), S(8));

            if (!selected)
            {
                // One line of message with the tags at its right, one line of detail.
                int chipsW = ChipsWidth(entry, chipFont);
                DrawLine(g, entry.Message, msgFont, new Rectangle(textX, y, textW - chipsW - (chipsW > 0 ? S(10) : 0), S(18)), Theme.TextPrimary);
                if (chipsW > 0) DrawChips(g, entry, chipFont, textX + textW - chipsW, y, back);
                if (!string.IsNullOrEmpty(entry.Detail))
                    DrawLine(g, text.DetailLine!, detailFont, new Rectangle(textX, y + S(20), textW, S(16)), Theme.TextMuted);
                continue;
            }

            // Expanded: everything, wrapped.
            int mh = Math.Max(S(18), WrappedHeight(entry.Message, msgFont, textW));
            DrawWrapped(g, entry.Message, msgFont, new Rectangle(textX, y, textW, mh), Theme.TextPrimary);
            y += mh;
            if (entry.Tags.Length > 0)
            {
                y += S(6);
                DrawChips(g, entry, chipFont, textX, y, back);
                y += S(18);
            }
            if (!string.IsNullOrEmpty(entry.Detail))
            {
                y += S(8);
                int dh = WrappedHeight(entry.Detail, monoFont, textW - S(20));
                var box = new Rectangle(textX, y, textW, dh + S(16));
                Theme.FillRounded(g, box, S(Theme.RadiusCtl), Theme.WindowBg);
                DrawWrapped(g, entry.Detail, monoFont, new Rectangle(box.X + S(10), box.Y + S(8), box.Width - S(20), dh), Theme.TextSecondary);
            }
        }

        if (_scroll.Needed)
            Widgets.Scrollbar(g, _scroll.Thumb(ScrollTrack, S(28)), _draggingThumb);
        g.SetClip(clip);
    }

    private static string FirstLine(string text)
    {
        int nl = text.AsSpan().IndexOfAny('\r', '\n');
        return nl < 0 ? text : text[..nl];
    }

    private int ChipW(string tag, Font font)
    {
        if (!_chipWidths.TryGetValue(tag, out int w))
            _chipWidths[tag] = w = Widgets.ChipWidth(tag, font, UiScale);
        return w;
    }

    private int ChipsWidth(DiagnosticEntry e, Font font)
    {
        int w = 0;
        for (int i = 0; i < e.Tags.Length; i++) w += ChipW(e.Tags[i], font) + (i > 0 ? S(4) : 0);
        return w;
    }

    private void DrawChips(Graphics g, DiagnosticEntry e, Font font, int x, int y, Color backdrop)
    {
        var fill = Theme.Tint(backdrop, Theme.TextSecondary, 0.14f);
        for (int i = 0; i < e.Tags.Length; i++)
        {
            int cw = ChipW(e.Tags[i], font);
            var r = new Rectangle(x, y, cw, S(18));
            Theme.FillRounded(g, r, S(9), fill);
            TextRenderer.DrawText(g, e.Tags[i], font, r, Theme.TextSecondary, Widgets.Centered);
            x += cw + S(4);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // The log lives as long as the app — detach, or every Diagnostics window
            // ever opened would stay in memory and keep being updated.
            _vm.PropertyChanged -= OnVmChanged;
            _vm.Entries.CollectionChanged -= OnEntriesChanged;
        }
        base.Dispose(disposing);
    }
}
