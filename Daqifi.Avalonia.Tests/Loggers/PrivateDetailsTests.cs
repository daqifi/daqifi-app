using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device.SerialDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>What leaves the computer in an error report: no file, folder, address, serial number or device name.</summary>
public class PrivateDetailsTests
{
    [Theory]
    [InlineData("Export of session 0 to 'Y:\\customers\\Acme pump\\Scope run 1?.csv' failed.", "Export of session 0 to '<folder>/<file>.csv' failed.")]
    [InlineData("Access to the path '~/Jane's tests/run 7.xlsx' is denied.", "Access to the path '<folder>/<file>.xlsx' is denied.")]
    [InlineData("Could not find a part of the path '/Volumes/Lab drive/2026'.", "Could not find a part of the path '<folder>'.")]
    [InlineData("Access to the path '\\\\server\\share\\a.csv' is denied.", "Access to the path '<folder>/<file>.csv' is denied.")]
    [InlineData("Reading the profiles file failed: ~/DAQiFi/DAQifiProfilesConfiguration.xml", "Reading the profiles file failed: <folder>/DAQifiProfilesConfiguration.xml")]
    [InlineData("Could not read /mnt/usb/pump, trying again", "Could not read <folder>, trying again")]
    [InlineData("Export: could not put back the earlier content of 'Acme pump.csv'", "Export: could not put back the earlier content of '<file>.csv'")]
    [InlineData("Error importing log_20260115_103000.bin from device 9090500000000000001", "Error importing <file>.bin from device <serial>")]
    [InlineData("Device 7E2815916200E800 reported a background failure", "Device <serial> reported a background failure")]
    [InlineData("Device connected: Nq1 (S/N: 9090500000000000001) via usb", "Device connected: Nq1 (S/N: <serial>) via usb")]
    [InlineData("Device at 192.168.1.30:9760 did not respond", "Device at <address>:9760 did not respond")]
    [InlineData("No route to host [fe80::1c2b:3d4e%en0]:9760", "No route to host [<address>]:9760")]
    [InlineData("The board 00:1E:C0:33:8A:F4 is not the one", "The board <address> is not the one")]
    public void A_private_detail_goes_out_as_what_it_is(string text, string expected) =>
        Assert.Equal(expected, PrivateDetails.Remove(text));

    [Theory]
    [InlineData("Serial port 'COM5' is in use.")]
    [InlineData("Access to the port '/dev/ttyACM0' is denied.")]
    [InlineData("The device did not confirm 'SYSTem:ECHO -1'. The command was sent, so whether it was applied is unknown.")]
    [InlineData("SQLite Error 13: 'database or disk is full'.")]
    [InlineData("Could not load file or assembly 'Microsoft.EntityFrameworkCore, Version=10.0.16.0, Culture=neutral'")]
    [InlineData("Problem with connecting to DAQiFi Device at 127.0.0.1:9772")]
    [InlineData("Tapped Start streaming — 16 channel(s) at 1000 Hz, 0.12345678901234567 V, 5 m/s and/or nothing")]
    [InlineData("See https://github.com/daqifi/daqifi-app/releases for it")]
    [InlineData("Firmware 3.10.0, WiFi 19.7.7, 2026-12-20 12:14:26")]
    public void What_explains_a_failure_stays(string text) => Assert.Equal(text, PrivateDetails.Remove(text));

    [Fact]
    public void The_name_of_a_device_goes_out_whole_words_only()
    {
        PrivateDetails.Hide("Zqpump", "<device>");
        PrivateDetails.Hide("Zqpump north (2)", "<device>");
        PrivateDetails.Hide("a", "<device>");

        Assert.Equal(
            "Connection lost: <device>. <device> and Zqpumps stay a word.",
            PrivateDetails.Remove("Connection lost: Zqpump north (2). zqpump and Zqpumps stay a word."));
    }

    /// <summary>The connected device gives its name and serial number; neither leaves the computer after that.</summary>
    [Fact]
    public void A_device_hides_its_own_name_and_serial_number()
    {
        _ = new SerialStreamingDevice("COM5") { DeviceSerialNo = "SN-QZX-71", FriendlyName = "Qzx kiln" };

        Assert.Equal(
            "Lost <device> (<serial>)", PrivateDetails.Remove("Lost Qzx kiln (SN-QZX-71)"));
    }

    [Theory]
    [InlineData("true", "production")]
    [InlineData("false", "local")]
    [InlineData(null, "local")]
    public void Only_a_published_build_reports_as_production(string? published, string expected) =>
        Assert.Equal(expected, AppLogger.ReleaseEnvironment(published));
}
