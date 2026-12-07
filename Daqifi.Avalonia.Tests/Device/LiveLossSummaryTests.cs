using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #334, item 2: the live path's loss counters reach the Log Summary flyout. Core's
/// <c>LiveCsvRecordingResult</c> counts what a direct live-to-CSV recording lost; the app's live
/// path goes through its own database instead, and what it lost — the stream gaps Core finds, and
/// the non-finite readings the device refuses (#295) — was only in the log.
/// </summary>
/// <remarks>
/// Every frame goes through Core's real decode (<see cref="CoreDecodingHarness"/>), so each gap is
/// one Core found and each refusal is the device's own. The summary is fed the way
/// <c>LoggingManager.HandleDeviceMessage</c> feeds it, from the device's messages.
/// </remarks>
public sealed class LiveLossSummaryTests : IDisposable
{
    private readonly CoreDecodingHarness _harness = CoreDecodingHarness.Create(analogPorts: 2);
    private readonly SummaryLogger _summary = new() { Enabled = true, SampleSize = 1 };

    public LiveLossSummaryTests() => _harness.Device.DeviceMessageDispatched = _summary.Log;

    public void Dispose() => _harness.Dispose();

    /// <summary>
    /// Two gaps (frames at periods 4 and 5 lost, then 10 to 13): the device section counts both and
    /// the time they miss, the same figures the device logs when the stream stops.
    /// </summary>
    [Fact]
    public void The_summary_counts_the_stream_gaps_and_the_time_they_miss()
    {
        _harness.EnableAnalog(0);
        _harness.Device.InitializeStreaming();

        Feed(0, 1, 2, 3, 6, 7, 8, 9, 14, 15);

        var device = Assert.Single(_summary.Devices);
        Assert.Equal(2, device.StreamGapCount);
        // 3 periods and 5 periods at 100 Hz.
        Assert.Equal(0.08, device.StreamGapTime.TotalSeconds, precision: 6);
        Assert.Equal(0, device.RefusedReadingCount);
        Assert.Equal(_harness.Device.StreamGapCount, device.StreamGapCount);
        Assert.Equal(_harness.Device.StreamGapTime, device.StreamGapTime);
    }

    /// <summary>
    /// Each gap is on exactly one device message, the one of the frame that followed it, so a sum
    /// over any window's messages counts it once.
    /// </summary>
    [Fact]
    public void Each_gap_is_on_the_message_of_the_frame_after_it()
    {
        _harness.EnableAnalog(0);
        _harness.Device.InitializeStreaming();

        Feed(0, 1, 2, 3, 6, 7, 8, 9, 14, 15);

        Assert.Equal(
            new[] { 0, 0, 0, 0, 1, 0, 0, 0, 1, 0 },
            _harness.Device.DeviceMessages.Select(m => m.StreamGaps));
    }

    /// <summary>
    /// Readings that are not finite (NaN, infinity) are refused (#295) and counted, on any channel,
    /// in the frame they came in.
    /// </summary>
    [Fact]
    public void The_summary_counts_the_refused_readings()
    {
        _harness.EnableAnalog(0);
        _harness.EnableAnalog(1);
        _harness.Device.InitializeStreaming();

        FeedFloats(0, 1f, float.NaN);
        FeedFloats(1, float.PositiveInfinity, 2f);
        FeedFloats(2, 1f, 2f);
        FeedFloats(3, float.NaN, float.NegativeInfinity);
        _harness.Device.StopStreaming();

        var device = Assert.Single(_summary.Devices);
        Assert.Equal(4, device.RefusedReadingCount);
        Assert.Equal(0, device.StreamGapCount);
        Assert.Equal(
            new[] { 1, 1, 0, 2 },
            _harness.Device.DeviceMessages.Select(m => m.RefusedReadings));
        Assert.Equal(
            _harness.Device.DiscardedNonFiniteReadings(0) + _harness.Device.DiscardedNonFiniteReadings(1),
            device.RefusedReadingCount);
    }

    /// <summary>
    /// The figures are the window's, like every other figure in the flyout: two streaming sessions
    /// in one window add up (the device's own count is per session), and Reset starts again at zero.
    /// </summary>
    [Fact]
    public void The_counts_cover_the_window_and_Reset_clears_them()
    {
        _harness.EnableAnalog(0);

        _harness.Device.InitializeStreaming();
        Feed(0, 1, 2, 3, 6, 7);
        _harness.Device.StopStreaming();
        _harness.Device.InitializeStreaming();
        Feed(1000, 1001, 1002, 1003, 1007, 1008);
        _harness.Device.StopStreaming();

        Assert.Equal(1, _harness.Device.StreamGapCount);
        var device = Assert.Single(_summary.Devices);
        Assert.Equal(2, device.StreamGapCount);
        // 3 periods, then 4 periods, at 100 Hz.
        Assert.Equal(0.07, device.StreamGapTime.TotalSeconds, precision: 6);

        _summary.ResetCommand.Execute(null);
        _summary.ToggleEnabledCommand.Execute(null);
        _summary.SampleSize = 1;
        _harness.Device.InitializeStreaming();
        Feed(0, 1, 2, 3);
        _harness.Device.StopStreaming();

        device = Assert.Single(_summary.Devices);
        Assert.Equal(0, device.StreamGapCount);
        Assert.Equal(TimeSpan.Zero, device.StreamGapTime);
    }

    /// <summary>One one-channel frame at each of these whole sample periods from the start.</summary>
    private void Feed(params uint[] periodsFromStart)
    {
        foreach (var periods in periodsFromStart)
        {
            FeedFloats(periods, 1f);
        }
    }

    private void FeedFloats(uint periodsFromStart, params float[] volts) =>
        _harness.Core.Feed(CoreDecodingHarness.FloatFrame(
            CoreDecodingHarness.FirstCounter + periodsFromStart * _harness.TicksPerSample, volts));
}
