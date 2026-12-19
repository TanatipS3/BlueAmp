using BlueAmp.Services;
using Xunit;

namespace BlueAmp.Tests;

/// Drives the device-list bookkeeping directly; the DeviceWatcher itself is never started.
public class BluetoothServiceTests
{
    private static BluetoothService NewService() => new(new DiagnosticService { VerboseEnabled = true });

    [Fact]
    public void A_restarted_watcher_removes_devices_that_vanished_and_keeps_the_same_objects_for_the_rest()
    {
        var bt = NewService();
        bt.HandleAdded("a", "Phone");
        bt.HandleAdded("b", "Tablet");
        bt.HandleEnumerationCompleted();
        var phone = bt.Devices[0];
        var removed = new List<string>();
        bt.DeviceRemoved += removed.Add;

        bt.HandleWatcherRestarting();
        bt.HandleAdded("a", "Phone");          // re-reported
        bt.HandleAdded("c", "Laptop");         // new since the restart
        bt.HandleEnumerationCompleted();       // "b" was not re-reported

        Assert.Equal(["a", "c"], bt.Devices.Select(d => d.Id));
        Assert.Same(phone, bt.Devices[0]);
        Assert.Equal(["b"], removed);
    }

    [Fact]
    public void Enumeration_completed_is_announced_once_not_again_after_a_restart()
    {
        var bt = NewService();
        int announced = 0;
        bt.EnumerationCompleted += () => announced++;

        bt.HandleEnumerationCompleted();
        bt.HandleWatcherRestarting();
        bt.HandleEnumerationCompleted();

        Assert.Equal(1, announced);
    }

    [Fact]
    public void Without_a_restart_enumeration_completed_removes_nothing()
    {
        var bt = NewService();
        bt.HandleAdded("a", "Phone");

        bt.HandleEnumerationCompleted();

        Assert.Single(bt.Devices);
    }

    [Fact]
    public void A_rename_updates_the_existing_device_and_notifies()
    {
        var bt = NewService();
        bt.HandleAdded("a", "Phone");
        var phone = bt.Devices[0];
        var changed = new List<string?>();
        phone.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        bt.HandleRenamed("a", "Work phone");

        Assert.Same(phone, bt.Devices[0]);
        Assert.Equal("Work phone", phone.Name);
        Assert.Equal(["Name"], changed);
    }

    [Fact]
    public void A_device_renamed_while_the_watcher_was_down_gets_its_new_name_on_restart()
    {
        var bt = NewService();
        bt.HandleAdded("a", "Phone");

        bt.HandleWatcherRestarting();
        bt.HandleAdded("a", "Work phone");
        bt.HandleEnumerationCompleted();

        Assert.Equal("Work phone", Assert.Single(bt.Devices).Name);
    }

    [Fact]
    public void Removing_an_unknown_device_is_ignored()
    {
        var bt = NewService();
        int removed = 0;
        bt.DeviceRemoved += _ => removed++;

        bt.HandleRemoved("nope");

        Assert.Equal(0, removed);
    }
}
