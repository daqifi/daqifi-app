using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins when a Live Graph legend row names its device (issue #776). With one device every row used
/// to repeat the same 16-character serial; now a row names its device only when the legend shows
/// channels from two or more devices, and then by a short name.
/// </summary>
public class LiveGraphLegendDeviceLabelTests
{
    private const string FirstSerial = "9090539562006014104"; // ...E898
    private const string SecondSerial = "1024"; // ...0400

    [Fact]
    public void One_device_shows_the_channel_names_only()
    {
        var rows = LegendChannelViewModel.CreateRows(
            [Channel("AI0", FirstSerial, 0), Channel("AI1", FirstSerial, 1)], []);

        Assert.All(rows, row => Assert.Null(row.DeviceLabel));
    }

    /// <summary>
    /// Serials are compared as <see cref="DeviceSerials.SameDevice"/> compares them, so two spellings
    /// of one serial are one device, not two.
    /// </summary>
    [Fact]
    public void Serials_that_differ_in_case_only_are_one_device()
    {
        var rows = LegendChannelViewModel.CreateRows(
            [Channel("AI0", "SN-a", 0), Channel("AI1", "SN-A", 1)], []);

        Assert.All(rows, row => Assert.Null(row.DeviceLabel));
    }

    [Fact]
    public void Two_devices_name_each_row_by_its_connected_device()
    {
        var bench = new SerialStreamingDevice("COM9") { DeviceSerialNo = FirstSerial, FriendlyName = "Bench Nq1" };
        var other = new SerialStreamingDevice("COM10") { DeviceSerialNo = SecondSerial };

        var rows = LegendChannelViewModel.CreateRows(
            [Channel("AI0", FirstSerial, 0), Channel("AI0", SecondSerial, 0)], [bench, other]);

        Assert.Equal("Bench Nq1", rows[0].DeviceLabel);
        Assert.Equal(DeviceLabels.For(other), rows[1].DeviceLabel);
        Assert.EndsWith("0400", rows[1].DeviceLabel);
    }

    /// <summary>
    /// A rename reaches an existing row without a channel change (#776 review), and a disposed row
    /// (one the legend replaced) no longer follows the device.
    /// </summary>
    [Fact]
    public void A_rename_updates_the_row_until_the_row_is_disposed()
    {
        var bench = new SerialStreamingDevice("COM9") { DeviceSerialNo = FirstSerial };
        var other = new SerialStreamingDevice("COM10") { DeviceSerialNo = SecondSerial };
        var rows = LegendChannelViewModel.CreateRows(
            [Channel("AI0", FirstSerial, 0), Channel("AI0", SecondSerial, 0)], [bench, other]);
        var raised = new List<string?>();
        rows[0].PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        bench.FriendlyName = "Kiln";

        Assert.Equal("Kiln", rows[0].DeviceLabel);
        Assert.Equal(
            new string?[] { nameof(LegendChannelViewModel.DeviceLabel), nameof(LegendChannelViewModel.ToolTipText) },
            raised);

        rows[0].Dispose();
        bench.FriendlyName = "Oven";

        Assert.Equal("Kiln", rows[0].DeviceLabel);
    }

    /// <summary>
    /// A channel whose device is not in the connected list (it is leaving) still gets a short name,
    /// from the part number and serial the channel holds. The part number gives the type name, so
    /// the row keeps the name the device had while it was connected (issue #816), not "Nq1 E898".
    /// </summary>
    [Fact]
    public void A_channel_whose_device_has_gone_is_named_from_the_channel()
    {
        var rows = LegendChannelViewModel.CreateRows(
            [Channel("AI0", FirstSerial, 0), Channel("AI0", SecondSerial, 0)], []);

        Assert.Equal(new[] { "Nyquist 1 E898", "Nyquist 1 0400" }, rows.Select(row => row.DeviceLabel));
    }

    /// <summary>
    /// The same row names its device the same way before and after the device leaves (issue #816).
    /// </summary>
    [Fact]
    public void A_row_keeps_its_name_when_its_device_leaves()
    {
        var bench = new SerialStreamingDevice("COM9")
        {
            DeviceSerialNo = FirstSerial, DeviceType = Daqifi.Core.Device.DeviceType.Nyquist1
        };
        var other = new SerialStreamingDevice("COM10")
        {
            DeviceSerialNo = SecondSerial, DeviceType = Daqifi.Core.Device.DeviceType.Nyquist1
        };
        var channels = new IChannel[] { Channel("AI0", FirstSerial, 0), Channel("AI0", SecondSerial, 0) };

        var connected = LegendChannelViewModel.CreateRows(channels, [bench, other]);
        var gone = LegendChannelViewModel.CreateRows(channels, []);

        Assert.Equal(connected.Select(row => row.DeviceLabel), gone.Select(row => row.DeviceLabel));
    }

    [Fact]
    public void The_rows_keep_the_channel_order()
    {
        var channels = new IChannel[] { Channel("AI0", FirstSerial, 0), Channel("AI1", SecondSerial, 1) };

        var rows = LegendChannelViewModel.CreateRows(channels, []);

        Assert.Equal(channels, rows.Select(row => row.Channel));
    }

    private static FakeChannel Channel(string name, string serial, int index) =>
        new(name, serial, index) { DeviceName = "Nq1" };
}
