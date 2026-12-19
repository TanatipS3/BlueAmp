using System.Drawing;
using System.Reflection;
using BlueAmp.Models;
using BlueAmp.Services;
using BlueAmp.ViewModels;
using BlueAmp.Views;
using Xunit;

namespace BlueAmp.Tests.Rendering;

/// Drives the real popup through the real view-model and connection service (with
/// a fake Bluetooth link). The popup is never shown: it is laid out and painted
/// off-screen, so this runs everywhere, unlike the opt-in render harness.
[Collection("WinForms windows")]
public class PopupSeamTests
{
    [Fact]
    public void Popup_follows_connect_drop_reconnect_and_failure_through_the_real_view_model()
    {
        RunSta(() =>
        {
            var h = new ConnectionHarness(1500, 4000);   // retries wait until released
            var bluetooth = new BluetoothService(h.Diag);
            bluetooth.HandleAdded("id-phone", "Phone");
            bluetooth.HandleAdded("id-tablet", "Tablet");
            var phone = bluetooth.Devices[0];
            var tablet = bluetooth.Devices[1];
            var vm = new TrayPopupViewModel(bluetooth, h.Service, new AudioMeterService());
            using var popup = new PopupForm(vm, h.Diag);

            // Nothing connected: no hero device, both phones listed.
            Settle(popup);
            Assert.Null(Hero(popup));
            Assert.Equal([phone, tablet], Rows(popup));

            // Connected: the phone owns the hero and leaves the list.
            h.Factory.ThenSucceed().ThenNull().ThenNull();
            vm.ConnectCommand.Execute(phone);
            Settle(popup);
            Assert.Same(phone, Hero(popup));
            Assert.Equal([tablet], Rows(popup));

            // Dropped, automatic reconnect waiting: the hero still names the phone
            // (as "Connecting"), rather than a nameless "Reaching your phone…".
            h.Live.Drop();
            Settle(popup);
            Assert.Equal(DeviceConnectionState.Connecting, vm.OverallState);
            Assert.Same(phone, Hero(popup));
            Assert.Equal(DeviceConnectionState.Connecting, phone.State);

            // Both retries fail: one error, shown on the phone's row.
            h.Delays.ReleaseNext();
            h.Delays.ReleaseNext();
            Settle(popup);
            Assert.Equal(DeviceConnectionState.Error, vm.OverallState);
            Assert.Equal(DeviceConnectionState.Error, phone.State);
            Assert.False(string.IsNullOrEmpty(vm.ErrorMessage));

            // Hidden the whole time: the frame timer must never have been left running.
            Assert.False(IsAnimating(popup));
        });
    }

    /// Lays the popup out for the current state and paints it once, so a paint path
    /// that throws for some state fails the test.
    private static void Settle(PopupForm popup)
    {
        popup.SnapForRender();
        using var bmp = new Bitmap(Math.Max(1, popup.Width), Math.Max(1, popup.Height));
        popup.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size));
    }

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static BluetoothDeviceInfo? Hero(PopupForm popup) =>
        (BluetoothDeviceInfo?)typeof(PopupForm).GetField("_heroDevice", Private)!.GetValue(popup);

    private static List<BluetoothDeviceInfo> Rows(PopupForm popup) =>
        (List<BluetoothDeviceInfo>)typeof(PopupForm).GetField("_rows", Private)!.GetValue(popup)!;

    private static bool IsAnimating(PopupForm popup) =>
        (bool)typeof(CanvasForm).GetProperty("IsAnimating", Private)!.GetValue(popup)!;

    // WinForms needs a single-threaded apartment; xUnit's workers are MTA.
    private static void RunSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
