using System.Windows.Forms;

namespace BlueAmp.Helpers;

/// Marshals work onto the WinForms UI thread — the replacement for WPF's
/// App.Current.Dispatcher. Backed by a hidden control whose handle lives on the
/// UI thread. Initialize() must be called once, on the UI thread, at startup.
internal static class Ui
{
    private static Control? _marshal;
    private static int _uiThreadId;

    public static void Initialize(Control marshal)
    {
        _marshal = marshal;
        _uiThreadId = Environment.CurrentManagedThreadId;
    }

    // Once the marshal window is gone (app exit) InvokeRequired reports false on
    // every thread; work from a background thread must then be dropped, not run
    // inline where it would touch UI-thread-only state.
    private static bool MustDrop(Control m) =>
        (m.IsDisposed || !m.IsHandleCreated) && Environment.CurrentManagedThreadId != _uiThreadId;

    /// Fire-and-forget marshal (≈ Dispatcher.InvokeAsync). Runs inline if already
    /// on the UI thread or before init.
    public static void Post(Action action)
    {
        var m = _marshal;
        if (m is not null && MustDrop(m)) return;
        if (m is null || !m.InvokeRequired) { action(); return; }
        try { m.BeginInvoke(action); } catch { /* handle gone during shutdown */ }
    }

    /// Blocking marshal (≈ Dispatcher.Invoke). Runs inline if already on the UI thread.
    public static void Send(Action action)
    {
        var m = _marshal;
        if (m is not null && MustDrop(m)) return;
        if (m is null || !m.InvokeRequired) { action(); return; }
        try { m.Invoke(action); } catch { /* handle gone during shutdown */ }
    }
}
