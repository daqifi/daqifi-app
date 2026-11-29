using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The text the device drawer's "Copy device info" button puts on the clipboard, for a bug report
/// or a support ticket.
/// </summary>
public class DeviceInfoTextTests
{
    private static string Lines(params string[] lines) => string.Join(Environment.NewLine, lines);

    [Fact]
    public void A_usb_device_gives_every_line_with_the_serial_in_the_form_the_drawer_shows()
    {
        var text = DeviceInfoText.Build(
            partNumber: "Nq1",
            friendlyName: "Bench rig",
            serialNumber: "1024",
            firmwareVersion: "3.9.1",
            hardwareRevision: "2.0",
            ConnectionType.Usb,
            connectionIdentifier: "/dev/cu.usbmodem1101",
            appVersion: "4.0.0",
            appBuild: "0147f21");

        Assert.Equal(
            Lines(
                "Device: Nq1",
                "Name: Bench rig",
                "Serial: 0000000000000400",
                "Firmware: 3.9.1",
                "Hardware: 2.0",
                "Connection: USB /dev/cu.usbmodem1101",
                "App: DAQiFi 4.0.0 (0147f21)"),
            text);
    }

    /// <summary>The serial line is the same text the drawer's SERIAL cell shows (issue #493).</summary>
    [Fact]
    public void The_serial_line_matches_the_display_converter()
    {
        const string serial = "4788544735461581972";

        var text = DeviceInfoText.Build("Nq1", "", serial, "3.9.1", "", ConnectionType.Usb, "COM3", "4.0.0", null);

        Assert.Contains($"Serial: {DeviceSerials.ToDisplay(serial)}" + Environment.NewLine, text);
        Assert.DoesNotContain(serial, text);
    }

    [Fact]
    public void A_wifi_device_gives_its_ip_address()
    {
        var text = DeviceInfoText.Build("Nq3", "", "1", "3.8.0", "", ConnectionType.Wifi, "192.168.1.42", "4.0.0", null);

        Assert.Contains("Connection: WiFi 192.168.1.42" + Environment.NewLine, text);
    }

    /// <summary>
    /// The name and hardware lines appear only when the device reported a value, so the text holds
    /// no empty "Name:" line for a board that has no name.
    /// </summary>
    [Fact]
    public void Optional_lines_are_left_out_when_empty_and_missing_values_read_unknown()
    {
        var text = DeviceInfoText.Build(" ", "  ", null, "", null, ConnectionType.Usb, "", null, null);

        Assert.Equal(
            Lines(
                "Device: unknown",
                "Serial: unknown",
                "Firmware: unknown",
                "Connection: USB unknown",
                "App: DAQiFi unknown"),
            text);
    }

    [Fact]
    public void A_build_without_commit_metadata_gives_the_version_alone()
    {
        var text = DeviceInfoText.Build("Nq1", "", "1", "3.9.1", "", ConnectionType.Usb, "COM3", "4.0.0", "");

        Assert.EndsWith(Environment.NewLine + "App: DAQiFi 4.0.0", text);
    }
}
