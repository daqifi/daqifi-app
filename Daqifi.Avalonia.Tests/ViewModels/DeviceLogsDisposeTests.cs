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

    private DeviceLogsViewModel OpenPane()
    {
        var vm = new DeviceLogsViewModel(new RecordingAppLogger(), null, update => update());
        _panes.Add(vm);
        return vm;
    }

    private void Register(IStreamingDevice device)
    {
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
    }
}
