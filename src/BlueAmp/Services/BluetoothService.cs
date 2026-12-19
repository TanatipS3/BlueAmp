using System.Collections.ObjectModel;
using BlueAmp.Helpers;
using BlueAmp.Models;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace BlueAmp.Services;

public class BluetoothService : IDisposable
{
    private const int RestartDelayMs = 3000;
    private const string NameProperty = "System.ItemNameDisplay";

    private DeviceWatcher? _watcher;
    private readonly DiagnosticService _diag;
    private volatile bool _stopping;

    // UI-thread state. While a restarted watcher is re-reporting devices, this
    // collects the ids it mentions; anything left out has vanished meanwhile.
    private HashSet<string>? _seenSinceRestart;
    private bool _initialEnumerationDone;

    /// Only ever touched on the UI thread.
    public ObservableCollection<BluetoothDeviceInfo> Devices { get; } = [];

    public event Action<BluetoothDeviceInfo>? DeviceAdded;
    public event Action<string>? DeviceRemoved;

    /// Raised on the UI thread once the initial device list is complete. Raised
    /// once: a watcher restart reconciles the list quietly instead.
    public event Action? EnumerationCompleted;

    public BluetoothService(DiagnosticService diag) => _diag = diag;

    public void Start()
    {
        _stopping = false;
        string selector = AudioPlaybackConnection.GetDeviceSelector();

        _watcher = DeviceInformation.CreateWatcher(selector);
        _watcher.Added   += OnDeviceAdded;
        _watcher.Removed += OnDeviceRemoved;
        _watcher.Updated += OnDeviceUpdated;   // must be subscribed for Removed to be delivered
        // Posted so it runs after the (also posted) device additions that preceded it.
        _watcher.EnumerationCompleted += (_, _) => Ui.Post(HandleEnumerationCompleted);
        _watcher.Stopped += OnWatcherStopped;

        _watcher.Start();
        _diag.Info("Scanning for Bluetooth audio devices…", tags: ["System"]);
    }

    public void Stop()
    {
        _stopping = true;
        if (_watcher?.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
            _watcher.Stop();
    }

    /// The watcher can stop on its own (Windows aborts it when the Bluetooth stack
    /// restarts). Without this the device list would simply go stale until the app
    /// was restarted, so start it again after a short pause.
    private void OnWatcherStopped(DeviceWatcher sender, object args)
    {
        if (_stopping) return;
        _diag.Warn("Bluetooth device watcher stopped — restarting", tags: ["System"]);

        Task.Delay(RestartDelayMs).ContinueWith(_ =>
        {
            if (_stopping) return;
            try
            {
                if (sender.Status is DeviceWatcherStatus.Stopped or DeviceWatcherStatus.Aborted)
                {
                    // Posted before Start(), so it runs ahead of the re-reported devices.
                    Ui.Post(HandleWatcherRestarting);
                    sender.Start();
                }
            }
            catch (Exception ex)
            {
                _diag.Error("Could not restart the Bluetooth device watcher", ex.Message, "System");
            }
        });
    }

    // ── Watcher callbacks (Windows' threads) — post, never Send: the watcher's
    //    thread must not wait on the UI thread. ─────────────────────────────────

    private void OnDeviceAdded(DeviceWatcher _, DeviceInformation info)
    {
        string id = info.Id, name = info.Name;
        Ui.Post(() => HandleAdded(id, name));
    }

    private void OnDeviceRemoved(DeviceWatcher _, DeviceInformationUpdate update)
    {
        string id = update.Id;
        Ui.Post(() => HandleRemoved(id));
    }

    private void OnDeviceUpdated(DeviceWatcher _, DeviceInformationUpdate update)
    {
        // Only a rename matters here; every other property change is ignored
        // without bothering the UI thread.
        if (!update.Properties.TryGetValue(NameProperty, out var value)) return;
        if (value is not string name || name.Length == 0) return;

        string id = update.Id;
        Ui.Post(() => HandleRenamed(id, name));
    }

    // ── Device list changes (UI thread) ───────────────────────────────────────

    // Devices that were removed, kept so a returning phone gets its old object back.
    // Bounded by how many phones are paired with this PC.
    private readonly Dictionary<string, BluetoothDeviceInfo> _removed = new();

    internal void HandleAdded(string id, string name)
    {
        _seenSinceRestart?.Add(id);

        // A restarted watcher re-reports every device; keep the existing entry
        // (the view-model may be holding it as the connected device).
        if (Devices.Any(d => d.Id == id))
        {
            HandleRenamed(id, name);   // it may have been renamed while the watcher was down
            return;
        }

        // A phone that left and came back (the Bluetooth radio re-enumerates over
        // sleep) must be the same object: the connection service and view-model may
        // still hold it as the connected, pending or wake-reconnect device.
        if (_removed.Remove(id, out var device))
        {
            if (name.Length > 0) device.Name = name;
        }
        else
        {
            device = new BluetoothDeviceInfo { Id = id, Name = name };
        }
        Devices.Add(device);
        DeviceAdded?.Invoke(device);
        _diag.Info($"Found: {name}", tags: ["System"]);
    }

    internal void HandleRemoved(string id)
    {
        var existing = Devices.FirstOrDefault(d => d.Id == id);
        if (existing is null) return;

        Devices.Remove(existing);
        _removed[id] = existing;
        DeviceRemoved?.Invoke(id);
        // The name only: a device id contains the phone's Bluetooth address.
        _diag.Info($"Device removed: {existing.Name}", tags: ["System"]);
    }

    internal void HandleRenamed(string id, string name)
    {
        var existing = Devices.FirstOrDefault(d => d.Id == id);
        if (existing is null || existing.Name == name || name.Length == 0) return;

        _diag.Info($"Device renamed: {existing.Name} → {name}", tags: ["System"]);
        existing.Name = name;
    }

    internal void HandleWatcherRestarting() => _seenSinceRestart = [];

    internal void HandleEnumerationCompleted()
    {
        // After a restart: drop what the watcher did not report again. Devices that
        // are still there keep their existing objects.
        if (_seenSinceRestart is { } seen)
        {
            _seenSinceRestart = null;
            foreach (var gone in Devices.Where(d => !seen.Contains(d.Id)).ToList())
                HandleRemoved(gone.Id);
            _diag.Info($"Bluetooth device watcher restarted — {Devices.Count} device(s) present", tags: ["System"]);
        }

        if (_initialEnumerationDone) return;
        _initialEnumerationDone = true;
        EnumerationCompleted?.Invoke();
    }

    public void Dispose() => Stop();
}
