using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using BlueAmp.Views;
using Xunit;

namespace BlueAmp.Tests.Rendering;

/// Opt-in (BLUEAMP_LIVE_SMOKE=1): registers the real global shortcut on the app's
/// hidden window and presses Ctrl+Alt+B through the operating system. Nothing is
/// attached to the window, so the press connects or disconnects nothing — it only
/// proves Windows routes the shortcut to BlueAmp while another program has focus.
[Collection("WinForms windows")]
public class LiveShortcutTest
{
    [Fact]
    public void Pressing_ctrl_alt_b_anywhere_reaches_the_hidden_window()
    {
        if (Environment.GetEnvironmentVariable("BLUEAMP_LIVE_SMOKE") != "1") return;

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var window = new MessageWindow();
                int presses = 0;
                window.HotkeyPressed += () => presses++;

                Assert.True(window.RegisterToggleHotkey(),
                    "Ctrl+Alt+B could not be registered: another program owns it, or AltGr+B types a character on this layout.");
                try
                {
                    Press(VK_CONTROL, down: true);
                    Press(VK_MENU, down: true);
                    Press(VK_B, down: true);
                    Press(VK_B, down: false);
                    Press(VK_MENU, down: false);
                    Press(VK_CONTROL, down: false);

                    var clock = Stopwatch.StartNew();
                    while (presses == 0 && clock.ElapsedMilliseconds < 2000)
                    {
                        Application.DoEvents();
                        Thread.Sleep(10);
                    }
                    Assert.Equal(1, presses);
                }
                finally { window.UnregisterToggleHotkey(); }
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private const byte VK_CONTROL = 0x11, VK_MENU = 0x12, VK_B = 0x42;
    private const uint KEYEVENTF_KEYUP = 0x2;

    private static void Press(byte key, bool down) =>
        keybd_event(key, 0, down ? 0 : KEYEVENTF_KEYUP, UIntPtr.Zero);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
}
