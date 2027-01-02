using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #1152: <see cref="StreamStallWatch"/> finds a device that stopped sending stream frames
/// while its connection stays open. The clock and the frame counts are the test's; nothing sleeps.
/// </summary>
public sealed class StreamStallWatchTests
{
    private readonly ManualClock _clock = new();
    private readonly StreamStallWatch _watch;
    private readonly RecordingStreamingDevice _device = new("SN-1", ConnectionType.Wifi);

    public StreamStallWatchTests() => _watch = new StreamStallWatch(_clock, []);

    [Theory]
    [InlineData(1, 20)]
    [InlineData(2, 10)]
    [InlineData(4, 5)]
    [InlineData(100, 5)]
    [InlineData(10000, 5)]
    public void The_warning_comes_after_five_seconds_or_twenty_sample_periods(int rateHz, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), StreamStallWatch.WarnAfter(rateHz));

    [Theory]
    [InlineData(1, 40)]
    [InlineData(2, 30)]
    [InlineData(100, 30)]
    public void The_connection_is_lost_after_thirty_seconds_or_two_warning_times(int rateHz, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), StreamStallWatch.LostAfter(rateHz));

    /// <summary>At 1 Hz a sample comes each second, so the warning time is far past any gap between two.</summary>
    [Fact]
    public void A_one_hertz_stream_is_never_judged_silent_between_two_samples()
    {
        _watch.Poll([_device]);
        for (var second = 0; second < 120; second++)
        {
            _device.ReceivedStreamFrameCount++;
            _clock.Advance(TimeSpan.FromSeconds(1));
            var (_, silentFor) = Assert.Single(_watch.Poll([_device]));
            Assert.True(silentFor < StreamStallWatch.WarnAfter(1), $"Silent for {silentFor} at second {second}.");
        }
    }

    /// <summary>
    /// Review of PR #1162: a device that sends a burst before the first poll and then goes mute.
    /// The count recorded when the watch starts makes the burst count as data, and a count left
    /// from an earlier stream does not.
    /// </summary>
    [Fact]
    public void A_burst_before_the_first_poll_counts_as_data_and_an_earlier_count_does_not()
    {
        _device.ReceivedStreamFrameCount = 500;   // from an earlier stream
        var other = new RecordingStreamingDevice("SN-2") { ReceivedStreamFrameCount = 500 };
        var watch = new StreamStallWatch(_clock, [_device, other]);
        _device.ReceivedStreamFrameCount += 50;   // the burst, then nothing

        _clock.Advance(TimeSpan.FromSeconds(1));
        var first = watch.Poll([_device, other]);
        Assert.Equal(TimeSpan.Zero, Assert.Single(first, j => j.Device == _device).SilentFor);
        Assert.DoesNotContain(first, j => j.Device == other);

        for (var i = 0; i < 6; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            first = watch.Poll([_device, other]);
        }

        Assert.Equal(TimeSpan.FromSeconds(6), Assert.Single(first).SilentFor);
    }

    [Fact]
    public void A_device_that_never_sent_a_frame_is_not_judged()
    {
        _watch.Poll([_device]);
        _clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Empty(PollEachSecond(5));
    }

    [Fact]
    public void Silence_is_measured_from_the_last_frame_and_a_new_frame_ends_it()
    {
        _watch.Poll([_device]);
        _device.ReceivedStreamFrameCount = 7;
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.Zero, Assert.Single(_watch.Poll([_device])).SilentFor);

        var judged = PollEachSecond(8);
        Assert.Equal(TimeSpan.FromSeconds(8), Assert.Single(judged).SilentFor);

        _device.ReceivedStreamFrameCount++;
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.Zero, Assert.Single(_watch.Poll([_device])).SilentFor);
    }

    /// <summary>
    /// A computer that slept runs no poll. The time it slept is not the device's silence: the
    /// watch counts again from the first poll after the pause.
    /// </summary>
    [Fact]
    public void A_pause_of_the_polls_is_not_counted_as_silence()
    {
        _watch.Poll([_device]);
        _device.ReceivedStreamFrameCount = 1;
        _clock.Advance(TimeSpan.FromSeconds(1));
        _watch.Poll([_device]);

        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(TimeSpan.Zero, Assert.Single(_watch.Poll([_device])).SilentFor);
        Assert.Equal(TimeSpan.FromSeconds(3), Assert.Single(PollEachSecond(3)).SilentFor);
    }

    /// <summary>
    /// A device that leaves the list (its last input was switched off) is forgotten, so it is not
    /// judged on the silence of the time it had nothing to send.
    /// </summary>
    [Fact]
    public void A_device_that_leaves_the_list_is_judged_again_only_after_its_next_frame()
    {
        _watch.Poll([_device]);
        _device.ReceivedStreamFrameCount = 1;
        _clock.Advance(TimeSpan.FromSeconds(1));
        _watch.Poll([_device]);

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(_watch.Poll([]));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(_watch.Poll([_device]));

        _device.ReceivedStreamFrameCount++;
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.Zero, Assert.Single(_watch.Poll([_device])).SilentFor);
    }

    [Fact]
    public void Each_device_is_judged_on_its_own_frames()
    {
        var other = new RecordingStreamingDevice("SN-2");
        _watch.Poll([_device, other]);
        _device.ReceivedStreamFrameCount = 1;
        other.ReceivedStreamFrameCount = 1;

        for (var second = 0; second < 6; second++)
        {
            other.ReceivedStreamFrameCount++;
            _clock.Advance(TimeSpan.FromSeconds(1));
            _watch.Poll([_device, other]);
        }

        var judged = _watch.Poll([_device, other]).ToDictionary(j => j.Device, j => j.SilentFor);
        Assert.Equal(TimeSpan.FromSeconds(5), judged[_device]);
        Assert.Equal(TimeSpan.Zero, judged[other]);
    }

    /// <summary>
    /// #1108: one device sends and another never does. The silent one counts from the other's first
    /// frame, so a slow start of the whole stream is not counted against it.
    /// </summary>
    [Fact]
    public void A_device_without_a_first_frame_is_reported_from_the_first_frame_of_another()
    {
        var other = new RecordingStreamingDevice("SN-2");
        var watch = new StreamStallWatch(_clock, [_device, other]);
        for (var second = 0; second < 8; second++)
        {
            Poll();
            Assert.All(watch.WithoutFirstFrame(), w => Assert.Equal(TimeSpan.Zero, w.SilentFor));
        }

        for (var second = 0; second <= 6; second++)
        {
            other.ReceivedStreamFrameCount++;
            Poll();
            var (device, silentFor) = Assert.Single(watch.WithoutFirstFrame());
            Assert.Same(_device, device);
            Assert.Equal(TimeSpan.FromSeconds(second), silentFor);
        }

        _device.ReceivedStreamFrameCount++;
        Poll();
        Assert.Empty(watch.WithoutFirstFrame());

        void Poll()
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            watch.Poll([_device, other]);
        }
    }

    /// <summary>A device with no input on has nothing to send, so its wait starts with its first input.</summary>
    [Fact]
    public void A_device_that_joins_the_list_late_waits_from_then()
    {
        var other = new RecordingStreamingDevice("SN-2");
        var watch = new StreamStallWatch(_clock, [_device, other]);
        for (var second = 0; second < 10; second++)
        {
            other.ReceivedStreamFrameCount++;
            _clock.Advance(TimeSpan.FromSeconds(1));
            watch.Poll([other]);
        }

        _clock.Advance(TimeSpan.FromSeconds(1));
        watch.Poll([_device, other]);

        Assert.Equal(TimeSpan.FromSeconds(1), Assert.Single(watch.WithoutFirstFrame()).SilentFor);
    }

    [Theory]
    [InlineData(ConnectionType.Wifi, "No data from Nq1 E898 for 8 s. Check the WiFi connection.")]
    [InlineData(ConnectionType.Usb, "No data from Nq1 E898 for 8 s. Check the USB cable. If another program uses the device, stop it there.")]
    public void The_warning_names_the_device_the_time_and_what_to_check(ConnectionType type, string expected) =>
        Assert.Equal(expected, StreamStallWatch.Describe("Nq1 E898", type, TimeSpan.FromSeconds(8.7)));

    /// <summary>
    /// The phone has one device, which its device bar shows. A long name made the phone's warning a
    /// third line (review of PR #1191), so its warning has the time and what to check only.
    /// </summary>
    [Theory]
    [InlineData(ConnectionType.Wifi, "No data for 8 s. Check the WiFi connection.")]
    [InlineData(ConnectionType.Usb, "No data for 8 s. Check the USB cable.")]
    public void The_phone_warning_has_the_time_and_what_to_check(ConnectionType type, string expected) =>
        Assert.Equal(expected, StreamStallWatch.DescribeOnlyDevice(type, TimeSpan.FromSeconds(8.7)));

    /// <summary>#1645: the cable is good when another program took the stream.</summary>
    [Fact]
    public void The_warning_of_a_taken_stream_does_not_name_the_cable() =>
        Assert.Equal(
            "No data from Nq1 E898 for 8 s. Another program took the stream of the device. Stop it in that program, then press STOP and START here.",
            StreamStallWatch.Describe("Nq1 E898", ConnectionType.Usb, TimeSpan.FromSeconds(8.7), taken: true));

    /// <summary>The real device counts every stream frame Core hands it while it streams to the app.</summary>
    [Fact]
    public void A_real_device_counts_the_stream_frames_it_receives()
    {
        using var harness = CoreDecodingHarness.Create();
        harness.EnableAnalog(0);
        Assert.Equal(0, harness.Device.ReceivedStreamFrameCount);

        harness.Device.InitializeStreaming();
        for (uint i = 0; i < 3; i++)
        {
            harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter + i * harness.TicksPerSample, 1f));
        }

        Assert.Equal(3, harness.Device.ReceivedStreamFrameCount);
    }

    /// <summary>What an alarm asks before it believes that the board got the level of an output.</summary>
    [Fact]
    public void A_real_device_is_silent_when_no_frame_came_for_a_second_and_a_stop_keeps_the_answer()
    {
        var now = 5_000L;
        using var harness = CoreDecodingHarness.Create();
        harness.Device.StreamTicks = () => now;
        var input = harness.EnableAnalog(0);
        IStreamingDevice device = harness.Device;
        now += 60_000;
        Assert.False(device.IsStreamSilent);

        harness.Device.InitializeStreaming();
        now += 900;
        Assert.False(device.IsStreamSilent);
        harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter, 1f));
        now += 900;
        Assert.False(device.IsStreamSilent);
        now += 200;
        Assert.True(device.IsStreamSilent);
        harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter + harness.TicksPerSample, 1f));
        Assert.False(device.IsStreamSilent);

        harness.Device.StopStreaming();
        now += 60_000;
        Assert.False(device.IsStreamSilent);

        harness.Device.InitializeStreaming();
        now += 1_100;
        harness.Device.StopStreaming();
        Assert.True(device.IsStreamSilent);
        harness.Device.RemoveChannel(input);
        Assert.False(device.IsStreamSilent);
    }

    /// <summary>A pause of the WiFi holds frames back. Their levels are from before it.</summary>
    [Fact]
    public void A_real_device_says_how_late_its_levels_came_and_when_a_pin_changed()
    {
        var now = 5_000L;
        using var harness = CoreDecodingHarness.Create(digitalPorts: 1);
        harness.Device.StreamTicks = () => now;
        harness.EnableDigital(0).IsOutput = true;
        IStreamingDevice device = harness.Device;
        harness.Device.InitializeStreaming();
        Assert.Null(device.StreamedLevelSince(0));
        var period = harness.TicksPerSample;

        Feed(0, 0);
        var first = Assert.NotNull(device.StreamedLevelSince(0));
        Assert.Equal(TimeSpan.Zero, device.StreamedLevels!.Value.Late);
        now += 1_400;
        Feed(1, 0);
        Assert.InRange(device.StreamedLevels!.Value.Late.TotalMilliseconds, 1_000, 1_400);
        Assert.False(device.StreamedLevels!.Value.IsHigh(0));
        Feed(2, 1);
        Feed(3, 1);

        Assert.True(device.StreamedLevels!.Value.IsHigh(0));
        Assert.Equal(4, device.StreamedLevels!.Value.Frames);
        var changed = Assert.NotNull(device.StreamedLevelSince(0));
        Assert.InRange(changed - first, TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(1_000));
        Assert.Equal(first, device.StreamedLevelSince(1));

        // A board clock that is slow by 0.01 %, for five days: no frame is late.
        for (var step = 1u; step <= 14_400; step++)
        {
            now += 30_003;
            Feed(3 + step * 30 * (uint)harness.RateHz, 1);
        }

        Assert.InRange(device.StreamedLevels!.Value.Late.TotalMilliseconds, 0, 50);

        // A pause in which the counter of the board wrapped: the time goes back, and the next frames are not late for ever.
        now += 60_000;
        Feed(3 + (14_400 * 30 + 60) * (uint)harness.RateHz, 1);
        Feed(4 + (14_400 * 30 + 60) * (uint)harness.RateHz, 1);
        Assert.InRange(device.StreamedLevels!.Value.Late.TotalMilliseconds, 0, 50);

        // The next stream: no time of a change from the one before.
        harness.Device.StopStreaming();
        harness.Device.InitializeStreaming();
        Assert.Null(device.StreamedLevelSince(0));

        void Feed(uint sample, byte levels) => harness.Core.Feed(new Daqifi.Core.Communication.Messages.DaqifiOutMessage
        {
            MsgTimeStamp = CoreDecodingHarness.FirstCounter + sample * period,
            DigitalData = Google.Protobuf.ByteString.CopyFrom(levels)
        });
    }

    /// <summary>A custom board can have 32 digital lines. And the number of the frames starts again after 65,535.</summary>
    [Fact]
    public void The_levels_of_32_lines_and_of_many_frames_are_kept()
    {
        using var harness = CoreDecodingHarness.Create(digitalPorts: 32);
        harness.EnableDigital(31);
        harness.Device.InitializeStreaming();
        IStreamingDevice device = harness.Device;

        for (var sample = 0u; sample <= ushort.MaxValue; sample++) { Feed(sample, 0, 0, 1, 0); }
        Assert.True(device.StreamedLevels!.Value.IsHigh(16));
        Assert.False(device.StreamedLevels!.Value.IsHigh(31));
        Assert.Equal(1, device.StreamedLevels!.Value.Frames);
        var before = Assert.NotNull(device.StreamedLevelSince(31));

        Feed(ushort.MaxValue + 1u, 0, 0, 0, 0x80);

        Assert.True(device.StreamedLevels!.Value.IsHigh(31));
        Assert.False(device.StreamedLevels!.Value.IsHigh(16));
        Assert.True(device.StreamedLevelSince(31) > before);

        void Feed(uint sample, params byte[] levels) => harness.Core.Feed(new Daqifi.Core.Communication.Messages.DaqifiOutMessage
        {
            MsgTimeStamp = CoreDecodingHarness.FirstCounter + sample * harness.TicksPerSample,
            DigitalData = Google.Protobuf.ByteString.CopyFrom(levels)
        });
    }

    /// <summary>A real board sends its frames too when only an output is on.</summary>
    [Fact]
    public void A_real_device_with_only_an_output_on_can_be_silent()
    {
        var now = 5_000L;
        using var harness = CoreDecodingHarness.Create(digitalPorts: 1);
        harness.Device.StreamTicks = () => now;
        harness.EnableDigital(0).IsOutput = true;
        IStreamingDevice device = harness.Device;

        harness.Device.InitializeStreaming();
        now += 900;
        Assert.False(device.IsStreamSilent);
        now += 200;
        Assert.True(device.IsStreamSilent);
    }

    /// <summary>Advances the clock a second at a time, polling each second, and returns the last poll.</summary>
    private IReadOnlyList<(IStreamingDevice Device, TimeSpan SilentFor)> PollEachSecond(int seconds)
    {
        IReadOnlyList<(IStreamingDevice, TimeSpan)> last = [];
        for (var i = 0; i < seconds; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            last = _watch.Poll([_device]);
        }

        return last;
    }
}
