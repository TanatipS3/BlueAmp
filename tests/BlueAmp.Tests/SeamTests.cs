using BlueAmp.Models;
using BlueAmp.Services;
using BlueAmp.ViewModels;
using Xunit;

namespace BlueAmp.Tests;

/// Behaviour where the device list, the connection service and the popup's
/// view-model meet.
public class SeamTests
{
    private sealed class Rig
    {
        public ConnectionHarness H { get; } = new(0, 0);
        public BluetoothService Bluetooth { get; }
        public TrayPopupViewModel Vm { get; }
        public BluetoothDeviceInfo Phone => Bluetooth.Devices.First(d => d.Id == "id-phone");
        public BluetoothDeviceInfo Tablet => Bluetooth.Devices.First(d => d.Id == "id-tablet");

        public Rig()
        {
            Bluetooth = new BluetoothService(H.Diag);
            Bluetooth.HandleAdded("id-phone", "Phone");
            Bluetooth.HandleAdded("id-tablet", "Tablet");
            Vm = new TrayPopupViewModel(Bluetooth, H.Service, new AudioMeterService());
        }
    }

    [Fact]
    public void A_phone_that_leaves_and_comes_back_is_the_same_object_so_it_still_counts_as_connected()
    {
        var r = new Rig();
        var phone = r.Phone;
        r.Vm.ConnectCommand.Execute(phone);

        r.Bluetooth.HandleRemoved("id-phone");
        r.Bluetooth.HandleAdded("id-phone", "Phone");

        Assert.Same(phone, r.Phone);
        Assert.Same(r.Vm.ConnectedDevice, r.Phone);
        Assert.Equal(DeviceConnectionState.Connected, r.Phone.State);
        Assert.Single(r.Bluetooth.Devices, d => d.Id == "id-phone");
    }

    [Fact]
    public void A_failed_switch_keeps_the_old_phone_playing_and_marks_the_failed_row()
    {
        var r = new Rig();
        r.H.Factory.ThenSucceed().ThenRefuse();
        r.Vm.ConnectCommand.Execute(r.Phone);

        r.Vm.ConnectCommand.Execute(r.Tablet);

        Assert.Equal(DeviceConnectionState.Connected, r.Vm.OverallState);
        Assert.Same(r.Phone, r.Vm.ConnectedDevice);
        Assert.Equal(DeviceConnectionState.Error, r.Tablet.State);
        Assert.False(string.IsNullOrEmpty(r.Tablet.ErrorMessage));
        Assert.Contains(r.H.Diag.Entries, e => e.Level == DiagnosticLevel.Error && e.Message.Contains("Tablet"));
    }

    [Fact]
    public void An_old_failure_on_another_row_is_cleared_by_the_next_state_change()
    {
        var r = new Rig();
        r.H.Factory.ThenSucceed().ThenRefuse();
        r.Vm.ConnectCommand.Execute(r.Phone);
        r.Vm.ConnectCommand.Execute(r.Tablet);
        Assert.Equal(DeviceConnectionState.Error, r.Tablet.State);

        r.Vm.DisconnectCommand.Execute(null);

        Assert.All(r.Vm.Devices, d => Assert.Equal(DeviceConnectionState.Available, d.State));
    }

    [Fact]
    public void Picking_another_device_while_one_is_connecting_replaces_that_attempt()
    {
        var r = new Rig();
        r.H.Factory.Then(() => FakeConnection.Hanging(out _)).ThenSucceed();
        r.Vm.ConnectCommand.Execute(r.Phone);
        Assert.Equal(DeviceConnectionState.Connecting, r.Phone.State);

        r.Vm.ConnectCommand.Execute(r.Tablet);

        Assert.Equal(DeviceConnectionState.Connected, r.Vm.OverallState);
        Assert.Same(r.Tablet, r.Vm.ConnectedDevice);
        Assert.Equal(DeviceConnectionState.Available, r.Phone.State);
    }
}
