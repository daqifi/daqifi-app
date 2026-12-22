using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>The log lines of the frames in debug mode: one for each second, not one for each frame (#1449).</summary>
public sealed class DebugFrameLogTests
{
    private static readonly DateTime Start = new(2026, 12, 22, 14, 0, 0, DateTimeKind.Unspecified);

    private readonly RecordingAppLogger _logger = new();
    private readonly ManualClock _clock = new();
    private readonly DebugFrameLog _log;
    private DateTime _deviceTime = Start;

    public DebugFrameLogTests() => _log = new DebugFrameLog(_logger, _clock);

    [Fact]
    public void A_fast_stream_has_a_line_for_its_first_frame_and_one_for_each_second_after_it()
    {
        var first = Add(0, 0);
        for (var i = 1; i <= 3500; i++) { Add(i, 1); }

        Assert.Equal(["[0]", "[1000]", "[2000]", "[3000]"], Lines.Select(ValuesOf));
        Assert.Equal(first.LogSummary, Lines[0]);
        Assert.All(Lines.Skip(1), line => Assert.EndsWith(
            " | Frames:1000 in 1.000 s | Largest distance between frames: 1.0 ms by the device clock, 1.0 ms at arrival", line));
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(950)] // a frame of a 1 Hz stream that comes early
    [InlineData(5000)]
    public void Each_frame_of_a_slow_stream_keeps_the_line_that_it_had(int ms)
    {
        var frames = Enumerable.Range(0, 5).Select(i => Add(value: i, ms)).ToList();

        Assert.Equal(frames.Select(frame => frame.LogSummary), Lines);
    }

    /// <summary>One read is late, so the time to the next frame is short. Or a stall ends, and its frames come together.</summary>
    [Theory]
    [InlineData(1200, 800, 1000, 1000)]
    [InlineData(4000, 0, 0, 0)]
    public void Each_frame_of_a_slow_stream_keeps_its_line_when_the_frames_come_late(params int[] arrivals)
    {
        var frames = new List<DebugDataModel> { Add(0, 0) };

        // Many times, as in a stream of some minutes.
        for (var i = 0; i < 100; i++) { frames.Add(Add(i + 1, arrivals[i % arrivals.Length], deviceMs: 1000)); }

        Assert.Equal(frames.Select(frame => frame.LogSummary), Lines);
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(-5000)]
    public void A_device_clock_that_jumps_does_not_bring_the_line_for_each_frame_back(int jump)
    {
        for (var i = 0; i <= 60_000; i++) { Add(i, 1, deviceMs: i % 2 == 0 ? jump : 1); }

        // One minute at 1000 Hz: a line for each second, and not more than ten others.
        Assert.InRange(Lines.Count, 60, 71);
    }

    [Fact]
    public void Each_stream_has_its_own_limit_for_a_device_clock_that_jumps()
    {
        for (var stream = 0; stream < 2; stream++)
        {
            var before = Lines.Count;
            for (var i = 0; i < 100; i++) { Add(i, 1, deviceMs: 1000); }

            // Ten or eleven at once, and one for the stop.
            _log.Flush();
            Assert.InRange(Lines.Count - before, 11, 12);

            // The time between two streams does not count.
            _clock.Advance(TimeSpan.FromHours(1));
        }
    }

    [Fact]
    public void The_line_shows_the_longest_stall_of_the_device_and_of_the_arrival()
    {
        Add(0, 0);
        Add(1, ms: 10, deviceMs: 400); // the device sent nothing for 0.4 s
        Add(2, ms: 500, deviceMs: 10); // the frame came late
        Add(3, ms: 490, deviceMs: 10);

        Assert.EndsWith(" | Frames:3 in 1.000 s | Largest distance between frames: 400.0 ms by the device clock, 500.0 ms at arrival", Lines[^1]);

        for (var i = 0; i < 100; i++) { Add(4, 10); }

        // A new second starts at zero.
        Assert.EndsWith(" 10.0 ms by the device clock, 10.0 ms at arrival", Lines[^1]);
    }

    [Theory]
    [InlineData(900, 1)] // the frame came late
    [InlineData(1, 900)] // the device sent nothing
    public void A_frame_after_a_long_stall_has_its_line_at_once(int ms, int deviceMs)
    {
        Add(0, 0);
        Add(1, 1);

        Add(2, ms, deviceMs);

        Assert.Equal(["[0]", "[2]"], Lines.Select(ValuesOf));
    }

    [Fact]
    public void The_stop_writes_the_frames_that_have_no_line_yet_one_time()
    {
        for (var i = 0; i <= 5; i++) { Add(i, ms: 10); }

        _log.Flush();
        _log.Flush();

        Assert.Equal(["[0]", "[5]"], Lines.Select(ValuesOf));
        Assert.Contains(" | Frames:5 in 0.050 s | ", Lines[^1]);

        // The first frame of the next stream has the line of a first frame, and no distance to the last stream.
        _deviceTime = _deviceTime.AddHours(1);
        Add(6, 1);
        Add(7, 1);
        _log.Flush();

        Assert.Equal(["[0]", "[5]", "[6]", "[7]"], Lines.Select(ValuesOf));
        Assert.DoesNotContain("Frames:", Lines[2]);
    }

    [Fact]
    public void A_stop_directly_after_a_line_writes_nothing_and_the_next_stream_counts_its_own_changes()
    {
        Add(0, 1);
        Add(1, 1, mask: "3");

        _log.Flush();

        Assert.Equal(["[0]", "[1]"], Lines.Select(ValuesOf));

        var first = Add(2, 1);

        Assert.Equal(first.LogSummary, Lines[^1]);
    }

    [Fact]
    public void A_frame_with_other_channels_or_another_number_of_values_has_its_own_line()
    {
        Add(0, 1);
        Add(1, 1);
        Add(2, 1, mask: "3");
        Add(3, 1, mask: "3");
        Add(4, 1, mask: "3", count: 2);
        Add(5, 1, mask: "3", count: 2);

        Assert.Equal(["[0]", "[2]", "[4]"], Lines.Select(ValuesOf));
        Assert.EndsWith(" | Changes of the channels or the number of values: 2", Lines[^1]);
    }

    [Fact]
    public void A_device_that_changes_its_layout_with_each_frame_does_not_bring_the_line_for_each_frame_back()
    {
        for (var i = 0; i < 900; i++) { Add(i, 1, count: 1 + i % 2); }

        // The first frame, the first ten changes, and change 100.
        Assert.Equal(12, Lines.Count);
        Assert.EndsWith(" | Changes of the channels or the number of values: 100", Lines[^1]);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("lost")]
    [InlineData("disconnect")]
    [InlineData("debug mode off")]
    public void A_stream_that_ends_writes_the_line_of_its_last_frames(string end)
    {
        using var harness = CoreDecodingHarness.Create();
        harness.Device.DebugFrameLog = _log;
        harness.EnableAnalog(0);
        harness.Device.SetDebugMode(true);
        harness.Device.InitializeStreaming();
        for (var i = 0; i < 3; i++)
        {
            harness.Core.Feed(CoreDecodingHarness.RawFrame(
                CoreDecodingHarness.FirstCounter + (uint)i * harness.TicksPerSample, 1000 + i));
        }

        Assert.Equal(["[1000]"], Lines.Select(ValuesOf));

        switch (end)
        {
            case "stop": harness.Device.StopStreaming(); break;
            case "lost": harness.Device.ReplayCoreLost(); break;
            case "disconnect": harness.Device.Clean(); break;
            default: harness.Device.SetDebugMode(false); break;
        }

        Assert.Equal(["[1000]", "[1002]"], Lines.Select(ValuesOf));
        Assert.Contains(" | Frames:2 in ", Lines[^1]);
    }

    private IReadOnlyList<string> Lines => _logger.Informations;

    /// <summary>A frame that comes <paramref name="ms"/> after the one before, also by the device clock.</summary>
    private DebugDataModel Add(int value, int ms, int? deviceMs = null, string mask = "1", int count = 1)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(ms));
        _deviceTime = _deviceTime.AddMilliseconds(deviceMs ?? ms);
        var frame = Frame(value, mask, count);
        _log.Add(frame);
        return frame;
    }

    private DebugDataModel Frame(int value, string mask = "1", int count = 1) => new()
    {
        Timestamp = _deviceTime,
        DeviceId = "SN-1",
        AnalogDataCount = count,
        RawAnalogValues = [value],
        ChannelEnableMask = mask,
    };

    private static string ValuesOf(string line) => line.Split("Raw:")[1].Split(" | ")[0];
}
