using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #955: the Log Summary keeps one section per device, also when two devices have the same
/// name. Before, it keyed its sections by name, so two same-named boards shared one section: their
/// counts were added together under the serial of whichever reported last.
/// </summary>
/// <remarks>
/// Every frame goes through Core's real decode (<see cref="CoreDecodingHarness"/>). The summary is
/// fed both inputs the way <c>LoggingManager</c> feeds it: each channel's samples
/// (<c>HandleChannelUpdate</c>) and the device's messages (<c>HandleDeviceMessage</c>). Streaming
/// frames do not carry <c>DeviceSn</c>, as on the bench.
/// </remarks>
public sealed class SummaryDeviceIdentityTests : IDisposable
{
    private readonly SummaryLogger _summary = new() { Enabled = true, SampleSize = 1 };
    private readonly List<CoreDecodingHarness> _harnesses = [];

    public void Dispose()
    {
        foreach (var harness in _harnesses)
        {
            harness.Dispose();
        }
    }

    /// <summary>
    /// The issue's repro: two boards named "Nyquist", serials 101 and 202. 101 loses two frames,
    /// 202 loses none. Each section has its own serial, its own samples and its own gap count.
    /// </summary>
    [Fact]
    public void Two_devices_with_the_same_name_get_a_section_each()
    {
        var first = Board("Nyquist", "101");
        var second = Board("Nyquist", "202");

        Feed(first, 0, 1, 2, 3, 6, 7);
        Feed(second, 0, 1, 2, 3, 4, 5, 6, 7);

        var devices = _summary.Devices.ToList();
        Assert.Equal(2, devices.Count);
        var a = devices[0];
        var b = devices[1];

        Assert.Equal((DeviceLabels.For(first.Device), "101"), (a.Name, a.SerialNumber));
        Assert.Equal(1, a.StreamGapCount);
        Assert.Equal(6, a.Snapshot.TotalSampleCount);

        Assert.Equal((DeviceLabels.For(second.Device), "202"), (b.Name, b.SerialNumber));
        Assert.Equal(0, b.StreamGapCount);
        Assert.Equal(8, b.Snapshot.TotalSampleCount);
    }

    /// <summary>
    /// One board still gives one section: its frames leave <c>DeviceSn</c> out, and its messages
    /// carry the board's own serial, the same one as its samples.
    /// </summary>
    [Fact]
    public void One_board_whose_frames_omit_the_serial_gives_one_section()
    {
        var board = Board("Nyquist", "101");

        Feed(board, 0, 1, 2, 3, 6, 7);

        var device = Assert.Single(_summary.Devices);
        Assert.Equal((DeviceLabels.For(board.Device), "101"), (device.Name, device.SerialNumber));
        Assert.Equal(1, device.StreamGapCount);
        Assert.Equal(6, device.Snapshot.TotalSampleCount);
        Assert.All(board.Device.DeviceMessages, message => Assert.Equal("101", message.DeviceSerialNo));
    }

    /// <summary>#816: the section has the name that the owner gives the board, also when that changes during the stream.</summary>
    [Fact]
    public void A_board_that_is_renamed_during_the_stream_gets_its_new_name()
    {
        var clock = new ManualClock();
        var summary = new SummaryLogger { Clock = clock, Enabled = true, SampleSize = 1 };
        var board = new RecordingStreamingDevice("101");
        void Message() => summary.Log(new DeviceMessage { DeviceName = "Nq1", DeviceSerialNo = "101", Device = board });

        Message();
        board.FriendlyName = "Kiln rig";
        clock.Advance(SummaryLogger.MaximumRefreshInterval);
        Message();

        Assert.Equal(board.ShortLabel, Assert.Single(summary.Devices).Name);
        Assert.Equal("Kiln rig", board.ShortLabel);
    }

    /// <summary>
    /// A device whose serial is not known yet is told apart by its name, as before.
    /// </summary>
    [Theory]
    [InlineData("", "name:Nyquist")]
    [InlineData("0", "name:Nyquist")]
    [InlineData("101", "serial:101")]
    public void A_device_is_known_by_its_serial_and_by_its_name_without_one(string serial, string identity) =>
        Assert.Equal(identity, SummaryLogger.IdentityOf("Nyquist", serial));

    /// <summary>A connected board with this name and serial, analog channel 0 on, streaming.</summary>
    private CoreDecodingHarness Board(string name, string serial)
    {
        var harness = CoreDecodingHarness.Create(analogPorts: 1);
        _harnesses.Add(harness);

        harness.Core.Metadata = harness.Core.Metadata with { SerialNumber = serial };
        harness.Device.Resync(harness.Core);
        harness.Device.Name = name;
        Assert.Equal(serial, harness.Device.DeviceSerialNo);

        var channel = harness.EnableAnalog(0);
        Assert.Equal(serial, channel.DeviceSerialNo);
        channel.OnChannelUpdated += (_, sample) => _summary.Log(sample);
        harness.Device.DeviceMessageDispatched = _summary.Log;
        harness.Device.InitializeStreaming();
        return harness;
    }

    /// <summary>One one-channel frame at each of these whole sample periods from the start.</summary>
    private static void Feed(CoreDecodingHarness harness, params uint[] periodsFromStart)
    {
        foreach (var periods in periodsFromStart)
        {
            harness.Core.Feed(CoreDecodingHarness.FloatFrame(
                CoreDecodingHarness.FirstCounter + periods * harness.TicksPerSample, 1f));
        }
    }
}
