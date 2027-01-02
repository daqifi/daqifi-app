using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Google.Protobuf;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #440: every stream frame was decoded twice. Core decoded it and published per-channel
/// samples, and then <c>AbstractStreamingDevice</c> ran its own copy of the same pipeline on the
/// raw frame. The app now publishes Core's samples and decodes nothing itself.
/// </summary>
/// <remarks>
/// <para>
/// The copy also had its own leftover-frame gate, with a 2.5 <em>second</em> window where Core's
/// is 2.5 <em>sample periods</em>. On a stop and start inside 2.5 s, Core passed the first genuine
/// frame and the app's gate discarded it, and then the next 4, each one period after the last
/// discard. Measured on the bench Nq1 (fw 3.9.0, 100 Hz, a 1.16 s restart): 402 samples decoded by
/// Core, 397 published by the app. The restart tests below fail against the old decode.
/// </para>
/// <para>
/// Every frame here goes through Core's real decode (<see cref="CoreDecodingHarness"/>), so the
/// guards that the app's copy duplicated — the leftover gate and the first-frame hold — are the
/// ones that run.
/// </para>
/// </remarks>
public sealed class SingleStreamDecodeTests : IDisposable
{
    private readonly List<CoreDecodingHarness> _harnesses = [];

    public void Dispose()
    {
        foreach (var harness in _harnesses)
        {
            harness.Dispose();
        }
    }

    private CoreDecodingHarness Harness(uint analogPorts = 3, uint digitalPorts = 0, string firmware = "3.8.0")
    {
        var harness = CoreDecodingHarness.Create(analogPorts, digitalPorts, firmware);
        _harnesses.Add(harness);
        return harness;
    }

    /// <summary>Every sample the app channel published, in order.</summary>
    private static List<DataSample> Published(IChannel channel)
    {
        var samples = new List<DataSample>();
        channel.OnChannelUpdated += (_, sample) => samples.Add(sample);
        return samples;
    }

    /// <summary>Feeds <paramref name="count"/> one-channel frames at the session rate.</summary>
    /// <returns>The counter of the last frame fed.</returns>
    private static uint FeedFrames(CoreDecodingHarness harness, uint firstCounter, int count, float volts = 1.0f)
    {
        var counter = firstCounter;
        for (var i = 0; i < count; i++)
        {
            counter = unchecked(firstCounter + (uint)i * harness.TicksPerSample);
            harness.Core.Feed(CoreDecodingHarness.FloatFrame(counter, volts));
        }

        return counter;
    }

    [Fact]
    public void Each_channel_publishes_the_sample_Core_decoded()
    {
        var harness = Harness();
        var channels = new[] { harness.EnableAnalog(0), harness.EnableAnalog(1), harness.EnableAnalog(2) };
        harness.Device.InitializeStreaming();

        harness.Core.Feed(CoreDecodingHarness.RawFrame(CoreDecodingHarness.FirstCounter, 100, 30_000, 65_000));

        foreach (var channel in channels)
        {
            var coreSample = channel.CoreChannel.ActiveSample;
            Assert.NotNull(coreSample);
            Assert.NotNull(channel.ActiveSample);
            Assert.Equal(coreSample.Value, channel.ActiveSample.Value);
            Assert.Equal(coreSample.Timestamp.Ticks, channel.ActiveSample.TimestampTicks);
            Assert.Equal(channel.Name, channel.ActiveSample.ChannelName);
            Assert.Same(channel.CoreChannel, channel.ActiveSample.CoreChannel);
        }

        // The values are in channel order, scaled by each channel's calibration.
        Assert.Equal(channels[0].GetScaledValue(100), channels[0].ActiveSample!.Value);
        Assert.Equal(channels[2].GetScaledValue(65_000), channels[2].ActiveSample!.Value);
    }

    [Fact]
    public void A_restart_inside_two_and_a_half_seconds_keeps_its_first_samples()
    {
        var harness = Harness();
        var channel = harness.EnableAnalog(0);
        harness.Device.InitializeStreaming();
        var last = FeedFrames(harness, CoreDecodingHarness.FirstCounter, 10);
        harness.Device.StopStreaming();

        var published = Published(channel);
        harness.Device.InitializeStreaming();
        // A stop and start one second apart on the device clock: inside the old 2.5 s window.
        FeedFrames(harness, unchecked(last + CoreDecodingHarness.TicksPerSecond), 10);

        Assert.Equal(10, published.Count);
    }

    [Fact]
    public void A_leftover_frame_at_a_restart_is_still_kept_out()
    {
        // Firmware that latches a frame: Core then decides by the counter alone. For newer firmware it also
        // measures the time since the last frame, and a test computer that pauses for a second changed the result.
        var harness = Harness(firmware: "3.5.0");
        var channel = harness.EnableAnalog(0);
        harness.Device.InitializeStreaming();
        var last = FeedFrames(harness, CoreDecodingHarness.FirstCounter, 10);
        harness.Device.StopStreaming();

        var published = Published(channel);
        harness.Device.InitializeStreaming();
        // The frame the device latched at the stop: one period after the last one seen.
        harness.Core.Feed(CoreDecodingHarness.FloatFrame(unchecked(last + harness.TicksPerSample), 9.0f));
        FeedFrames(harness, unchecked(last + CoreDecodingHarness.TicksPerSecond), 3, volts: 2.0f);

        Assert.Equal(3, published.Count);
        Assert.All(published, sample => Assert.Equal(2.0, sample.Value, precision: 5));
        Assert.Equal(1, harness.Core.DiscardedStreamFrameCount);
    }

    [Fact]
    public void A_latched_first_frame_on_firmware_that_latches_is_kept_out_of_the_first_session()
    {
        // Firmware below v3.6.0 can emit the last frame of a session from before the connection
        // first (nyquist#535). The app held and judged that frame itself until #440; Core does now.
        var harness = Harness(firmware: "3.5.0");
        var channel = harness.EnableAnalog(0);
        var published = Published(channel);
        harness.Device.InitializeStreaming();

        harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter, 9.0f));
        // The next frame is seconds later on the device clock, so the first was not of this session.
        FeedFrames(harness, CoreDecodingHarness.FirstCounter + 5 * CoreDecodingHarness.TicksPerSecond, 3, volts: 2.0f);

        // The second frame is held until the third shows it belongs to this session.
        Assert.Equal(3, published.Count);
        Assert.All(published, sample => Assert.Equal(2.0, sample.Value, precision: 5));
    }

    [Fact]
    public void The_first_frame_on_fixed_firmware_is_published_on_arrival()
    {
        var harness = Harness(firmware: "3.8.0");
        var channel = harness.EnableAnalog(0);
        var published = Published(channel);
        harness.Device.InitializeStreaming();

        harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter, 1.5f));

        Assert.Equal(1.5, Assert.Single(published).Value, precision: 5);
    }

    /// <summary>
    /// Issue #629: the app takes stream gaps from Core's <c>GapDetected</c>. Core finds a gap once
    /// per frame; every channel's sample of the frame after the gap must carry the mark, and no
    /// other sample may.
    /// </summary>
    /// <remarks>
    /// Frames 0 to 3 are one period apart, then three periods to the next: two frames lost. One
    /// lost frame is not enough, because Core's test is strict: two periods is exactly two times
    /// the average, not more. Then frames one period apart again. In the second case the frame after
    /// the gap comes again with the same device counter, so Core gives the copy the same timestamp.
    /// The copy is a different frame and must not carry the mark (review of PR #651).
    /// </remarks>
    [Theory]
    [InlineData(new uint[] { 0, 1, 2, 3, 6, 7, 8 })]
    [InlineData(new uint[] { 0, 1, 2, 3, 6, 6, 7, 8 })]
    public void A_gap_Core_finds_marks_every_channels_sample_of_the_next_frame_and_no_other(uint[] periodsFromStart)
    {
        var harness = Harness(analogPorts: 3, digitalPorts: 8);
        var analog0 = harness.EnableAnalog(0);
        var analog1 = harness.EnableAnalog(1);
        var digital0 = harness.EnableDigital(0);
        var published = new[] { Published(analog0), Published(analog1), Published(digital0) };
        var gapsCoreRaised = 0;
        harness.Core.GapDetected += (_, _) => gapsCoreRaised++;
        harness.Device.InitializeStreaming();

        foreach (var periods in periodsFromStart)
        {
            var frame = CoreDecodingHarness.FloatFrame(
                CoreDecodingHarness.FirstCounter + periods * harness.TicksPerSample, 1f, 2f);
            frame.DigitalData = ByteString.CopyFrom(0b0000_0001);
            harness.Core.Feed(frame);
        }

        // One gap for the device, not one for each channel.
        Assert.Equal(1, gapsCoreRaised);
        var expected = Enumerable.Range(0, periodsFromStart.Length).Select(i => i == 4);
        Assert.All(published, samples => Assert.Equal(expected, samples.Select(s => s.FollowsGap)));
    }

    /// <summary>
    /// The mark stays with its own frame also when the app gets no raw message for the next frame.
    /// Core withholds the raw message and the samples of the firmware's short warm-up frame
    /// (issue #351); since Core 2.1.0 that includes the frame's digital samples
    /// (daqifi-core#1093). For that frame Core raises <c>StreamFrameDiscarded</c> in place of the
    /// raw message. A warm-up frame publishes no digital sample (issue #817), and a gap Core finds
    /// on one does not reach the full frames after it.
    /// </summary>
    /// <remarks>
    /// Four short frames, then full frames at periods 6 and 7. The third short frame (period 4)
    /// follows a gap. In the second case the fourth short frame comes again with the same device
    /// counter, so Core gives it the same timestamp as the gap frame (second review of PR #651).
    /// Before issue #817, each short frame published its digital sample, and only the gap frame's
    /// sample carried the mark.
    /// </remarks>
    [Theory]
    [InlineData(new uint[] { 0, 1, 4, 5 })]
    [InlineData(new uint[] { 0, 1, 4, 4 })]
    public void A_warm_up_frame_publishes_no_digital_sample_and_passes_no_gap_mark_on(uint[] shortFramePeriods)
    {
        var harness = Harness(analogPorts: 3, digitalPorts: 8);
        var analog = Published(harness.EnableAnalog(0));
        harness.EnableAnalog(1);
        var digital = Published(harness.EnableDigital(0));
        var gapsCoreRaised = 0;
        var framesCoreWithheld = 0;
        harness.Core.GapDetected += (_, _) => gapsCoreRaised++;
        harness.Core.StreamFrameDiscarded += (_, _) => framesCoreWithheld++;
        harness.Device.InitializeStreaming();

        void Feed(uint periods, params float[] volts)
        {
            var frame = CoreDecodingHarness.FloatFrame(
                CoreDecodingHarness.FirstCounter + periods * harness.TicksPerSample, volts);
            frame.DigitalData = ByteString.CopyFrom(0b0000_0001);
            harness.Core.Feed(frame);
        }

        // A short frame has one analog value for two analog channels.
        foreach (var periods in shortFramePeriods)
        {
            Feed(periods, 1f);
        }

        Feed(6, 1f, 2f);
        Feed(7, 1f, 2f);

        // The premise: Core took the four short frames as warm-up frames and found one gap.
        Assert.Equal(4, framesCoreWithheld);
        Assert.Equal(2, analog.Count);
        Assert.Equal(1, gapsCoreRaised);
        Assert.Equal(new[] { false, false }, digital.Select(s => s.FollowsGap));
        Assert.Equal(analog.Select(s => s.TimestampTicks), digital.Select(s => s.TimestampTicks));
    }

    [Fact]
    public void A_steady_stream_marks_no_sample()
    {
        var harness = Harness();
        var channel = harness.EnableAnalog(0);
        var published = Published(channel);
        harness.Device.InitializeStreaming();

        FeedFrames(harness, CoreDecodingHarness.FirstCounter, 50);

        Assert.Equal(50, published.Count);
        Assert.DoesNotContain(published, sample => sample.FollowsGap);
    }

    /// <summary>
    /// A stop and start is not a gap: Core starts its detector again with each session, and the
    /// time between the two sessions is not an interval between frames of one stream.
    /// </summary>
    [Fact]
    public void A_restart_is_not_a_gap()
    {
        var harness = Harness();
        var channel = harness.EnableAnalog(0);
        harness.Device.InitializeStreaming();
        var last = FeedFrames(harness, CoreDecodingHarness.FirstCounter, 5);
        harness.Device.StopStreaming();

        var published = Published(channel);
        harness.Device.InitializeStreaming();
        FeedFrames(harness, unchecked(last + CoreDecodingHarness.TicksPerSecond), 5);

        Assert.Equal(5, published.Count);
        Assert.DoesNotContain(published, sample => sample.FollowsGap);
    }

    [Fact]
    public void A_digital_output_channel_gets_no_streamed_sample()
    {
        var harness = Harness(analogPorts: 0, digitalPorts: 8);
        var input = harness.EnableDigital(0);
        var output = harness.EnableDigital(1);
        output.Direction = ChannelDirection.Output;
        harness.Device.InitializeStreaming();

        harness.Core.Feed(new DaqifiOutMessage
        {
            MsgTimeStamp = CoreDecodingHarness.FirstCounter,
            DigitalData = ByteString.CopyFrom(0b0000_0011)
        });

        Assert.Equal(1.0, input.ActiveSample!.Value);
        Assert.Null(output.ActiveSample);
    }

    [Fact]
    public void Every_frame_dispatches_one_device_message()
    {
        var harness = Harness();
        harness.EnableAnalog(0);
        harness.Device.InitializeStreaming();

        harness.Core.Feed(CoreDecodingHarness.FloatFrame(uint.MaxValue - harness.TicksPerSample, 1f));
        // The device counter wraps between these two frames.
        harness.Core.Feed(CoreDecodingHarness.FloatFrame(harness.TicksPerSample - 1, 1f));

        Assert.Equal(2, harness.Device.DeviceMessages.Count);
        Assert.Equal(new[] { false, true }, harness.Device.DeviceMessages.Select(m => m.Rollover));
    }

    /// <summary>
    /// Core raises a frame's raw message before it decodes the frame's samples. The device message
    /// must still follow its frame's samples and carry their timestamp, as it did when the app
    /// decoded the frame itself: the Log Summary refreshes on it.
    /// </summary>
    [Fact]
    public void Each_device_message_follows_its_frames_samples_and_carries_their_timestamp()
    {
        var harness = Harness();
        var first = harness.EnableAnalog(0);
        var second = harness.EnableAnalog(1);
        var samplesPublishedFirst = new List<bool>();
        harness.Device.DeviceMessageDispatched = message => samplesPublishedFirst.Add(
            first.ActiveSample?.TimestampTicks == message.TimestampTicks
            && second.ActiveSample?.TimestampTicks == message.TimestampTicks);
        harness.Device.InitializeStreaming();

        var counter = CoreDecodingHarness.FirstCounter;
        for (var i = 0; i < 3; i++)
        {
            harness.Core.Feed(CoreDecodingHarness.FloatFrame(counter, 1f, 2f));
            counter += harness.TicksPerSample;
        }

        // All three, without waiting for a fourth frame: each is completed by its own last sample.
        Assert.Equal(new[] { true, true, true }, samplesPublishedFirst);
    }

    /// <summary>
    /// A short frame in the middle of a stream (issue #595 records them on the bench) must not set
    /// the completion threshold of the full frame after it. Review of PR #621: the wrapper took the
    /// previous frame's sample count as the next frame's threshold, so the full frame after a
    /// one-reading frame dispatched its device message after its first channel and before its
    /// second, and a Log Summary refreshing on that message missed the second channel's reading.
    /// </summary>
    [Fact]
    public void A_full_frame_after_a_short_one_dispatches_its_device_message_after_both_channels()
    {
        var harness = Harness();
        var first = harness.EnableAnalog(0);
        var second = harness.EnableAnalog(1);
        var channelsCurrent = new List<(bool First, bool Second)>();
        harness.Device.DeviceMessageDispatched = message => channelsCurrent.Add((
            first.ActiveSample?.TimestampTicks == message.TimestampTicks,
            second.ActiveSample?.TimestampTicks == message.TimestampTicks));
        harness.Device.InitializeStreaming();

        var counter = CoreDecodingHarness.FirstCounter;
        harness.Core.Feed(CoreDecodingHarness.RawFrame(counter, 1000, 2000));
        counter += harness.TicksPerSample;
        // One reading for two enabled channels. The first full frame has disarmed Core's warm-up
        // guard, so Core decodes this frame's one value onto the first channel only.
        harness.Core.Feed(CoreDecodingHarness.RawFrame(counter, 1000));
        counter += harness.TicksPerSample;
        harness.Core.Feed(CoreDecodingHarness.RawFrame(counter, 1000, 2000));

        // The short frame's message carries only the first channel's reading: the second channel
        // got none from that frame. The full frames' messages each follow both channels' readings.
        Assert.Equal(new[] { (true, true), (true, false), (true, true) }, channelsCurrent);
    }

    [Fact]
    public void A_summary_that_refreshes_on_every_message_shows_every_reading()
    {
        var harness = Harness();
        var channel = harness.EnableAnalog(0);
        var summary = new SummaryLogger { Enabled = true, SampleSize = 1 };
        channel.OnChannelUpdated += (_, sample) => summary.Log(sample);
        harness.Device.DeviceMessageDispatched = summary.Log;
        harness.Device.InitializeStreaming();

        harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter, 2f));
        harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter + harness.TicksPerSample, 4f));

        var row = Assert.Single(Assert.Single(summary.Devices).Snapshot.Channels);
        Assert.Equal(2, row.SampleCount);
        Assert.Equal(3.0, row.MeanValue, precision: 5);
    }

    /// <summary>
    /// Two frames that arrive together but are one second apart on the device clock. The debug
    /// capture must say one second, as the samples do, not the time between their arrivals.
    /// </summary>
    [Fact]
    public void The_debug_capture_carries_the_decoded_frame_timestamp()
    {
        var harness = Harness();
        var channel = harness.EnableAnalog(0);
        var captured = new List<DateTime>();
        var published = Published(channel);
        harness.Device.SetDebugMode(true);
        harness.Device.DebugDataReceived += debug => captured.Add(debug.Timestamp);
        harness.Device.InitializeStreaming();

        harness.Core.Feed(CoreDecodingHarness.RawFrame(CoreDecodingHarness.FirstCounter, 1000));
        harness.Core.Feed(CoreDecodingHarness.RawFrame(
            CoreDecodingHarness.FirstCounter + CoreDecodingHarness.TicksPerSecond, 2000));

        Assert.Equal(published.Select(s => s.TimestampTicks), captured.Select(t => t.Ticks));
        Assert.Equal(TimeSpan.FromSeconds(1), captured[1] - captured[0]);
    }

    /// <summary>
    /// A frame that gives no channel a sample still dispatches its device message, at once. Up to
    /// Core 2.0 the app completed such a frame only at the next frame or at the stop; Core 2.1.0
    /// raises <c>StreamFrameDecoded</c> for it, with no samples (daqifi-core#1107).
    /// </summary>
    [Fact]
    public void A_frame_with_no_sample_dispatches_its_device_message_when_Core_decodes_it()
    {
        var harness = Harness();
        harness.Device.InitializeStreaming();

        // No channel is on, so the frame gives no channel a sample, and no frame follows.
        harness.Core.Feed(new DaqifiOutMessage
        {
            MsgTimeStamp = CoreDecodingHarness.FirstCounter,
            DigitalData = ByteString.CopyFrom(0)
        });

        Assert.Single(harness.Device.DeviceMessages);

        harness.Device.StopStreaming();

        Assert.Single(harness.Device.DeviceMessages);
    }

    /// <summary>
    /// A stream frame does not carry the device status codes, so the device message takes them from
    /// Core's last status reading (<c>DeviceMetadata.Health</c>), which Core hands over with the
    /// decoded frame. The Log Summary lists the device status code.
    /// </summary>
    [Fact]
    public void The_device_message_carries_the_status_codes_of_Core_s_last_status_reading()
    {
        var harness = Harness();
        harness.EnableAnalog(0);
        harness.Core.Metadata = harness.Core.Metadata with
        {
            Health = new DeviceHealth { DeviceStatus = 7, PowerStatus = 2, BatteryPercent = 80 }
        };
        harness.Device.InitializeStreaming();

        harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter, 1f));

        var message = Assert.Single(harness.Device.DeviceMessages);
        Assert.Equal(7, message.DeviceStatus);
        Assert.Equal(2, message.PowerStatus);
        Assert.Equal(80, message.BatteryStatus);
    }

    [Fact]
    public void Nothing_is_published_while_the_device_is_not_streaming()
    {
        var harness = Harness();
        var channel = harness.EnableAnalog(0);
        var published = Published(channel);

        harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter, 1f));

        Assert.Empty(published);
        Assert.Empty(harness.Device.DeviceMessages);
    }

    [Fact]
    public void A_channel_list_resync_does_not_publish_a_frame_twice()
    {
        // Core repopulates its channels on every status message, and the wrapper resyncs its list
        // each time. The subscriptions must follow the list, not pile up on it.
        var harness = Harness();
        var channel = harness.EnableAnalog(0);
        harness.Core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = 3,
            AnalogInRes = 65535,
            TimestampFreq = CoreDecodingHarness.TicksPerSecond
        });
        harness.Device.Resync(harness.Core);
        harness.Device.AddChannel(channel);
        var published = Published(channel);
        harness.Device.InitializeStreaming();

        FeedFrames(harness, CoreDecodingHarness.FirstCounter, 4);

        Assert.Equal(4, published.Count);
    }
}
