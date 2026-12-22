using Daqifi.Core.Device;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The counts and the log lines of <see cref="StreamLossReport"/>. The log lines cannot be read
/// through a device, because it uses the app's own logger. <see cref="StreamGapNoticeTests"/>,
/// <see cref="LiveLossSummaryTests"/> and <see cref="NonFiniteStreamedReadingTests"/> cover the class
/// with real frames.
/// </summary>
public sealed class StreamLossReportTests
{
    private readonly RecordingAppLogger _logger = new();
    private readonly StreamLossReport _report;

    public StreamLossReportTests() => _report = new StreamLossReport(_logger);

    [Fact]
    public void Only_the_first_gap_of_a_session_is_the_first()
    {
        Assert.True(ReportGap());
        Assert.False(ReportGap());

        _report.Reset();

        Assert.True(ReportGap());
    }

    [Fact]
    public void A_gap_is_logged_with_its_length_and_time()
    {
        ReportGap(seconds: 0.03);

        Assert.Equal(
            ["Gap in the data stream from Bench: no frame for 0.030 s before 14:03:19.000 (device counter 123). " +
             "The samples of that time are missing. 1 gaps so far this session."],
            _logger.Warnings);
    }

    /// <summary>The first ten gaps are logged, then powers of ten, and the totals cover the rest.</summary>
    [Fact]
    public void The_totals_cover_the_gaps_that_the_throttle_left_out()
    {
        for (var i = 0; i < 12; i++)
        {
            ReportGap(seconds: 0.5);
        }

        Assert.Equal(10, _logger.Warnings.Count);

        _report.LogTotals("Bench");

        Assert.Equal(
            "Streaming stopped on Bench with 12 gaps in the data stream this session, 6.000 s in all.",
            _logger.Warnings[^1]);
    }

    [Fact]
    public void A_session_without_a_gap_logs_no_totals()
    {
        _report.LogTotals("Bench");

        Assert.Empty(_logger.Warnings);
    }

    [Fact]
    public void Each_loss_is_reported_to_one_device_message()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1);
        var channel = device.AddAnalogInput(0, "AI0");
        ReportGap(seconds: 0.5);
        ReportGap(seconds: 0.25);
        _report.ReportRefusedReading("Bench", channel, double.NaN);

        Assert.Equal((2, TimeSpan.FromSeconds(0.75).Ticks, 1), _report.TakeUnreported());
        Assert.Equal((0, 0L, 0), _report.TakeUnreported());
        Assert.Equal(2, _report.GapCount);
        Assert.Equal(TimeSpan.FromSeconds(0.75), _report.GapTime);
    }

    /// <summary>
    /// A channel that starts to fail late still gets its own first line, though the count of the
    /// other channel is past the lines that the throttle lets through.
    /// </summary>
    [Fact]
    public void Each_channel_has_its_own_log_lines_for_refused_readings()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 2);
        var ai0 = device.AddAnalogInput(0, "AI0");
        var ai1 = device.AddAnalogInput(1, "AI1");
        for (var i = 0; i < 12; i++)
        {
            _report.ReportRefusedReading("Bench", ai0, double.NaN);
        }

        Assert.Equal(10, _logger.Warnings.Count);

        _report.ReportRefusedReading("Bench", ai1, double.PositiveInfinity);

        Assert.Equal(
            "Discarded a non-finite reading (Infinity) from channel AI1 on Bench: it is not a measurement and " +
            "would corrupt this channel's statistics for the rest of the session. 1 discarded on this channel " +
            "so far this session.",
            _logger.Warnings[^1]);
    }

    [Fact]
    public void A_reset_starts_every_count_at_zero()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1);
        ReportGap();
        _report.ReportRefusedReading("Bench", device.AddAnalogInput(0, "AI0"), double.NaN);

        _report.Reset();

        Assert.Equal(0, _report.GapCount);
        Assert.Equal(TimeSpan.Zero, _report.GapTime);
        Assert.Equal(0, _report.RefusedReadings(0));
        Assert.Equal((0, 0L, 0), _report.TakeUnreported());
    }

    private bool ReportGap(double seconds = 0.01) =>
        _report.ReportGap("Bench", new TimestampGapEventArgs(new DateTime(2026, 11, 20, 14, 3, 19), seconds, 123));
}
