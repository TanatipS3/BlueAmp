using BlueAmp.Helpers;
using BlueAmp.Services;
using Xunit;

namespace BlueAmp.Tests;

public class NotificationTextTests
{
    [Theory]
    [InlineData(true, false, true)]     // enabled, popup closed → show
    [InlineData(true, true, false)]     // the user is looking at the popup → never
    [InlineData(false, false, false)]   // turned off in Settings → never
    [InlineData(false, true, false)]
    public void Balloons_show_only_when_enabled_and_the_popup_is_closed(bool enabled, bool popupVisible, bool expected) =>
        Assert.Equal(expected, NotificationText.ShouldShow(enabled, popupVisible));

    [Fact]
    public void Each_notice_names_the_device()
    {
        Assert.Equal("Connected to Pixel 8.", NotificationText.For(ConnectionNotice.Connected, "Pixel 8", null).Text);
        Assert.Equal("Reconnected to Pixel 8.", NotificationText.For(ConnectionNotice.Reconnected, "Pixel 8", null).Text);
        Assert.Equal("Lost the connection to Pixel 8. Reconnecting…",
            NotificationText.For(ConnectionNotice.DroppedReconnecting, "Pixel 8", null).Text);
        Assert.Equal("Lost the connection to Pixel 8.", NotificationText.For(ConnectionNotice.Dropped, "Pixel 8", null).Text);
    }

    [Fact]
    public void Failures_carry_the_translated_reason_and_are_marked_as_problems()
    {
        var failed = NotificationText.For(ConnectionNotice.ConnectFailed, "Pixel 8", "The phone isn't reachable.");
        Assert.Equal("Couldn't connect to Pixel 8", failed.Title);
        Assert.Equal("The phone isn't reachable.", failed.Text);
        Assert.True(failed.IsProblem);

        var gaveUp = NotificationText.For(ConnectionNotice.ReconnectFailed, "Pixel 8", "Couldn't reconnect to Pixel 8 after 4 attempts.");
        Assert.Contains("after 4 attempts", gaveUp.Text);
        Assert.True(gaveUp.IsProblem);

        Assert.False(NotificationText.For(ConnectionNotice.Connected, "Pixel 8", null).IsProblem);
    }

    [Fact]
    public void A_user_initiated_disconnect_produces_no_notice_at_all()
    {
        var h = new ConnectionHarness(0);
        h.Service.ConnectAsync(ConnectionHarness.Device("Phone"));
        h.Notices.Clear();

        h.Service.Disconnect();

        Assert.Empty(h.Notices);
    }
}
