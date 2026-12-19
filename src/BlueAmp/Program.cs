using System.Windows.Forms;
using BlueAmp.Views;

namespace BlueAmp;

internal static class Program
{
    // A debug build is its own "app": it can run next to the installed BlueAmp, so
    // working on the code doesn't mean quitting the copy that is playing your music.
    // (The installer's AppMutex setting must match the release name.)
#if DEBUG
    internal const string InstanceName = "BlueAmp_SingleInstance_Debug";
#else
    internal const string InstanceName = "BlueAmp_SingleInstance";
#endif

    [STAThread]
    private static void Main()
    {
        // Single-instance guard — an extra launch asks the running BlueAmp to open
        // its popup (so "nothing happened" becomes "there it is"), then exits.
        using var mutex = new Mutex(true, InstanceName, out bool createdNew);
        if (!createdNew)
        {
            MessageWindow.SignalRunningInstance();
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var ctx = new TrayApplicationContext();
        Application.Run(ctx);

        GC.KeepAlive(mutex);
    }
}
