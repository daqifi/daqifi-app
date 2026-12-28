using System.Globalization;
using Daqifi.Core.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using OxyPlot.Series;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>Another recording, pale under the open one in Logged Data.</summary>
public sealed class CompareSessionsTests : IDisposable
{
    private static readonly long Start = new DateTime(2026, 1, 1).Ticks;

    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-compare-").FullName;
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly DatabaseLogger _logger;
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

    public CompareSessionsTests()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        _contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(_contexts, path);
        _logger = new DatabaseLogger(_contexts);
    }

    public void Dispose()
    {
        CultureInfo.CurrentCulture = _culture;
        _logger.Dispose();
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* best effort: a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    [Fact]
    public async Task The_other_recording_starts_at_zero_too_and_the_shift_moves_it()
    {
        var open = Session(1, "Before", Start, ("S1", "AI0", 1), ("S1", "AI1", 2));
        var other = Session(2, "After", Start + TimeSpan.TicksPerDay, ("S1", "AI0", 5));
        await _logger.CompareCommand.ExecuteAsync(other);
        Assert.False(_logger.IsComparing); // nothing is open
        _logger.DisplayLoggingSession(open);

        await _logger.CompareCommand.ExecuteAsync(other);

        var line = Assert.Single(Compared());
        Assert.Equal("AI0 · After", line.Title);
        Assert.Equal([(0, 5), (1000, 6), (2000, 7)], Points(line));
        // The lines of the open recording are still its own, and the legend does not get more rows.
        Assert.Equal(2, _logger.LegendItems.Count);
        Assert.Equal([(0, 1), (1000, 2), (2000, 3)], Points(_logger.LegendItems.Single(item => item.ChannelName == "AI0").ActualSeries));

        _logger.ComparisonShift = "-1.5";
        Assert.Equal([(-1500, 5), (-500, 6), (500, 7)], Points(line));
        _logger.ComparisonShift = "later";
        Assert.NotEmpty(_logger.ComparisonNote);
        Assert.Equal(-1500, Points(line)[0].X);

        _logger.LegendItems.Single(item => item.ChannelName == "AI0").IsVisible = false;
        Assert.False(line.IsVisible);
    }

    [Fact]
    public async Task A_second_click_another_session_and_a_close_end_it()
    {
        var open = Session(1, "Open", Start, ("S1", "AI0", 1));
        var other = Session(2, "Other", Start, ("S1", "AI0", 5));
        var third = Session(3, "Third", Start, ("S1", "AI0", 9));
        _logger.DisplayLoggingSession(open);

        await _logger.CompareCommand.ExecuteAsync(other);
        await _logger.CompareCommand.ExecuteAsync(third);
        Assert.Equal(9, Points(Assert.Single(Compared()))[0].Y);
        await _logger.CompareCommand.ExecuteAsync(third);
        Assert.False(_logger.IsComparing);
        Assert.Empty(Compared());

        await _logger.CompareCommand.ExecuteAsync(other);
        await _logger.CompareCommand.ExecuteAsync(open);
        Assert.False(_logger.IsComparing);

        await _logger.CompareCommand.ExecuteAsync(other);
        _logger.DisplayLoggingSession(third);
        Assert.False(_logger.IsComparing);
        Assert.Empty(Compared());
    }

    [Fact]
    public async Task Another_board_counts_when_the_name_says_which_channel_it_is()
    {
        var open = Session(1, "Open", Start, ("S1", "AI0", 1));
        var otherBoard = Session(2, "Other board", Start, ("S2", "AI0", 5));
        var twoBoards = Session(3, "Two boards", Start, ("S2", "AI0", 5), ("S3", "AI0", 7));
        _logger.DisplayLoggingSession(open);

        await _logger.CompareCommand.ExecuteAsync(otherBoard);
        Assert.Single(Compared());
        Assert.Empty(_logger.ComparisonNote);

        await _logger.CompareCommand.ExecuteAsync(twoBoards);
        Assert.Empty(Compared());
        Assert.NotEmpty(_logger.ComparisonNote);
        Assert.True(_logger.IsComparing);
    }

    private IEnumerable<LineSeries> Compared() => _logger.PlotModel.Series.OfType<LineSeries>().Where(line => line is not ChannelLineSeries);

    private static List<(double X, double Y)> Points(LineSeries line) =>
        [.. ((IEnumerable<DataPoint>)line.ItemsSource).Where(point => double.IsFinite(point.X)).Select(point => (point.X, point.Y)).Distinct()];

    /// <summary>Three samples of each channel, one second apart, each one more than the one before it.</summary>
    private LoggingSession Session(int id, string name, long start, params (string Serial, string Channel, double First)[] channels)
    {
        using var context = _contexts.CreateDbContext();
        var session = new LoggingSession { ID = id, Name = name, SessionStart = new DateTime(start), RecordingId = Guid.NewGuid() };
        context.Sessions.Add(session);
        context.SaveChanges();
        for (var i = 0; i < 3; i++)
        {
            foreach (var (serial, channel, first) in channels)
            {
                context.Samples.Add(new Daqifi.Desktop.Channel.DataSample
                {
                    LoggingSessionID = id, DeviceName = "Nq1", DeviceSerialNo = serial, ChannelName = channel, Type = ChannelType.Analog,
                    Color = "#FFD32F2F", Value = first + i, TimestampTicks = start + i * TimeSpan.TicksPerSecond,
                });
            }
        }

        context.SaveChanges();
        return session;
    }
}
