using System.Drawing;
using System.Drawing.Drawing2D;

namespace BlueAmp.Views;

/// Central dark-theme palette, type scale and GDI+ helpers shared by every window.
///
/// Everything here is UI-thread only. Drawing helpers reuse one brush, one pen and a
/// small cache of rounded-rectangle paths, so painting a frame creates no GDI objects
/// and the process's handle count stays flat however long the popup animates.
internal static class Theme
{
    // ── Colour ────────────────────────────────────────────────────────────────
    // One accent. It is deliberately the fixed BlueAmp green rather than the Windows
    // accent colour: green also *means* "connected" here (it matches the tray icon),
    // and a user accent near red or amber would read as "error" or "connecting".
    public static readonly Color Accent      = FromHex("#22D46B");
    public static readonly Color AccentLight = FromHex("#8BF5B8");
    public static readonly Color OnAccent    = FromHex("#04210F");   // text on an accent fill
    public static readonly Color Error       = FromHex("#FF5C5C");
    public static readonly Color ErrorText   = FromHex("#FF9B9B");   // error copy on a tinted surface
    public static readonly Color Warn        = FromHex("#FFB020");

    // Text. Primary/Secondary/Muted are all readable on the surfaces below
    // (>= 4.5:1); Faint is for decoration only — separators, idle glyphs, tracks.
    public static readonly Color TextPrimary   = FromHex("#F2F3F5");
    public static readonly Color TextSecondary = FromHex("#B9BDC6");
    public static readonly Color TextMuted     = FromHex("#8E939D");
    public static readonly Color TextFaint     = FromHex("#565B65");

    public static readonly Color PopupBg   = FromHex("#1A1B1E");
    public static readonly Color WindowBg  = FromHex("#17181B");
    public static readonly Color Surface   = FromHex("#222327");
    public static readonly Color Surface2  = FromHex("#2A2C31");
    public static readonly Color Surface3  = FromHex("#34363C");
    public static readonly Color Stroke    = FromHex("#2F3137");   // hairlines and card outlines
    public static readonly Color StrokeHi  = FromHex("#3D4047");   // outlines on raised controls

    // ── Type scale (design pixels at 100%) ────────────────────────────────────
    public const float Caption = 11f;   // section labels, chips, timestamps
    public const float Small   = 12f;   // secondary lines, buttons, footer
    public const float Body    = 13f;   // default copy
    public const float Title   = 14f;   // row titles
    public const float Hero    = 20f;   // the popup's status line

    // ── Corner radii (design pixels) ──────────────────────────────────────────
    public const int RadiusWindow = 10;
    public const int RadiusCard   = 8;
    public const int RadiusCtl    = 6;

    private static readonly string TextFamily     = Pick("Segoe UI Variable Text", "Segoe UI");
    private static readonly string SemiboldFamily = Pick("Segoe UI Variable Text Semibold", "Segoe UI Semibold");
    private static readonly string DisplayFamily  = Pick("Segoe UI Variable Display Semibold", "Segoe UI Semibold");
    private static readonly string MonoFamily     = Pick("Cascadia Mono", "Consolas");

    public enum Face { Text, Semibold, Display, Mono }

    // Fonts are shared and live for the life of the app. They are sized in *pixels*
    // (design px × the window's scale) rather than points, so text tracks the same
    // scale factor as every rectangle around it on any monitor.
    private static readonly Dictionary<(int px, Face face), Font> FontCache = new();

    public static Font F(float designPx, Face face = Face.Text, float scale = 1f)
    {
        int px = Math.Max(6, (int)MathF.Round(designPx * scale));
        if (FontCache.TryGetValue((px, face), out var font)) return font;

        var (family, style) = face switch
        {
            Face.Semibold => (SemiboldFamily, SemiboldFamily == TextFamily ? FontStyle.Bold : FontStyle.Regular),
            Face.Display  => (DisplayFamily,  DisplayFamily  == TextFamily ? FontStyle.Bold : FontStyle.Regular),
            Face.Mono     => (MonoFamily, FontStyle.Regular),
            _             => (TextFamily, FontStyle.Regular)
        };
        // TextRenderer converts the size to points and back and rounds *up*, so an
        // exact pixel size can come out one pixel too tall at some DPIs (13 px at
        // 125% becomes 13.0000003 → 14). A hair under the integer always lands on it.
        return FontCache[(px, face)] = new Font(family, px - 0.02f, style, GraphicsUnit.Pixel);
    }

    // ── Colour maths ──────────────────────────────────────────────────────────

    public static Color FromHex(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 8) // AARRGGBB
            return Color.FromArgb(
                Convert.ToInt32(hex[..2], 16), Convert.ToInt32(hex.Substring(2, 2), 16),
                Convert.ToInt32(hex.Substring(4, 2), 16), Convert.ToInt32(hex.Substring(6, 2), 16));
        return Color.FromArgb(
            Convert.ToInt32(hex[..2], 16), Convert.ToInt32(hex.Substring(2, 2), 16), Convert.ToInt32(hex.Substring(4, 2), 16));
    }

    /// Linear blend from a (t = 0) to b (t = 1). Returns an opaque colour, which is
    /// what GDI text needs — "translucent" text is pre-blended against its backdrop.
    public static Color Mix(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (int)MathF.Round(a.R + (b.R - a.R) * t),
            (int)MathF.Round(a.G + (b.G - a.G) * t),
            (int)MathF.Round(a.B + (b.B - a.B) * t));
    }

    /// `color` laid over `backdrop` at the given opacity.
    public static Color Tint(Color backdrop, Color color, float opacity) => Mix(backdrop, color, opacity);

    // ── Shared drawing objects ────────────────────────────────────────────────

    private static readonly SolidBrush SharedBrush = new(Color.Black);
    private static readonly Pen SharedPen = new(Color.Black);
    private static readonly Pen SharedRoundPen = new(Color.Black) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

    /// The shared brush, set to `color`. Use it immediately; the next call recolours it.
    public static SolidBrush Fill(Color color)
    {
        SharedBrush.Color = color;
        return SharedBrush;
    }

    /// The shared pen, set to `color` and `width`. Use it immediately.
    public static Pen Line(Color color, float width = 1f, bool round = false)
    {
        var pen = round ? SharedRoundPen : SharedPen;
        pen.Color = color;
        pen.Width = width;
        return pen;
    }

    // Rounded-rectangle outlines are cached at the origin by size and translated into
    // place, so the same button or card shape is built once, not once per frame.
    private static readonly Dictionary<(int w, int h, int r), GraphicsPath> PathCache = new();
    private const int MaxCachedPaths = 96;

    private static GraphicsPath CachedRounded(float w, float h, float radius)
    {
        // Quarter-pixel precision is plenty and keeps animated sizes from flooding the cache.
        var key = ((int)MathF.Round(w * 4), (int)MathF.Round(h * 4), (int)MathF.Round(radius * 4));
        if (PathCache.TryGetValue(key, out var path)) return path;

        if (PathCache.Count >= MaxCachedPaths)
        {
            foreach (var p in PathCache.Values) p.Dispose();
            PathCache.Clear();
        }
        return PathCache[key] = RoundedRect(new RectangleF(0, 0, key.Item1 / 4f, key.Item2 / 4f), key.Item3 / 4f);
    }

    /// A new rounded-rectangle path (caller disposes). For window regions.
    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        radius = Math.Min(radius, Math.Min(r.Width, r.Height) / 2f);
        if (radius <= 0.01f) { path.AddRectangle(r); return path; }
        float d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillRounded(Graphics g, RectangleF r, float radius, Color color)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        var path = CachedRounded(r.Width, r.Height, radius);
        g.TranslateTransform(r.X, r.Y);
        g.FillPath(Fill(color), path);
        g.TranslateTransform(-r.X, -r.Y);
    }

    /// Outline drawn on the pixel grid: the rectangle is inset by half the pen width
    /// so a 1 px stroke is crisp instead of smeared across two rows.
    public static void StrokeRounded(Graphics g, RectangleF r, float radius, Color color, float thickness = 1f)
    {
        float half = thickness / 2f;
        r = new RectangleF(r.X + half, r.Y + half, r.Width - thickness, r.Height - thickness);
        if (r.Width <= 0 || r.Height <= 0) return;
        var path = CachedRounded(r.Width, r.Height, Math.Max(0, radius - half));
        g.TranslateTransform(r.X, r.Y);
        g.DrawPath(Line(color, thickness), path);
        g.TranslateTransform(-r.X, -r.Y);
    }

    // ── Easing ────────────────────────────────────────────────────────────────

    public static float EaseOut(float t)
    {
        t = 1f - Math.Clamp(t, 0f, 1f);
        return 1f - t * t * t;
    }

    /// Frame-rate independent approach: moves `current` toward `target` with the
    /// given time constant (seconds to cover ~63% of the gap).
    public static float Approach(float current, float target, float dt, float tau)
    {
        if (tau <= 0f) return target;
        return target + (current - target) * MathF.Exp(-dt / tau);
    }

    private static string Pick(params string[] names)
    {
        foreach (var name in names)
        {
            try { using var f = new Font(name, 9f); if (f.Name == name) return name; } catch { }
        }
        return "Segoe UI";
    }
}
