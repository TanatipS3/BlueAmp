using BlueAmp.Models;
using BlueAmp.Services;
using Xunit;

namespace BlueAmp.Tests;

public class AudioConnectionServiceTests
{
    private static readonly BluetoothDeviceInfo Phone  = ConnectionHarness.Device("Phone");
    private static readonly BluetoothDeviceInfo Tablet = ConnectionHarness.Device("Tablet");

    // ── Automatic reconnect ──────────────────────────────────────────────────

    [Fact]
    public void Reconnect_keeps_retrying_through_every_kind_of_failure_and_reports_one_final_error()
    {
        var h = new ConnectionHarness(0, 0, 0, 0);
        h.Factory.ThenSucceed()   // the original connection
                 .ThenNull()      // retry 1: Windows can't create a connection
                 .ThenThrow()     // retry 2: exception
                 .ThenRefuse()    // retry 3: Windows says no
                 .ThenNull();     // retry 4
        h.Service.ConnectAsync(Phone);

        h.Live.Drop();

        Assert.Equal(5, h.Factory.Calls);   // all four retries ran — it did not give up after one
        Assert.Equal(
            [DeviceConnectionState.Connecting, DeviceConnectionState.Connected,
             DeviceConnectionState.Connecting, DeviceConnectionState.Error],
            h.States.Select(s => s.State));
        Assert.Equal(1, h.ErrorStates);
        Assert.Equal(1, h.ErrorLogEntries);
        Assert.Contains("after 4 attempts", h.States[^1].Error);
        Assert.Equal(4, h.Diag.Entries.Count(e =>
            e.Level == DiagnosticLevel.Warning && e.Message.StartsWith("Reconnect attempt failed")));
        Assert.Null(h.Service.ActiveDevice);
        Assert.Null(h.Service.PendingDevice);
        Assert.False(h.Service.IsReconnecting);
        Assert.Equal(
            [ConnectionNotice.Connected, ConnectionNotice.DroppedReconnecting, ConnectionNotice.ReconnectFailed],
            h.Notices.Select(n => n.Notice));
    }

    [Fact]
    public void Reconnect_stops_at_the_first_attempt_that_succeeds()
    {
        var h = new ConnectionHarness(0, 0, 0, 0);
        h.Factory.ThenSucceed().ThenNull().ThenSucceed();
        h.Service.ConnectAsync(Phone);

        h.Live.Drop();

        Assert.Equal(3, h.Factory.Calls);   // original + one failure + the success; nothing after
        Assert.Equal(DeviceConnectionState.Connected, h.LastState);
        Assert.Same(Phone, h.Service.ActiveDevice);
        Assert.Null(h.Service.PendingDevice);
        Assert.False(h.Service.IsReconnecting);
        Assert.Equal(0, h.ErrorStates);
        Assert.Equal(0, h.ErrorLogEntries);
        Assert.Equal(ConnectionNotice.Reconnected, h.Notices[^1].Notice);
    }

    [Fact]
    public void The_device_being_reconnected_is_exposed_for_the_whole_schedule_including_the_waits()
    {
        var h = new ConnectionHarness(1500, 4000);
        h.Factory.ThenSucceed().ThenNull().ThenNull();
        h.Service.ConnectAsync(Phone);

        h.Live.Drop();

        Assert.True(h.Service.IsReconnecting);
        Assert.Same(Phone, h.Service.PendingDevice);        // waiting before attempt 1
        Assert.Null(h.Service.ActiveDevice);                // the dropped connection is not "active"
        Assert.Equal(DeviceConnectionState.Connecting, h.LastState);

        h.Delays.ReleaseNext();                             // attempt 1 fails
        Assert.Same(Phone, h.Service.PendingDevice);        // waiting before attempt 2
        Assert.Equal(DeviceConnectionState.Connecting, h.LastState);
        Assert.Equal(0, h.ErrorStates);

        h.Delays.ReleaseNext();                             // attempt 2 fails — schedule exhausted
        Assert.Null(h.Service.PendingDevice);
        Assert.Equal(DeviceConnectionState.Error, h.LastState);
        Assert.Equal([1500, 4000], h.Delays.Requested);
    }

    [Fact]
    public void A_drop_with_auto_reconnect_off_is_an_error_and_nothing_retries()
    {
        var h = new ConnectionHarness(0, 0);
        h.Service.AutoReconnect = false;
        h.Service.ConnectAsync(Phone);

        h.Live.Drop();

        Assert.Equal(1, h.Factory.Calls);
        Assert.Equal(DeviceConnectionState.Error, h.LastState);
        Assert.Null(h.Service.ActiveDevice);
        Assert.Equal(ConnectionNotice.Dropped, h.Notices[^1].Notice);
    }

    // ── A manual connect always wins ─────────────────────────────────────────

    [Fact]
    public void A_manual_connect_cancels_the_retry_schedule()
    {
        var h = new ConnectionHarness(1500, 4000);
        h.Service.ConnectAsync(Phone);
        h.Live.Drop();
        Assert.True(h.Service.IsReconnecting);

        h.Service.ConnectAsync(Tablet);

        Assert.False(h.Service.IsReconnecting);
        Assert.Same(Tablet, h.Service.ActiveDevice);
        Assert.Equal(0, h.Delays.PendingCount);             // the wait was cancelled, not left running
        Assert.False(h.Delays.ReleaseNext());
        Assert.Equal([Phone.Id, Tablet.Id], h.Factory.Requests);   // the phone was never retried
        Assert.Equal(DeviceConnectionState.Connected, h.LastState);
    }

    [Fact]
    public void A_manual_connect_replaces_a_reconnect_attempt_that_is_in_flight()
    {
        var h = new ConnectionHarness(0, 0);
        h.Factory.ThenSucceed().Then(() => FakeConnection.Hanging(out _));
        h.Service.ConnectAsync(Phone);
        h.Live.Drop();                                      // retry 1 is now stuck opening
        Assert.True(h.Service.IsReconnecting);

        h.Service.ConnectAsync(Tablet);

        Assert.Same(Tablet, h.Service.ActiveDevice);
        Assert.False(h.Service.IsReconnecting);
        Assert.Equal(3, h.Factory.Calls);                   // no further phone retries
        Assert.Equal(DeviceConnectionState.Connected, h.LastState);
        Assert.Equal(0, h.ErrorStates);
    }

    [Fact]
    public void A_drop_of_the_old_connection_during_a_manual_switch_does_not_steal_the_connection_back()
    {
        var h = new ConnectionHarness(1500, 4000);
        TaskCompletionSource<PlaybackOpenResult> tabletOpen = null!;
        h.Factory.ThenSucceed().Then(() => FakeConnection.Hanging(out tabletOpen));
        h.Service.ConnectAsync(Phone);
        var phoneLink = h.Live;

        var switching = h.Service.ConnectAsync(Tablet);     // in flight
        phoneLink.Drop();                                   // the phone walks away meanwhile

        Assert.False(h.Service.IsReconnecting);             // no retry schedule for the phone
        Assert.Equal(0, h.Delays.PendingCount);
        Assert.Same(Tablet, h.Service.PendingDevice);
        Assert.Null(h.Service.ActiveDevice);
        Assert.Equal(DeviceConnectionState.Connecting, h.LastState);

        FakeConnection.CompleteOpen(tabletOpen);

        Assert.Equal(ConnectResult.Connected, ConnectionHarness.Done(switching));
        Assert.Same(Tablet, h.Service.ActiveDevice);
        Assert.Equal([Phone.Id, Tablet.Id], h.Factory.Requests);
        Assert.Equal(0, h.ErrorStates);
    }

    [Fact]
    public void A_failed_switch_leaves_the_old_connection_playing()
    {
        var h = new ConnectionHarness(0);
        h.Factory.ThenSucceed().ThenNull();
        h.Service.ConnectAsync(Phone);

        var result = ConnectionHarness.Done(h.Service.ConnectAsync(Tablet));

        Assert.Equal(ConnectResult.Failed, result);
        Assert.Same(Phone, h.Service.ActiveDevice);
        Assert.True(h.Service.IsConnected);
        Assert.Equal(DeviceConnectionState.Connected, h.LastState);
        Assert.Null(h.Service.PendingDevice);
    }

    [Fact]
    public void A_manual_connect_that_fails_reports_the_error_and_clears_the_active_device()
    {
        foreach (var failure in new Func<FakeFactory, FakeFactory>[] { f => f.ThenNull(), f => f.ThenThrow(), f => f.ThenRefuse() })
        {
            var h = new ConnectionHarness(0);
            failure(h.Factory);

            var result = ConnectionHarness.Done(h.Service.ConnectAsync(Phone));

            Assert.Equal(ConnectResult.Failed, result);
            Assert.Equal(DeviceConnectionState.Error, h.LastState);
            Assert.Null(h.Service.ActiveDevice);
            Assert.Null(h.Service.PendingDevice);
            Assert.Equal(1, h.ErrorLogEntries);
            Assert.Equal(ConnectionNotice.ConnectFailed, h.Notices[^1].Notice);
            Assert.False(string.IsNullOrEmpty(h.Notices[^1].Reason));
        }
    }

    // ── Cancel ───────────────────────────────────────────────────────────────

    [Fact]
    public void Cancel_during_the_wait_between_retries_ends_in_available()
    {
        var h = new ConnectionHarness(1500, 4000);
        h.Factory.ThenSucceed().ThenNull();
        h.Service.ConnectAsync(Phone);
        h.Live.Drop();
        h.Delays.ReleaseNext();                             // attempt 1 fails; now waiting for attempt 2
        Assert.Equal(DeviceConnectionState.Connecting, h.LastState);

        h.Service.Cancel();

        Assert.Equal(DeviceConnectionState.Available, h.LastState);
        Assert.Null(h.Service.PendingDevice);
        Assert.Null(h.Service.ActiveDevice);
        Assert.False(h.Service.IsReconnecting);
        Assert.False(h.Delays.ReleaseNext());               // the wait is gone
        Assert.Equal(2, h.Factory.Calls);                   // and no attempt follows
        Assert.Equal(DeviceConnectionState.Available, h.LastState);
        Assert.Equal(0, h.ErrorStates);
    }

    [Fact]
    public void Cancel_during_a_reconnect_attempt_ends_in_available()
    {
        var h = new ConnectionHarness(0, 0);
        h.Factory.ThenSucceed().Then(() => FakeConnection.Hanging(out _));
        h.Service.ConnectAsync(Phone);
        h.Live.Drop();

        h.Service.Cancel();

        Assert.Equal(DeviceConnectionState.Available, h.LastState);
        Assert.Null(h.Service.PendingDevice);
        Assert.False(h.Service.IsReconnecting);
        Assert.Equal(2, h.Factory.Calls);
        Assert.True(h.Factory.Created[^1].Disposed);        // the half-open attempt was released
    }

    [Fact]
    public void Cancelling_a_switch_keeps_the_device_that_was_already_connected()
    {
        var h = new ConnectionHarness(0);
        h.Factory.ThenSucceed().Then(() => FakeConnection.Hanging(out _));
        h.Service.ConnectAsync(Phone);
        var switching = h.Service.ConnectAsync(Tablet);

        h.Service.Cancel();

        Assert.Equal(ConnectResult.Cancelled, ConnectionHarness.Done(switching));
        Assert.Equal(DeviceConnectionState.Connected, h.LastState);
        Assert.Same(Phone, h.Service.ActiveDevice);
        Assert.Null(h.Service.PendingDevice);
    }

    [Fact]
    public void Cancel_with_nothing_in_progress_changes_nothing()
    {
        var h = new ConnectionHarness(0);
        h.Service.ConnectAsync(Phone);
        int before = h.States.Count;

        h.Service.Cancel();

        Assert.Equal(before, h.States.Count);
        Assert.Same(Phone, h.Service.ActiveDevice);
        Assert.False(h.Service.UserDisconnected);
    }

    // ── Sleep / wake ─────────────────────────────────────────────────────────

    [Fact]
    public void Disconnect_then_wake_does_not_reconnect()
    {
        var h = new ConnectionHarness(0);
        h.Service.ConnectAsync(Phone);
        h.Service.Disconnect();
        Assert.True(h.Service.UserDisconnected);

        h.Service.OnSuspending();
        h.Service.OnResumed();

        Assert.Null(h.Service.TakeWakeReconnectTarget());
    }

    [Fact]
    public void Disconnect_pressed_after_the_sleep_snapshot_still_blocks_wake_reconnect()
    {
        var h = new ConnectionHarness(0);
        h.Service.ConnectAsync(Phone);
        h.Service.OnSuspending();     // connected at this moment…
        h.Service.Disconnect();       // …but the user's last word was "disconnect"

        h.Service.OnResumed();

        Assert.Null(h.Service.TakeWakeReconnectTarget());
    }

    [Fact]
    public void Wake_reconnects_the_device_that_was_connected_at_sleep_and_died_meanwhile()
    {
        var h = new ConnectionHarness(0);
        h.Service.AutoReconnect = false;   // otherwise the drop handler reconnects by itself
        h.Service.ConnectAsync(Phone);

        h.Service.OnSuspending();
        h.Live.Drop();
        h.Service.OnResumed();

        Assert.Same(Phone, h.Service.TakeWakeReconnectTarget());
        Assert.Null(h.Service.TakeWakeReconnectTarget());   // answers once per sleep
    }

    [Fact]
    public void Wake_does_nothing_when_the_connection_survived_sleep()
    {
        var h = new ConnectionHarness(0);
        h.Service.ConnectAsync(Phone);

        h.Service.OnSuspending();
        h.Service.OnResumed();

        Assert.Null(h.Service.TakeWakeReconnectTarget());
        Assert.Same(Phone, h.Service.ActiveDevice);
    }

    [Fact]
    public void Wake_does_nothing_when_no_device_was_connected_at_sleep()
    {
        var h = new ConnectionHarness(0);
        h.Factory.ThenNull();
        h.Service.ConnectAsync(Phone);   // failed before sleep — never connected

        h.Service.OnSuspending();
        h.Service.OnResumed();

        Assert.Null(h.Service.TakeWakeReconnectTarget());
    }

    [Fact]
    public void Wake_does_nothing_while_the_drop_handler_is_already_reconnecting()
    {
        var h = new ConnectionHarness(1500);
        h.Service.ConnectAsync(Phone);

        h.Service.OnSuspending();
        h.Live.Drop();                // auto-reconnect is on: the retry schedule starts
        h.Service.OnResumed();

        Assert.Null(h.Service.TakeWakeReconnectTarget());
        Assert.True(h.Service.IsReconnecting);
    }

    [Fact]
    public void A_connection_found_dead_just_before_an_unannounced_wake_is_reconnected()
    {
        var h = new ConnectionHarness(0);
        h.Service.AutoReconnect = false;
        h.Service.ConnectAsync(Phone);

        h.Live.Drop();                // no sleep message arrived (Modern Standby)
        h.Clock += 2_000;
        h.Service.OnResumed();

        Assert.Same(Phone, h.Service.TakeWakeReconnectTarget());
    }

    [Fact]
    public void A_drop_long_before_wake_is_not_blamed_on_sleep()
    {
        var h = new ConnectionHarness(0);
        h.Service.AutoReconnect = false;
        h.Service.ConnectAsync(Phone);

        h.Live.Drop();
        h.Clock += 3_600_000;         // an hour later
        h.Service.OnResumed();

        Assert.Null(h.Service.TakeWakeReconnectTarget());
    }

    [Fact]
    public void Wake_reconnect_is_refused_while_a_manual_connect_is_in_flight()
    {
        var h = new ConnectionHarness(1500);
        h.Factory.Then(() => FakeConnection.Hanging(out _));
        h.Service.ConnectAsync(Tablet);

        h.Service.ReconnectAsync(Phone);

        Assert.False(h.Service.IsReconnecting);
        Assert.Same(Tablet, h.Service.PendingDevice);
        Assert.Equal(1, h.Factory.Calls);
    }

    [Fact]
    public void A_successful_connect_clears_the_user_disconnected_flag()
    {
        var h = new ConnectionHarness(0);
        h.Service.ConnectAsync(Phone);
        h.Service.Disconnect();

        h.Service.ConnectAsync(Phone);

        Assert.False(h.Service.UserDisconnected);
    }

    // ── Housekeeping ─────────────────────────────────────────────────────────

    [Fact]
    public void Switching_devices_releases_the_old_connection()
    {
        var h = new ConnectionHarness(0);
        h.Service.ConnectAsync(Phone);
        var phoneLink = h.Live;

        h.Service.ConnectAsync(Tablet);

        Assert.True(phoneLink.Disposed);
        Assert.Same(Tablet, h.Service.ActiveDevice);
    }

    [Fact]
    public void Dispose_stops_everything_and_reports_nothing_more()
    {
        var h = new ConnectionHarness(1500);
        h.Service.ConnectAsync(Phone);
        var link = h.Live;
        link.Drop();
        int before = h.States.Count;

        h.Service.Dispose();
        h.Service.Dispose();          // idempotent

        Assert.False(h.Service.IsReconnecting);
        Assert.Equal(0, h.Delays.PendingCount);
        Assert.Equal(before, h.States.Count);
    }
}
