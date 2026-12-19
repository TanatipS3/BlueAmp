using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace BlueAmp.Views;

/// The handful of Win32 calls the windows need: DWM window attributes (rounded
/// corners, dark caption), the taskbar's position, and the "show animations" setting.
internal static class Native
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;   // Windows 10 before 20H1
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE     = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE    = 33;
    private const int DWMWA_BORDER_COLOR                = 34;
    private const int DWMWA_CAPTION_COLOR               = 35;
    private const int DWMWCP_ROUND                      = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// Rounded corners arrived with Windows 11 (build 22000).
    public static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    /// Asks DWM for real (anti-aliased, shadowed) rounded corners. False when the OS
    /// can't do it, in which case the caller falls back to a window Region.
    public static bool TryRoundCorners(IntPtr hwnd, Color border)
    {
        if (!IsWindows11) return false;
        try
        {
            int pref = DWMWCP_ROUND;
            if (DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int)) != 0) return false;
            int colorRef = ToColorRef(border);
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    /// Dark title bar, tinted to match the window content where the OS allows it.
    public static void UseDarkTitleBar(IntPtr hwnd, Color caption)
    {
        try
        {
            int on = 1;
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref on, sizeof(int));
            if (!IsWindows11) return;
            int colorRef = ToColorRef(caption);
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref colorRef, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    private static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    // ── Animations setting ────────────────────────────────────────────────────

    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint param, [MarshalAs(UnmanagedType.Bool)] out bool value, uint winIni);

    /// False when the user turned off "Animation effects" in Windows (or is on a
    /// remote session with effects disabled). Motion is then skipped entirely.
    public static bool AnimationsEnabled()
    {
        if (!SystemInformation.UIEffectsEnabled) return false;
        return !SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, out bool enabled, 0) || enabled;
    }

    // ── Taskbar ───────────────────────────────────────────────────────────────

    public enum Edge { Left = 0, Top = 1, Right = 2, Bottom = 3 }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    private const uint ABM_GETTASKBARPOS = 5;

    [DllImport("shell32.dll")]
    private static extern IntPtr SHAppBarMessage(uint message, ref APPBARDATA data);

    /// Where the taskbar (and so the tray) is. False if the shell doesn't answer —
    /// e.g. Explorer is restarting.
    public static bool TryGetTaskbar(out Rectangle bounds, out Edge edge)
    {
        bounds = Rectangle.Empty;
        edge = Edge.Bottom;
        try
        {
            var data = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
            if (SHAppBarMessage(ABM_GETTASKBARPOS, ref data) == IntPtr.Zero) return false;
            bounds = Rectangle.FromLTRB(data.rc.Left, data.rc.Top, data.rc.Right, data.rc.Bottom);
            if (bounds.Width <= 0 || bounds.Height <= 0 || data.uEdge > 3) return false;
            edge = (Edge)data.uEdge;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    /// The rectangle a tray popup may occupy and the taskbar edge it should hug.
    /// Pure, so the placement rules can be unit-tested without a shell.
    public static Rectangle PopupArea(Rectangle workingArea, Rectangle taskbar, Edge edge)
    {
        // An auto-hidden taskbar leaves the working area untouched; keep clear of the
        // strip it slides into so the popup never ends up underneath it.
        var area = workingArea;
        if (taskbar.IsEmpty || !taskbar.IntersectsWith(area)) return area;
        return edge switch
        {
            Edge.Top    => Rectangle.FromLTRB(area.Left, Math.Max(area.Top, taskbar.Bottom), area.Right, area.Bottom),
            Edge.Left   => Rectangle.FromLTRB(Math.Max(area.Left, taskbar.Right), area.Top, area.Right, area.Bottom),
            Edge.Right  => Rectangle.FromLTRB(area.Left, area.Top, Math.Min(area.Right, taskbar.Left), area.Bottom),
            _           => Rectangle.FromLTRB(area.Left, area.Top, area.Right, Math.Min(area.Bottom, taskbar.Top))
        };
    }

    /// Taskbar edge worked out from how the working area is inset — the fallback
    /// when the shell can't be asked directly.
    public static Edge InferEdge(Rectangle screenBounds, Rectangle workingArea)
    {
        if (workingArea.Top > screenBounds.Top) return Edge.Top;
        if (workingArea.Left > screenBounds.Left) return Edge.Left;
        if (workingArea.Right < screenBounds.Right) return Edge.Right;
        return Edge.Bottom;
    }

    /// Top-left corner for a popup of `size`, anchored to the tray corner of `area`.
    /// The anchored corner is the one that stays put when the popup changes height.
    public static Point AnchorPopup(Rectangle area, Edge edge, Size size, int margin)
    {
        int x = edge == Edge.Left ? area.Left + margin : area.Right - margin - size.Width;
        int y = edge == Edge.Top  ? area.Top + margin  : area.Bottom - margin - size.Height;
        // Never let a tall popup start above/left of the usable area.
        x = Math.Max(area.Left, Math.Min(x, area.Right - size.Width));
        y = Math.Max(area.Top, y);
        return new Point(x, y);
    }

    // ── Misc ──────────────────────────────────────────────────────────────────

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    public static bool IsLeftButtonDown() => (GetAsyncKeyState(0x01) & 0x8000) != 0;

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point pt, uint flags);

    /// Effective DPI of the monitor containing `pt`, or 0 if it can't be read.
    public static int DpiAt(Point pt)
    {
        try
        {
            var monitor = MonitorFromPoint(pt, 2 /* MONITOR_DEFAULTTONEAREST */);
            return GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpi, out _) == 0 ? (int)dpi : 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return 0; }
    }
}
