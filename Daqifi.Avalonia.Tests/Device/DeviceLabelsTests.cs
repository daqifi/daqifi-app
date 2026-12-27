using Daqifi.Desktop;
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
    [InlineData(null, "Nyquist 1", "Unknown", "Nyquist 1")]
    public void The_label_is_the_friendly_name_else_the_type_and_the_serial_tail(
        string? friendlyName, string? typeName, string? serial, string expected) =>
        Assert.Equal(expected, DeviceLabels.Compose(friendlyName, typeName, serial));

    /// <summary>
    /// A logged session's label (issue #836): from the stored part number and the stored serial, in
    /// the same hex form as the live label, so Logged Data says "Nyquist 1 E898", not "...4104".
    /// </summary>
    [Theory]
    [InlineData("Nq1", BenchSerial, "Nyquist 1 E898")]
    [InlineData("nq2", BenchSerial, "Nyquist 2 E898")]
    // A pre-Core-2.0 SD import stored the hex text, which shows unchanged.
    [InlineData("Nq1", "7E2815916200E898", "Nyquist 1 E898")]
    // A name that is not a part number (an SD log's device name, a WiFi host name) stays.
    [InlineData("Nyquist 1", BenchSerial, "Nyquist 1 E898")]
    [InlineData("DAQiFi-95AC", BenchSerial, "DAQiFi-95AC E898")]
    [InlineData(null, BenchSerial, "Device E898")]
    [InlineData("Nq1", null, "Nyquist 1")]
    [InlineData(null, null, "Device")]
    [InlineData("", "", "Device")]
    // What an SD import stores for a log with no serial. It showed "Device nown" (#1431).
    [InlineData(null, "Unknown", "Device")]
    [InlineData("Nq1", "Unknown", "Nyquist 1")]
    public void A_stored_device_is_labelled_by_its_type_and_hex_serial_tail(
        string? deviceName, string? serial, string expected) =>
        Assert.Equal(expected, DeviceLabels.ForStored(deviceName, serial));

    /// <summary>#816: devices that show together have different labels, also when their owners gave them one name.</summary>
    [Theory]
    [InlineData("Kiln rig", BenchSerial, "Oven", "4660", "Kiln rig", "Oven")]
    [InlineData("Kiln rig", BenchSerial, "Kiln rig", "4660", "Kiln rig (E898)", "Kiln rig (1234)")]
    [InlineData("Kiln rig", BenchSerial, "kiln rig", "4660", "Kiln rig (E898)", "kiln rig (1234)")]
    // The last four characters are equal too: 0x1E898 and 0xE898.
    [InlineData("Kiln rig", "125080", "Kiln rig", "59544", "Kiln rig (000000000001E898)", "Kiln rig (000000000000E898)")]
    [InlineData("Nyquist 1 E898", "125080", "Nyquist 1 E898", "59544",
        "Nyquist 1 E898 (000000000001E898)", "Nyquist 1 E898 (000000000000E898)")]
    // One device that is there twice, by USB and by WiFi.
    [InlineData("Kiln rig", BenchSerial, "Kiln rig", BenchSerial, "Kiln rig", "Kiln rig")]
    // A device with no serial yet keeps its name.
    [InlineData("Kiln rig", null, "Kiln rig", "4660", "Kiln rig", "Kiln rig (1234)")]
    public void Devices_that_show_together_have_different_labels(
        string first, string? firstSerial, string second, string? secondSerial, string firstLabel, string secondLabel) =>
        Assert.Equal([firstLabel, secondLabel], DeviceLabels.Together([(first, firstSerial), (second, secondSerial)]));

    /// <summary>
    /// A view cuts a long name and never the serial, so it gets them apart (#1429). A name that looks
    /// like a label with a serial is still a name.
    /// </summary>
    [Fact]
    public void The_pieces_are_the_name_and_the_serial_after_it()
    {
        var labels = DeviceLabels.TogetherInPieces(
            [("Kiln rig (E898)", "4660"), ("Kiln rig", BenchSerial), ("Kiln rig", "59545"), ("Oven", "1")]);

        Assert.Equal(
            [
                new("Kiln rig (E898)", "(0000000000001234)"), new("Kiln rig", "(7E2815916200E898)"),
                new("Kiln rig", "(E899)"), new("Oven"),
            ], labels);
        Assert.Equal("Kiln rig (E899)", labels[2].Text);
        Assert.Equal("Oven", labels[3].Text);
    }

    /// <summary>A line with no room for a full serial shows the part of it that differs (#1429).</summary>
    [Theory]
    [InlineData("000100000000E898", "000200000000E898", "(0001…)", "(0002…)")]
    [InlineData("AAAA1000BBBBE898", "AAAA2000BBBBE898", "(…AAA1…)", "(…AAA2…)")]
    public void A_full_serial_has_a_short_form_that_differs(string first, string second, string firstShort, string secondShort)
    {
        static string Stored(string hex) => ulong.Parse(hex, System.Globalization.NumberStyles.HexNumber).ToString();
        var labels = DeviceLabels.TogetherInPieces([("Kiln", Stored(first)), ("Kiln", Stored(second)), ("Kiln", "59545")]);

        Assert.Equal([$"({first})", $"({second})", "(E899)"], labels.Select(l => l.Serial));
        Assert.Equal([firstShort, secondShort, ""], labels.Select(l => l.ShortSerial));
    }

    /// <summary>A device with no stated serial has the name only, also beside full serials (#1431).</summary>
    [Theory]
    [InlineData("Unknown")]
    [InlineData("")]
    [InlineData(null)]
    public void A_device_with_no_stated_serial_has_no_serial_piece(string? notStated)
    {
        var labels = DeviceLabels.TogetherInPieces(
            [("Kiln", notStated), ("Kiln", "281474976770200"), ("Kiln", "562949953480856"), ("Oven", notStated)]);

        Assert.Equal(new DeviceLabel("Kiln"), labels[0]);
        Assert.Equal("Kiln", labels[0].Text);
        Assert.Equal(["(0001…)", "(0002…)"], labels.Skip(1).Take(2).Select(l => l.ShortSerial));
        Assert.Equal(new DeviceLabel("Oven"), labels[3]);
        Assert.Equal(new DeviceLabel("Kiln"), DeviceLabels.TogetherInPieces([("Kiln", notStated), ("Kiln", "59544")])[0]);
    }

    /// <summary>A name can look like the label that another device would get.</summary>
    [Fact]
    public void A_name_that_holds_a_serial_part_does_not_take_the_label_of_another_device()
    {
        var labels = DeviceLabels.Together(
            [("Kiln rig (E898)", "4660"), ("Kiln rig", BenchSerial), ("Kiln rig", "59545")]);

        Assert.Equal(["Kiln rig (E898) (0000000000001234)", "Kiln rig (7E2815916200E898)", "Kiln rig (E899)"], labels);
    }

    /// <summary>PR #1395 review: the same with the full serial, which two boards with one name and one tail get.</summary>
    [Fact]
    public void A_name_that_holds_a_full_serial_does_not_take_the_label_of_another_device()
    {
        var labels = DeviceLabels.Together(
            [("Rig", "59544"), ("Rig", "125080"), ("Rig (000000000000E898)", "4660")]);

        Assert.Equal(
            ["Rig (000000000000E898)", "Rig (000000000001E898)", "Rig (000000000000E898) (0000000000001234)"], labels);
    }

    /// <summary>
    /// The live screens and the notices read the label from the device, so the device has it, with a
    /// change event, for as long as the other one is connected.
    /// </summary>
    [Fact]
    public void Two_connected_devices_with_one_name_are_told_apart_while_both_are_connected()
    {
        var manager = new ConnectionManager(() => [], _ => { });
        var first = new SerialStreamingDevice("COM8") { DeviceSerialNo = BenchSerial, FriendlyName = "Kiln rig" };
        var second = new SerialStreamingDevice("COM9") { DeviceSerialNo = "4660", FriendlyName = "Kiln rig" };
        var raised = new List<string>();
        first.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(first.ShortLabel)) { raised.Add(first.ShortLabel); } };

        manager.RegisterConnectedDevice(first);
        Assert.Equal("Kiln rig", first.ShortLabel);

        manager.RegisterConnectedDevice(second);
        Assert.Equal(("Kiln rig (E898)", "Kiln rig (1234)"), (first.ShortLabel, DeviceLabels.For(second)));
        Assert.Equal("Kiln rig (E898) · USB", first.PickerLabel);
        Assert.Equal(new DeviceLabel("Kiln rig", "(E898)"), DeviceLabels.InPieces(first));

        second.FriendlyName = "Oven";
        Assert.Equal(("Kiln rig", "Oven"), (first.ShortLabel, second.ShortLabel));

        second.FriendlyName = "Kiln rig";
        manager.ConnectedDevices = [first];
        Assert.Equal("Kiln rig", first.ShortLabel);
        Assert.Equal(["Kiln rig (E898)", "Kiln rig", "Kiln rig (E898)", "Kiln rig"], raised);
    }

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
    /// A rename reaches the picker and the legend without a reconnect: the device raises both labels
    /// with the friendly name (#776 review). Before, the picker bound the device object through a
    /// converter, which no rename re-ran.
    /// </summary>
    [Fact]
    public void A_rename_raises_both_labels_with_the_new_name()
    {
        var device = new SerialStreamingDevice("COM9") { DeviceSerialNo = BenchSerial };
        var raised = new List<string?>();
        device.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        device.FriendlyName = "Kiln";

        Assert.Contains(nameof(IStreamingDevice.ShortLabel), raised);
        Assert.Contains(nameof(IStreamingDevice.PickerLabel), raised);
        Assert.Equal("Kiln", device.ShortLabel);
        Assert.Equal("Kiln · USB", device.PickerLabel);
    }

    /// <summary>The serial and type arrive after connect; the labels follow them too.</summary>
    [Fact]
    public void A_serial_change_raises_both_labels()
    {
        var device = new SerialStreamingDevice("COM9");
        var raised = new List<string?>();
        device.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        device.DeviceSerialNo = BenchSerial;

        Assert.Contains(nameof(IStreamingDevice.ShortLabel), raised);
        Assert.Contains(nameof(IStreamingDevice.PickerLabel), raised);
        Assert.EndsWith("E898 · USB", device.PickerLabel);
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
