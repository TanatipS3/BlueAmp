using System.Drawing;
using System.Windows.Forms;

namespace BlueAmp.Views;

/// Interaction state of a drawn control, as reported by CanvasForm.StateOf().
[Flags]
internal enum Ix
{
    None    = 0,
    Hover   = 1,
    Pressed = 2,
    Focused = 4
}

internal enum ButtonKind
{
    Primary,     // solid accent — one per surface at most
    Secondary,   // neutral raised
    Ghost,       // text only until hovered
    Danger       // error-tinted
}

/// The drawn "controls" shared by the popup, Settings and Diagnostics. None of them
/// is a window: each is a function that paints one state of a button, toggle, chip
/// or scrollbar into a rectangle. Hit-testing and focus live in CanvasForm.
internal static class Widgets
{
    public const TextFormatFlags TextBase =
        TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsClipping;

    public const TextFormatFlags OneLine =
        TextBase | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;

    public const TextFormatFlags Centered = OneLine | TextFormatFlags.HorizontalCenter;

    public const TextFormatFlags Wrapped = TextBase | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl;

    public static void Button(Graphics g, Rectangle r, string text, Font font, ButtonKind kind, Ix state,
                              Color backdrop, float scale)
    {
        bool hover = (state & Ix.Hover) != 0, pressed = (state & Ix.Pressed) != 0;
        float radius = Theme.RadiusCtl * scale;
        Color fill, fg;
        Color? outline = null;

        switch (kind)
        {
            case ButtonKind.Primary:
                fill = pressed ? Theme.Mix(Theme.Accent, Color.Black, 0.18f)
                     : hover   ? Theme.Mix(Theme.Accent, Color.White, 0.16f)
                     : Theme.Accent;
                fg = Theme.OnAccent;
                break;

            case ButtonKind.Danger:
                fill = Theme.Tint(backdrop, Theme.Error, pressed ? 0.34f : hover ? 0.26f : 0.16f);
                fg = Theme.ErrorText;
                break;

            case ButtonKind.Ghost:
                fill = pressed ? Theme.Surface3 : hover ? Theme.Surface2 : backdrop;
                fg = hover || pressed ? Theme.TextPrimary : Theme.TextSecondary;
                break;

            default:
                fill = pressed ? Theme.Surface : hover ? Theme.Surface3 : Theme.Surface2;
                fg = hover || pressed ? Theme.TextPrimary : Theme.TextSecondary;
                outline = hover ? Theme.TextFaint : Theme.StrokeHi;
                break;
        }

        if (fill != backdrop) Theme.FillRounded(g, r, radius, fill);
        if (outline is { } o) Theme.StrokeRounded(g, r, radius, o, Math.Max(1f, MathF.Round(scale)));
        TextRenderer.DrawText(g, text, font, r, fg, Centered);
        if ((state & Ix.Focused) != 0) FocusRing(g, r, radius, scale);
    }

    /// Two-pixel light ring just outside the control, like the Windows 11 focus visual.
    public static void FocusRing(Graphics g, Rectangle r, float radius, float scale)
    {
        int gap = (int)MathF.Round(2 * scale);
        float t = MathF.Max(1.5f, 2f * scale);
        var outer = Rectangle.Inflate(r, gap, gap);
        Theme.StrokeRounded(g, outer, radius + gap, Theme.TextPrimary, t);
    }

    /// Toggle switch. `t` is the knob position from 0 (off) to 1 (on), so the caller
    /// can animate it; the track colour follows the knob.
    public static void Toggle(Graphics g, Rectangle r, float t, Ix state, float scale)
    {
        bool hover = (state & Ix.Hover) != 0;
        var off = hover ? Theme.TextFaint : Theme.Surface3;
        var on  = hover ? Theme.Mix(Theme.Accent, Color.White, 0.14f) : Theme.Accent;
        Theme.FillRounded(g, r, r.Height / 2f, Theme.Mix(off, on, t));
        if (t < 0.5f) Theme.StrokeRounded(g, r, r.Height / 2f, Theme.Mix(Theme.TextFaint, on, t * 2f), Math.Max(1f, MathF.Round(scale)));

        float inset = 3f * scale;
        float d = r.Height - 2 * inset;
        if ((state & Ix.Pressed) != 0) d += 1f * scale;
        float x = r.X + inset + (r.Width - 2 * inset - d) * t;
        float y = r.Y + (r.Height - d) / 2f;
        g.FillEllipse(Theme.Fill(Theme.Mix(Theme.TextSecondary, Color.White, t)), x, y, d, d);
    }

    /// Small rounded label. Returns its width so chips can be laid out in a row.
    public static int Chip(Graphics g, int x, int y, int height, string text, Font font, Color fg, Color fill, float scale)
    {
        int w = ChipWidth(text, font, scale);
        var r = new Rectangle(x, y, w, height);
        Theme.FillRounded(g, r, height / 2f, fill);
        TextRenderer.DrawText(g, text, font, r, fg, Centered);
        return w;
    }

    public static int ChipWidth(string text, Font font, float scale) =>
        TextRenderer.MeasureText(text, font, Size.Empty, TextBase | TextFormatFlags.SingleLine).Width + (int)MathF.Round(14 * scale);

    public static void Scrollbar(Graphics g, Rectangle thumb, bool active)
    {
        if (thumb.Height <= 0) return;
        Theme.FillRounded(g, thumb, thumb.Width / 2f, active ? Theme.TextMuted : Theme.TextFaint);
    }
}

/// Scroll position for a hand-drawn list: content taller than its viewport, a pixel
/// offset, and the geometry of the thin thumb that shows where you are.
internal sealed class ScrollModel
{
    public int Offset { get; private set; }
    public int Content { get; private set; }
    public int Viewport { get; private set; }

    public int Max => Math.Max(0, Content - Viewport);
    public bool Needed => Content > Viewport;
    public bool AtEnd => Offset >= Max;

    /// Returns true if the offset had to change to stay in range.
    public bool SetExtent(int content, int viewport)
    {
        Content = Math.Max(0, content);
        Viewport = Math.Max(0, viewport);
        return ScrollTo(Offset);
    }

    /// Returns true if the offset changed.
    public bool ScrollTo(int offset)
    {
        int clamped = Math.Clamp(offset, 0, Max);
        if (clamped == Offset) return false;
        Offset = clamped;
        return true;
    }

    public bool ScrollBy(int delta) => ScrollTo(Offset + delta);

    /// Scrolls the least distance that brings [top, bottom) into view.
    public bool Reveal(int top, int bottom)
    {
        if (top < Offset) return ScrollTo(top);
        if (bottom > Offset + Viewport) return ScrollTo(bottom - Viewport);
        return false;
    }

    public Rectangle Thumb(Rectangle track, int minLength)
    {
        if (!Needed || track.Height <= 0) return Rectangle.Empty;
        int len = Math.Clamp((int)((long)track.Height * Viewport / Content), Math.Min(minLength, track.Height), track.Height);
        int travel = track.Height - len;
        int y = Max == 0 ? 0 : (int)((long)travel * Offset / Max);
        return new Rectangle(track.X, track.Y + y, track.Width, len);
    }

    /// Offset that puts the thumb's top at `thumbTop` — for dragging the thumb.
    public int OffsetForThumb(Rectangle track, int thumbLength, int thumbTop)
    {
        int travel = track.Height - thumbLength;
        if (travel <= 0) return 0;
        return (int)((long)Max * Math.Clamp(thumbTop - track.Y, 0, travel) / travel);
    }
}
