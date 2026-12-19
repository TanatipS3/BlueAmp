using BlueAmp.Models;
using BlueAmp.Services;
using BlueAmp.ViewModels;
using Xunit;

namespace BlueAmp.Tests;

public class TrayPopupViewModelTests
{
    private sealed class Rig
    {
        public ConnectionHarness H { get; }
        public BluetoothService Bluetooth { get; }
        public TrayPopupViewModel Vm { get; }
        public BluetoothDeviceInfo Phone { get; }
        public BluetoothDeviceInfo Tablet { get; }
        public DateTime Clock { get; set; } = new(2026, 12, 19, 9, 0, 0);

        public Rig(params int[] reconnectDelaysMs)
        {
            H = new ConnectionHarness(reconnectDelaysMs);
            Bluetooth = new BluetoothService(H.Diag);      // never started: no real watcher
            Bluetooth.HandleAdded("id-phone", "Phone");
            Bluetooth.HandleAdded("id-tablet", "Tablet");
            Phone = Bluetooth.Devices[0];
            Tablet = Bluetooth.Devices[1];
            Vm = new TrayPopupViewModel(Bluetooth, H.Service, new AudioMeterService()) { Now = () => Clock };
        }
    }

    [Fact]
    public void During_automatic_reconnect_the_device_row_shows_connecting_not_a_stale_connected()
    {
        var r = new Rig(1500, 4000);
        r.Vm.ConnectCommand.Execute(r.Phone);
        Assert.Equal(DeviceConnectionState.Connected, r.Phone.State);

        r.H.Live.Drop();

        Assert.Equal(DeviceConnectionState.Connecting, r.Vm.OverallState);
        Assert.Equal(DeviceConnectionState.Connecting, r.Phone.State);   // spinner + Cancel on this row
        Assert.Null(r.Vm.ConnectedDevice);
        Assert.Equal(DeviceConnectionState.Available, r.Tablet.State);
    }

    [Fact]
    public void Cancel_during_the_retry_wait_leaves_every_row_available()
    {
        var r = new Rig(1500, 4000);
        r.H.Factory.ThenSucceed().ThenNull();
        r.Vm.ConnectCommand.Execute(r.Phone);
        r.H.Live.Drop();
        r.H.Delays.ReleaseNext();     // attempt 1 fails; waiting for attempt 2

        r.Vm.CancelCommand.Execute(null);

        Assert.Equal(DeviceConnectionState.Available, r.Vm.OverallState);
        Assert.All(r.Vm.Devices, d => Assert.Equal(DeviceConnectionState.Available, d.State));
        Assert.Null(r.Vm.ConnectedDevice);
        Assert.Null(r.Vm.ErrorMessage);
    }

    [Fact]
    public void When_every_retry_fails_the_row_shows_the_error_once()
    {
        var r = new Rig(0, 0);
        r.H.Factory.ThenSucceed().ThenNull().ThenThrow();
        var overallStates = new List<DeviceConnectionState>();
        r.Vm.TrayIconStateChanged += overallStates.Add;
        r.Vm.ConnectCommand.Execute(r.Phone);

        r.H.Live.Drop();

        Assert.Equal(DeviceConnectionState.Error, r.Vm.OverallState);
        Assert.Equal(DeviceConnectionState.Error, r.Phone.State);
        Assert.Contains("after 2 attempts", r.Vm.ErrorMessage);
        Assert.Single(overallStates, s => s == DeviceConnectionState.Error);   // never flashed Error between attempts
    }

    [Fact]
    public void Picking_another_device_during_automatic_reconnect_takes_over()
    {
        var r = new Rig(1500, 4000);
        r.Vm.ConnectCommand.Execute(r.Phone);
        r.H.Live.Drop();

        r.Vm.ConnectCommand.Execute(r.Tablet);

        Assert.Same(r.Tablet, r.Vm.ConnectedDevice);
        Assert.Equal(DeviceConnectionState.Connected, r.Tablet.State);
        Assert.Equal(DeviceConnectionState.Available, r.Phone.State);
        Assert.False(r.H.Service.IsReconnecting);
    }

    [Fact]
    public void A_drop_during_a_manual_switch_clears_the_old_row_and_keeps_the_new_one_connecting()
    {
        var r = new Rig(1500);
        TaskCompletionSource<PlaybackOpenResult> tabletOpen = null!;
        r.H.Factory.ThenSucceed().Then(() => FakeConnection.Hanging(out tabletOpen));
        r.Vm.ConnectCommand.Execute(r.Phone);
        var phoneLink = r.H.Live;
        r.Vm.ConnectCommand.Execute(r.Tablet);
        Assert.Equal(DeviceConnectionState.Connected, r.Phone.State);    // still playing while switching

        phoneLink.Drop();

        Assert.Equal(DeviceConnectionState.Available, r.Phone.State);
        Assert.Equal(DeviceConnectionState.Connecting, r.Tablet.State);

        FakeConnection.CompleteOpen(tabletOpen);

        Assert.Same(r.Tablet, r.Vm.ConnectedDevice);
        Assert.Equal(DeviceConnectionState.Available, r.Phone.State);
    }

    // ── Session facts ────────────────────────────────────────────────────────

    [Fact]
    public void Session_summary_reports_connection_time_and_automatic_reconnects()
    {
        var r = new Rig(0);
        Assert.Equal("Not connected", r.Vm.SessionSummaryText);

        r.Vm.ConnectCommand.Execute(r.Phone);
        Assert.Equal(r.Clock, r.Vm.ConnectedSince);
        Assert.Equal("Connected for less than a minute", r.Vm.SessionSummaryText);

        r.Clock += TimeSpan.FromMinutes(72);
        Assert.Equal("Connected for 1h 12m", r.Vm.SessionSummaryText);

        r.H.Live.Drop();              // reconnects immediately (delay 0)
        Assert.Equal(1, r.Vm.ReconnectCount);
        Assert.Equal(r.Clock, r.Vm.LastDropAt);
        Assert.Equal(r.Clock, r.Vm.ConnectedSince);   // a new connection: the clock restarts

        r.H.Live.Drop();
        r.Clock += TimeSpan.FromMinutes(5);
        Assert.Equal("Connected for 5m · 2 reconnects", r.Vm.SessionSummaryText);

        r.Vm.DisconnectCommand.Execute(null);
        Assert.Null(r.Vm.ConnectedSince);
        Assert.Equal($"Not connected · 2 reconnects · last drop {r.Vm.LastDropAt:HH:mm}", r.Vm.SessionSummaryText);
    }

    [Fact]
    public void Session_facts_raise_property_changed()
    {
        var r = new Rig(0);
        var changed = new List<string?>();
        r.Vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        r.Vm.ConnectCommand.Execute(r.Phone);
        r.H.Live.Drop();

        Assert.Contains(nameof(TrayPopupViewModel.ConnectedSince), changed);
        Assert.Contains(nameof(TrayPopupViewModel.LastDropAt), changed);
        Assert.Contains(nameof(TrayPopupViewModel.ReconnectCount), changed);
        Assert.Contains(nameof(TrayPopupViewModel.SessionSummaryText), changed);
    }

    [Fact]
    public void A_manual_connect_is_not_counted_as_a_reconnect()
    {
        var r = new Rig(0);
        r.Vm.ConnectCommand.Execute(r.Phone);
        r.Vm.DisconnectCommand.Execute(null);
        r.Vm.ConnectCommand.Execute(r.Phone);

        Assert.Equal(0, r.Vm.ReconnectCount);
        Assert.Null(r.Vm.LastDropAt);
    }

    [Theory]
    [InlineData(20, "less than a minute")]
    [InlineData(60 * 12, "12m")]
    [InlineData(3600 + 60 * 12, "1h 12m")]
    [InlineData(86400 * 2 + 3600 * 3, "2d 3h")]
    public void Durations_are_formatted_compactly(int seconds, string expected) =>
        Assert.Equal(expected, TrayPopupViewModel.FormatDuration(TimeSpan.FromSeconds(seconds)));

    // ── Toggle (hotkey / tray middle-click) ──────────────────────────────────

    [Fact]
    public void Toggle_connects_to_the_last_device_then_disconnects_it()
    {
        var r = new Rig(0);

        Assert.Equal(TrayPopupViewModel.ToggleOutcome.Connecting, r.Vm.ToggleConnection("id-tablet"));
        Assert.Same(r.Tablet, r.Vm.ConnectedDevice);

        Assert.Equal(TrayPopupViewModel.ToggleOutcome.Disconnected, r.Vm.ToggleConnection("id-tablet"));
        Assert.Null(r.Vm.ConnectedDevice);
        Assert.Equal(DeviceConnectionState.Available, r.Vm.OverallState);
    }

    [Fact]
    public void Toggle_does_nothing_when_the_last_device_is_unknown_or_not_in_the_list()
    {
        var r = new Rig(0);

        Assert.Equal(TrayPopupViewModel.ToggleOutcome.NoDevice, r.Vm.ToggleConnection(null));
        Assert.Equal(TrayPopupViewModel.ToggleOutcome.NoDevice, r.Vm.ToggleConnection("id-gone"));
        Assert.Equal(0, r.H.Factory.Calls);
    }

    [Fact]
    public void Toggle_while_reconnecting_cancels_it()
    {
        var r = new Rig(1500);
        r.Vm.ConnectCommand.Execute(r.Phone);
        r.H.Live.Drop();

        Assert.Equal(TrayPopupViewModel.ToggleOutcome.Cancelled, r.Vm.ToggleConnection("id-phone"));
        Assert.Equal(DeviceConnectionState.Available, r.Vm.OverallState);
        Assert.Equal(DeviceConnectionState.Available, r.Phone.State);
    }
}
