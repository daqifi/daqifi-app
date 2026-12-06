using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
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
        var queued = new Queue<Action>();
        var pane = OpenPane(queued.Enqueue);
        RunAll(queued);

        var device = new RecordingStreamingDevice("AAAA0001");
        Register(device);
        Assert.NotEmpty(queued);
        pane.Dispose();
        RunAll(queued);

        Assert.Null(pane.SelectedDevice);
        Assert.Null(pane.InitialRefreshTask);
        Assert.Equal(0, device.SdCardListings);
    }

    /// <summary>The same for a queued SD-activity event from the selected device.</summary>
    [Fact]
    public async Task A_queued_device_event_does_not_list_the_card_after_dispose()
    {
        var device = new RecordingStreamingDevice("AAAA0001");
        Register(device);
        var queued = new Queue<Action>();
        var pane = OpenPane(queued.Enqueue);
        RunAll(queued);
        await pane.InitialRefreshTask!;
        pane.SetViewVisible(true);
        var before = device.SdCardListings;

        device.Announce(nameof(IStreamingDevice.IsLoggingToSdCard));
        Assert.NotEmpty(queued);
        pane.Dispose();
        RunAll(queued);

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
        var queued = new Queue<Action>();
        var pane = OpenPane(queued.Enqueue);
        RunAll(queued);
        Assert.Same(a, pane.SelectedDevice);
        await pane.InitialRefreshTask!;
        pane.SetViewVisible(true);

        a.Announce(nameof(IStreamingDevice.IsLoggingToSdCard));
        Assert.NotEmpty(queued);
        pane.SelectedDevice = b;
        await pane.InitialRefreshTask!;
        var before = b.SdCardListings;
        RunAll(queued);

        Assert.Null(pane.StaleRefreshTask);
        Assert.Equal(before, b.SdCardListings);
    }

    private static void RunAll(Queue<Action> queued)
    {
        while (queued.TryDequeue(out var action))
        {
            action();
        }
    }

    private DeviceLogsViewModel OpenPane(Action<Action>? marshal = null)
    {
        var vm = new DeviceLogsViewModel(new RecordingAppLogger(), null, marshal ?? (update => update()));
        _panes.Add(vm);
        return vm;
    }

    private void Register(IStreamingDevice device)
    {
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
    }
}
