using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #816: the WiFi module notice names the board by the label the user sees everywhere else,
/// made from the hex form of the serial (#493). The notice still carries the stored decimal serial,
/// which is what de-duplication and the per-device pruning compare.
/// </summary>
/// <remarks>
/// The probe that calls <c>WifiFirmwareProbe.AddNotification</c> talks to a board, so these call the method
/// directly, as <c>ScaleResultsRejectedNoticeTests</c> does for its notice.
/// </remarks>
[Collection(AppHostCollection.Name)]
public class WifiModuleNoticeSerialTests
{
    private const string BenchDecimal = "9090539562006014104";
    private const string BenchLabel = "Nyquist 1 E898";

    private static DaqifiViewModel NewViewModel()
    {
        Daqifi.Desktop.App.InitializeMobile();
        return new DaqifiViewModel(new NullDialogService());
    }

    private static SerialStreamingDevice Board(string serial, string friendlyName = "") =>
        new("COM9") { DeviceSerialNo = serial, FriendlyName = friendlyName, DeviceType = Daqifi.Core.Device.DeviceType.Nyquist1 };

    [Fact]
    public void The_notice_names_the_board_by_its_label()
    {
        var viewModel = NewViewModel();

        viewModel.Firmware.WifiFirmwareProbe.AddNotification(Board(BenchDecimal), "Unknown");

        var notice = Assert.Single(viewModel.NotificationList);
        Assert.StartsWith($"{BenchLabel}: WiFi module firmware could not be read", notice.Message);
        Assert.DoesNotContain(BenchDecimal, notice.Message);
    }

    [Fact]
    public void The_notice_keeps_the_stored_serial_as_its_identity()
    {
        var viewModel = NewViewModel();

        viewModel.Firmware.WifiFirmwareProbe.AddNotification(Board(BenchDecimal), "Unknown");

        Assert.Equal(BenchDecimal, Assert.Single(viewModel.NotificationList).DeviceSerialNo);
    }

    [Fact]
    public void A_second_probe_of_the_same_board_is_still_one_notice()
    {
        var viewModel = NewViewModel();

        viewModel.Firmware.WifiFirmwareProbe.AddNotification(Board(BenchDecimal), "Unknown");
        viewModel.Firmware.WifiFirmwareProbe.AddNotification(Board(BenchDecimal), "19.5.4");

        var notice = Assert.Single(viewModel.NotificationList);
        Assert.StartsWith($"{BenchLabel}: WiFi module firmware is out of date (19.5.4)", notice.Message);
    }

    /// <summary>#816: a board that its owner named has that name here too, as on its tile.</summary>
    [Fact]
    public void A_board_with_a_friendly_name_is_named_by_it()
    {
        var viewModel = NewViewModel();

        viewModel.Firmware.WifiFirmwareProbe.AddNotification(Board("SN-0001", friendlyName: "Kiln rig"), "Unknown");

        Assert.StartsWith("Kiln rig: ", Assert.Single(viewModel.NotificationList).Message);
    }
}
