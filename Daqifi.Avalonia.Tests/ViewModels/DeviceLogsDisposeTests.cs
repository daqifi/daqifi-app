using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.ViewModels;
using Xunit;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #833: a Device Logs pane subscribed to the process-wide <c>ConnectionManager</c> and never
/// let go. A pane that was gone still selected each new device and listed its SD card. In the test
/// run, that made a count of SD listings depend on which tests ran before.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DeviceLogsDisposeTests : IDisposable
{
    private readonly List<IStreamingDevice> _registered = [];
    private readonly List<DeviceLogsViewModel> _panes = [];

    public void Dispose()
    {
        foreach (var pane in _panes)
        {
            pane.Dispose();
        }

        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// The issue's test. A live pane beside the disposed one is the control: it shows that this
    /// connect does start a listing, so the disposed pane's zero is not a test that cannot fail.
    /// </summary>
    [Fact]
    public async Task A_disposed_pane_does_not_list_a_USB_device_that_connects()
    {
        var disposed = OpenPane();
        var live = OpenPane();
        disposed.Dispose();

        var device = new RecordingStreamingDevice("AAAA0001");
        Register(device);
        Assert.NotNull(live.InitialRefreshTask);
        await live.InitialRefreshTask!;

        Assert.Same(device, live.SelectedDevice);
        Assert.Equal(1, device.SdCardListings);
        Assert.Null(disposed.SelectedDevice);
        Assert.Empty(disposed.ConnectedDevices);
        Assert.Null(disposed.InitialRefreshTask);
    }

    /// <summary>
    /// The selected device outlives the pane too. After <c>Dispose</c>, its connectivity change does
    /// not reach the pane.
    /// </summary>
    [Fact]
    public async Task A_disposed_pane_ignores_its_selected_device()
    {
        var device = new RecordingStreamingDevice("AAAA0001");
        Register(device);
        var pane = OpenPane();
        Assert.Same(device, pane.SelectedDevice);
        await pane.InitialRefreshTask!;

        var raised = new List<string?>();
        pane.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        pane.Dispose();

        device.IsConnected = false;
        device.Announce(nameof(IStreamingDevice.IsConnected));

        Assert.DoesNotContain(nameof(DeviceLogsViewModel.CanAccessSdCard), raised);
    }

    /// <summary>
    /// The app runs a device update later, on the UI thread. A pane disposed between the event and
    /// that run must not select the new device or list it (review of #834).
    /// </summary>
    [Fact]
    public void A_queued_device_update_does_nothing_after_dispose()
    {
        var ui = new TestUiThread();
        var pane = OpenPane(ui);

        var device = new RecordingStreamingDevice("AAAA0001");
        Register(device);
        Assert.Equal(1, ui.PostedCount);
        pane.Dispose();
        ui.RunPosted();

        Assert.Null(pane.SelectedDevice);
        Assert.Null(pane.InitialRefreshTask);
        Assert.Equal(0, device.SdCardListings);
    }

    /// <summary>
    /// A device that connects on another thread must not wait for the pane, because the UI thread can
    /// be busy or can wait for that connect. The pane then shows the devices of the time when it
    /// updates, not those of the event.
    /// </summary>
    [Fact]
    public void A_connect_on_another_thread_does_not_wait_for_the_pane()
    {
        var ui = new TestUiThread();
        var pane = OpenPane(ui);
        var gone = new RecordingStreamingDevice("AAAA0001");
        var stays = new RecordingStreamingDevice("BBBB0002");

        Register(gone);
        Register(stays);
        ConnectionManager.Instance.UnregisterConnectedDevice(gone);
        Assert.Empty(pane.ConnectedDevices);

        ui.RunPosted();
        Assert.Same(stays, Assert.Single(pane.ConnectedDevices));
        Assert.Same(stays, pane.SelectedDevice);
        Assert.Equal(0, gone.SdCardListings);
    }

    /// <summary>The same for a queued SD-activity event from the selected device.</summary>
    [Fact]
    public async Task A_queued_device_event_does_not_list_the_card_after_dispose()
    {
        var device = new RecordingStreamingDevice("AAAA0001");
        Register(device);
        var ui = new TestUiThread();
        var pane = OpenPane(ui);
        await pane.InitialRefreshTask!;
        var before = device.SdCardListings;

        device.Announce(nameof(IStreamingDevice.IsLoggingToSdCard));
        Assert.Equal(1, ui.PostedCount);
        pane.Dispose();
        ui.RunPosted();

        Assert.Null(pane.StaleRefreshTask);
        Assert.Equal(before, device.SdCardListings);
    }

    /// <summary>
    /// A queued event from the device the user moved away from must not mark the new device's list
    /// stale and list it again (review of #834).
    /// </summary>
    [Fact]
    public async Task A_queued_event_from_the_previous_device_does_not_list_the_new_one()
    {
        var a = new RecordingStreamingDevice("AAAA0001");
        var b = new RecordingStreamingDevice("BBBB0002");
        Register(a);
        Register(b);
        var ui = new TestUiThread();
        var pane = OpenPane(ui);
        Assert.Same(a, pane.SelectedDevice);
        await pane.InitialRefreshTask!;

        a.Announce(nameof(IStreamingDevice.IsLoggingToSdCard));
        Assert.Equal(1, ui.PostedCount);
        pane.SelectedDevice = b;
        await pane.InitialRefreshTask!;
        var before = b.SdCardListings;
        ui.RunPosted();

        Assert.Null(pane.StaleRefreshTask);
        Assert.Equal(before, b.SdCardListings);
    }

    private DeviceLogsViewModel OpenPane(UiThread? uiThread = null)
    {
        var vm = new DeviceLogsViewModel(new RecordingAppLogger(), null);
        if (uiThread is not null) { vm.UiThread = uiThread; }
        _panes.Add(vm);
        vm.SetViewVisible(true);
        return vm;
    }

    private void Register(IStreamingDevice device)
    {
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
    }
}
