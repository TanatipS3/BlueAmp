using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace BlueAmp.Views;

/// A hidden top-level window. It is the handle the Ui helper marshals onto, and it
/// receives the window messages the app reacts to — all event-driven, no threads:
/// WM_POWERBROADCAST (sleep/wake), WM_HOTKEY (the global shortcut), and the
/// "show yourself" broadcast a second launch sends.
/// (Must be a real top-level window — message-only windows don't get broadcasts.)
internal sealed class MessageWindow : Form
{
    private const int WM_POWERBROADCAST       = 0x0218;
    private const int WM_HOTKEY               = 0x0312;
    private const int PBT_APMSUSPEND          = 0x0004;
    private const int PBT_APMRESUMEAUTOMATIC  = 0x0012;
    private const int PBT_APMRESUMESUSPEND    = 0x0007;

    private const int  ToggleHotkeyId = 1;
    private const uint MOD_ALT      = 0x0001;
    private const uint MOD_CONTROL  = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;   // holding the keys down fires once
    private const uint VK_B         = 0x42;

    private const int ASFW_ANY = -1;

    // A named event a second launch sets to ask this instance to show itself. Not a
    // broadcast window message: this window is owned (ShowInTaskbar = false), and
    // Windows does not deliver HWND_BROADCAST posts to owned windows — found by
    // actually launching the app twice.
    private static readonly string ShowEventName = Program.InstanceName + "_Show";
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWait;

    private bool _hotkeyRegistered;

    /// Windows is about to sleep.
    public event Action? Suspending;
    public event Action? Resumed;
    /// Ctrl+Alt+B was pressed (only while the hotkey is registered).
    public event Action? HotkeyPressed;
    /// Another BlueAmp was launched and asked this one to show itself.
    public event Action? ShowRequested;

    public MessageWindow()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar   = false;
        StartPosition   = FormStartPosition.Manual;
        Location        = new Point(-32000, -32000);
        Size            = new Size(1, 1);
        _ = Handle; // force handle creation so it can marshal + receive broadcasts

        // Waits on the thread pool's shared wait thread: no thread of our own, and
        // nothing runs until a second launch sets the event.
        try
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) =>
            {
                try { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => ShowRequested?.Invoke()); }
                catch { /* window closing */ }
            }, null, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch { /* the name is taken by something else — second launches just exit */ }
    }

    /// Registers Ctrl+Alt+B. False when Windows refuses — usually because another
    /// program already owns the shortcut.
    public bool RegisterToggleHotkey()
    {
        if (_hotkeyRegistered) return true;
        // Ctrl+Alt is the same chord as AltGr. On keyboard layouts where AltGr+B
        // types a character, owning it would make that character untypeable.
        if (AltGrTypesCharacter(VK_B)) return false;
        _hotkeyRegistered = RegisterHotKey(Handle, ToggleHotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_B);
        return _hotkeyRegistered;
    }

    private static bool AltGrTypesCharacter(uint vk)
    {
        try
        {
            int count = GetKeyboardLayoutList(0, null);
            if (count <= 0) return false;
            var layouts = new IntPtr[count];
            count = GetKeyboardLayoutList(count, layouts);

            var keys = new byte[256];
            keys[0x11] = 0x80;   // VK_CONTROL
            keys[0x12] = 0x80;   // VK_MENU
            var buffer = new char[8];
            for (int i = 0; i < count; i++)
            {
                uint scan = MapVirtualKeyEx(vk, 0, layouts[i]);
                // Flag 4: don't disturb the keyboard's dead-key state.
                if (ToUnicodeEx(vk, scan, keys, buffer, buffer.Length, 4, layouts[i]) > 0) return true;
            }
        }
        catch { /* can't tell — register as usual */ }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int nBuff, [Out] IntPtr[]? lpList);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyEx(uint uCode, uint uMapType, IntPtr dwhkl);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint wVirtKey, uint wScanCode, byte[] lpKeyState,
        [Out] char[] pwszBuff, int cchBuff, uint wFlags, IntPtr dwhkl);

    public void UnregisterToggleHotkey()
    {
        if (!_hotkeyRegistered) return;
        _hotkeyRegistered = false;
        UnregisterHotKey(Handle, ToggleHotkeyId);
    }

    /// Called by a second launch: asks the BlueAmp that is already running to open
    /// its popup, by setting the named event the running instance waits on.
    public static void SignalRunningInstance()
    {
        // This process was just started by the user, so it may hand the right to
        // take the foreground to the running instance.
        AllowSetForegroundWindow(ASFW_ANY);
        try
        {
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var running))
                using (running) running.Set();
        }
        catch { /* nothing to signal */ }
    }

    // Never actually display this window.
    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(false);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_POWERBROADCAST)
        {
            int ev = m.WParam.ToInt32();
            if (ev == PBT_APMSUSPEND)
                Suspending?.Invoke();
            else if (ev == PBT_APMRESUMEAUTOMATIC || ev == PBT_APMRESUMESUSPEND)
                Resumed?.Invoke();
        }
        else if (m.Msg == WM_HOTKEY)
        {
            if (m.WParam.ToInt32() == ToggleHotkeyId)
                HotkeyPressed?.Invoke();
        }
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (IsHandleCreated) UnregisterToggleHotkey();
        if (disposing)
        {
            _showWait?.Unregister(null);
            _showWait = null;
            _showEvent?.Dispose();
            _showEvent = null;
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);


    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
}
