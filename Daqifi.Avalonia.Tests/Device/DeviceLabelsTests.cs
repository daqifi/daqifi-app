using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Device.WiFiDevice;
using System.Net;
using Xunit;
using DeviceType = Daqifi.Core.Device.DeviceType;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Pins the short device name the Live Graph legend and the Device Logs picker show (issue #776):
/// the friendly name, otherwise the device type and the last four characters of the hex serial.
/// </summary>
public class DeviceLabelsTests
{
    /// <summary>The bench Nq1's stored decimal serial; its display form is 7E2815916200E898.</summary>
    private const string BenchSerial = "9090539562006014104";

    [Theory]
    [InlineData("Bench Nq1", "Nyquist 1", BenchSerial, "Bench Nq1")]
    [InlineData("12345", "Nyquist 1", BenchSerial, "12345")]
    [InlineData(null, "Nyquist 1", BenchSerial, "Nyquist 1 E898")]
    [InlineData("  ", "Nq1", BenchSerial, "Nq1 E898")]
    [InlineData(null, null, BenchSerial, "Device E898")]
    [InlineData(null, " ", BenchSerial, "Device E898")]
    [InlineData(null, "Nyquist 1", null, "Nyquist 1")]
    [InlineData(null, "Nyquist 1", "AB", "Nyquist 1 AB")]
    [InlineData(null, null, null, "")]
    public void The_label_is_the_friendly_name_else_the_type_and_the_serial_tail(
        string? friendlyName, string? typeName, string? serial, string expected) =>
        Assert.Equal(expected, DeviceLabels.Compose(friendlyName, typeName, serial));

    [Theory]
    [InlineData(DeviceType.Nyquist1, "Nyquist 1")]
    [InlineData(DeviceType.Nyquist2, "Nyquist 2")]
    [InlineData(DeviceType.Nyquist3, "Nyquist 3")]
    [InlineData(DeviceType.Unknown, null)]
    public void A_recognized_type_has_a_family_name(DeviceType type, string? expected) =>
        Assert.Equal(expected, DeviceLabels.TypeName(type));

    [Fact]
    public void A_device_with_a_friendly_name_is_labelled_by_it_and_its_connection()
    {
        var device = new SerialStreamingDevice("COM9") { DeviceSerialNo = BenchSerial, FriendlyName = "Bench Nq1" };

        Assert.Equal("Bench Nq1", DeviceLabels.For(device));
        Assert.Equal("Bench Nq1 · USB", DeviceLabels.WithConnection(device));
    }

    [Fact]
    public void A_wifi_device_says_wifi()
    {
        var device = new DaqifiStreamingDevice(IPAddress.Parse("192.168.1.50"), 9760, "Nq1")
        {
            DeviceSerialNo = BenchSerial
        };

        Assert.EndsWith("E898 · WiFi", DeviceLabels.WithConnection(device));
    }

    /// <summary>
    /// A device that has reported nothing yet still gets a name: its port or IP address, through
    /// <see cref="IStreamingDevice.DeviceDisplayName"/>, never an empty row.
    /// </summary>
    [Fact]
    public void A_device_with_nothing_reported_falls_back_to_its_display_name()
    {
        var device = new DaqifiStreamingDevice(IPAddress.Parse("192.168.1.50"), 9760, "Nq1");

        Assert.Equal(device.DeviceDisplayName, DeviceLabels.For(device));
        Assert.False(string.IsNullOrWhiteSpace(DeviceLabels.For(device)));
    }
}
