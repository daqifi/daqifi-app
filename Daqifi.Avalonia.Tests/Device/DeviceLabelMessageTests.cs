using Daqifi.Core.Device;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #816: the messages the user reads name a device by the label the Devices tile shows
/// (<see cref="DeviceLabels"/>), not by its full serial, its part number or its WiFi host name.
/// </summary>
public class DeviceLabelMessageTests
{
    private const string BenchSerial = "9090539562006014104"; // display form 7E2815916200E898

    /// <summary>
    /// A device that refuses a logging command is named in the dialog by its label. It was its
    /// 16-character serial (<c>DeviceDisplayName</c>).
    /// </summary>
    [Fact]
    public void A_refusal_names_the_device_by_its_label()
    {
        var device = new DroppableTestDevice(BenchSerial) { DeviceType = DeviceType.Nyquist1 };

        var start = LoggingFleet.Start([device], DeviceMode.StreamToApp, new RecordingAppLogger());

        var refusal = Assert.Single(start.Refusals);
        Assert.Equal("Nyquist 1 E898", refusal.DeviceName);
        Assert.StartsWith("Nyquist 1 E898: ", start.RefusalSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("7E2815916200E898", start.RefusalSummary, StringComparison.Ordinal);
    }

    /// <summary>
    /// A profile saved from a board that is not connected names that board as the profile list
    /// does (<see cref="ProfileDevice.DeviceLabel"/>), with the full serial after it. It was the
    /// stored part number or WiFi host name.
    /// </summary>
    [Theory]
    [InlineData("Nq1", "Nq1")]
    [InlineData("DAQiFi-95AC", "Nq1")]
    public void A_profile_for_a_missing_board_names_it_by_its_label(string storedName, string partName)
    {
        var pd = new ProfileDevice { DeviceName = storedName, DevicePartName = partName, DeviceSerialNo = BenchSerial };

        var message = ProfilesPaneViewModel.SavedDeviceNotConnectedMessage(pd);

        Assert.StartsWith(
            "This profile is for the device \"Nyquist 1 E898\" (serial number 7E2815916200E898), which is not connected.",
            message,
            StringComparison.Ordinal);
    }

    /// <summary>A profile that stored no name names the board by its serial or MAC address only, as before.</summary>
    [Fact]
    public void A_profile_with_no_stored_name_names_the_board_by_its_identifier()
    {
        var pd = new ProfileDevice { MacAddress = "00:11:22:33:44:55" };

        var message = ProfilesPaneViewModel.SavedDeviceNotConnectedMessage(pd);

        Assert.StartsWith(
            "This profile is for the device MAC address 00:11:22:33:44:55, which is not connected.",
            message,
            StringComparison.Ordinal);
    }
}
