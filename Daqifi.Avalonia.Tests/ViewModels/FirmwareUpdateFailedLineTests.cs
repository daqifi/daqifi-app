using System.ComponentModel;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #1180: after a failed firmware update, the device drawer looked as it did before the
/// update. Only the failure dialog said that the update failed. The drawer now shows a line until
/// the next update starts, on the drawer of the device that the update ran on.
/// </summary>
/// <remarks>
/// The update paths set <see cref="FirmwareUpdateViewModel.HasErrorOccured"/> only on a genuine failure and
/// clear it when the next update starts; the firmware coordinator tests pin that. These tests pin
/// what the drawer line reads from it.
/// </remarks>
[Collection(AppHostCollection.Name)]
public class FirmwareUpdateFailedLineTests
{
    private static DaqifiViewModel AShell()
    {
        Daqifi.Desktop.App.InitializeMobile();
        return new DaqifiViewModel(new NullDialogService());
    }

    private static List<string> WatchTheLine(DaqifiViewModel shell)
    {
        var raised = new List<string>();
        ((INotifyPropertyChanged)shell.Firmware).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FirmwareUpdateViewModel.SelectedDeviceFirmwareUpdateFailed)) { raised.Add(e.PropertyName!); }
        };
        return raised;
    }

    [Fact]
    public void No_line_shows_before_an_update_failed()
    {
        var shell = AShell();
        shell.SelectedDevice = new RecordingStreamingDevice("SN-1180");

        Assert.False(shell.Firmware.SelectedDeviceFirmwareUpdateFailed);
    }

    [Fact]
    public void A_failure_shows_the_line_and_the_next_update_clears_it()
    {
        var shell = AShell();
        shell.SelectedDevice = new RecordingStreamingDevice("SN-1180");
        var raised = WatchTheLine(shell);

        shell.Firmware.HasErrorOccured = true;

        Assert.True(shell.Firmware.SelectedDeviceFirmwareUpdateFailed);
        Assert.NotEmpty(raised);

        raised.Clear();
        shell.Firmware.HasErrorOccured = false;   // what the next update does when it starts

        Assert.False(shell.Firmware.SelectedDeviceFirmwareUpdateFailed);
        Assert.NotEmpty(raised);
    }

    [Fact]
    public void The_line_shows_only_on_the_drawer_of_the_device_that_failed()
    {
        var shell = AShell();
        var failed = new RecordingStreamingDevice("SN-1180");
        shell.SelectedDevice = failed;
        shell.Firmware.HasErrorOccured = true;
        var raised = WatchTheLine(shell);

        shell.SelectedDevice = new RecordingStreamingDevice("SN-OTHER");

        Assert.False(shell.Firmware.SelectedDeviceFirmwareUpdateFailed);
        Assert.NotEmpty(raised);

        // The same board again, for example after it connected again as a new object.
        shell.SelectedDevice = new RecordingStreamingDevice("SN-1180");

        Assert.True(shell.Firmware.SelectedDeviceFirmwareUpdateFailed);
    }

    /// <summary>
    /// The update paths set the flag while <see cref="ConnectionManager.DeviceBeingUpdated"/> still
    /// holds the device, which is the device the failure belongs to.
    /// </summary>
    [Fact]
    public void The_failure_belongs_to_the_device_being_updated()
    {
        var shell = AShell();
        var updated = new RecordingStreamingDevice("SN-1180");
        shell.SelectedDevice = new RecordingStreamingDevice("SN-OTHER");

        ConnectionManager.Instance.DeviceBeingUpdated = updated;
        try
        {
            shell.Firmware.HasErrorOccured = true;
        }
        finally
        {
            ConnectionManager.Instance.DeviceBeingUpdated = null;
        }

        Assert.False(shell.Firmware.SelectedDeviceFirmwareUpdateFailed);
        shell.SelectedDevice = updated;
        Assert.True(shell.Firmware.SelectedDeviceFirmwareUpdateFailed);
    }
}
