using System.Windows.Forms;
using BlueAmp.Views;

namespace BlueAmp;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Single-instance guard — an extra launch asks the running BlueAmp to open
        // its popup (so "nothing happened" becomes "there it is"), then exits.
        using var mutex = new Mutex(true, "BlueAmp_SingleInstance", out bool createdNew);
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
