using System.Globalization;
using Daqifi.Core.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using OxyPlot.Series;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>Another recording, pale under the open one in Logged Data, and what changed between the two.</summary>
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
        var open = Session(1, "After", Start + TimeSpan.TicksPerDay, ("S1", "AI0", 1), ("S1", "AI1", 2));
        var other = Session(2, "Before", Start, ("S1", "AI0", 5));
        await _logger.CompareCommand.ExecuteAsync(other);
        Assert.False(_logger.IsComparing); // nothing is open
        _logger.DisplayLoggingSession(open);

        await _logger.CompareCommand.ExecuteAsync(other);

        var line = Assert.Single(Compared());
        Assert.Equal("AI0 · Before", line.Title);
        Assert.Equal([(0, 5), (1000, 6), (2000, 7)], Points(line));
        // The lines of the open recording are still its own, and the legend does not get more rows.
        Assert.Equal(2, _logger.LegendItems.Count);
        Assert.Equal([(0, 1), (1000, 2), (2000, 3)], Points(Item("AI0").ActualSeries));

        Show(-2000, 2000);
        _logger.ComparisonShiftText = "-1.5";
        Assert.Equal([(-1500, 5), (-500, 6), (500, 7)], Points(line));
        _logger.ComparisonShiftText = "later";
        Assert.Equal(-1500, Points(line)[0].X);

        Item("AI0").IsVisible = false;
        Assert.False(line.IsVisible);
        Item("AI0").IsVisible = true;
        Assert.True(line.IsVisible);
    }

    [Fact]
    public async Task Each_channel_says_what_changed_in_the_range_that_shows()
    {
        var open = Session(1, "After", Start, ("S1", "AI0", 1.5), ("S1", "AI1", 2));
        var other = Session(2, "Before", Start, ("S1", "AI0", 1));
        _logger.DisplayLoggingSession(open);
        await _logger.CompareCommand.ExecuteAsync(other);

        Show(0, 2000);
        var change = Item("AI0").Change!;
        Assert.Equal(["+500.00 mV", "+500.00 mV", "+500.00 mV", "0.00 mV"], [change.MinText, change.MaxText, change.MeanText, change.PeakToPeakText]);
        Assert.Contains("mean 2.000 V", change.ToolTipText, StringComparison.Ordinal);
        Assert.Null(Item("AI1").Change);
        Assert.Empty(_logger.ComparisonNote);

        // The shift moves the numbers too: 1 at 1 s and 2 at 2 s. The first second has only the open one, so it does not count.
        _logger.ComparisonShiftText = "1";
        Show(0, 2000);
        Assert.Equal("+1.500 V", Item("AI0").Change!.MeanText);
        Assert.Equal("0.000 V", Item("AI0").Change!.PeakToPeakText);
        Assert.Equal("1.500 V", Item("AI0").VisibleStats.MinText);

        // At no time both.
        _logger.ComparisonShiftText = "10";
        Show(0, 2000);
        Assert.Equal(VisibleRangeStats.NO_VALUE, Item("AI0").Change!.MeanText);

        _logger.StopComparingCommand.Execute(null);
        Assert.Null(Item("AI0").Change);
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
        AssertEnded();

        await _logger.CompareCommand.ExecuteAsync(other);
        await _logger.CompareCommand.ExecuteAsync(open);
        AssertEnded();

        // The list lost it: a delete, also from another window.
        await _logger.CompareCommand.ExecuteAsync(other);
        _logger.StopComparingWithout([open, other]);
        Assert.True(_logger.IsComparing);
        _logger.StopComparingWithout([open, third]);
        AssertEnded();

        await _logger.CompareCommand.ExecuteAsync(other);
        _logger.DisplayLoggingSession(third);
        AssertEnded();
    }

    [Fact]
    public async Task A_recording_that_is_deleted_meanwhile_says_so()
    {
        var open = Session(1, "Open", Start, ("S1", "AI0", 1));
        var other = Session(2, "Other", Start, ("S1", "AI0", 5));
        _logger.DisplayLoggingSession(open);
        new SessionDataRepository(_contexts, Daqifi.Desktop.Common.Loggers.AppLogger.Instance).DeleteSession(other);

        await _logger.CompareCommand.ExecuteAsync(other);

        Assert.Empty(Compared());
        Assert.Equal("This session is no longer stored.", _logger.ComparisonNote);
        Assert.False(_logger.IsReadingComparison);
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

    /// <summary>A digital channel shares the lane of its channel, so there are no more lanes than channels.</summary>
    [Fact]
    public async Task A_digital_channel_is_drawn_in_its_own_lane()
    {
        var open = Session(1, "Open", Start, ("S1", "AI0", 1), ("S1", "DIO0", 0), ("S1", "DIO1", 0));
        var other = Session(2, "Other", Start, ("S1", "DIO1", 1), ("S1", "DIO0", 1));
        _logger.DisplayLoggingSession(open);
        var axes = _logger.PlotModel.Axes.Count;

        await _logger.CompareCommand.ExecuteAsync(other);

        Assert.Equal(2, Compared().Count());
        Assert.All(Compared(), line => Assert.True(line.IsDigital));
        Assert.Equal(axes, _logger.PlotModel.Axes.Count);
        foreach (var name in new[] { "DIO0", "DIO1" })
        {
            Assert.Equal(Item(name).ActualSeries.YAxisKey, Compared().Single(line => line.Title.StartsWith(name, StringComparison.Ordinal)).YAxisKey);
        }

        ((IPlotModel)_logger.PlotModel).Update(true);
        Assert.Null(_logger.PlotModel.GetLastPlotException());
    }

    /// <summary>Both recordings have one axis, so a line in another unit would lie.</summary>
    [Fact]
    public async Task A_channel_in_another_unit_has_no_line_and_the_note_says_why()
    {
        var volts = Session(1, "Volts", Start, ("S1", "AI0", 1), ("S1", "AI1", 2));
        var counts = Session(2, "Counts", Start, ("S1", "AI0", 40_000));
        counts.AnalogValuesAreRawCounts = true;
        var celsius = Session(3, "Celsius", Start, ("S1", "AI0", 20), ("S1", "AI1", 3));
        Units(3, new("AI0", "AI0", true, "°C"), new("AI1", "AI1", false));
        var celsius2 = Session(4, "Celsius again", Start, ("S1", "AI0", 30));
        Units(4, new RecordedChannel("AI0", "AI0", true, "°C"));
        var noUnit = Session(5, "No unit", Start, ("S1", "AI0", 30));
        Units(5, new RecordedChannel("AI0", "AI0", true));

        _logger.DisplayLoggingSession(volts);
        await _logger.CompareCommand.ExecuteAsync(counts);
        Assert.Empty(Compared());
        Assert.Contains("AI0 (V, here counts)", _logger.ComparisonNote, StringComparison.Ordinal);

        await _logger.CompareCommand.ExecuteAsync(celsius);
        Assert.Equal("AI1 · Celsius", Assert.Single(Compared()).Title);
        Assert.Contains("AI0 (V, here °C)", _logger.ComparisonNote, StringComparison.Ordinal);
        // A new shift does not take the note away.
        _logger.ComparisonShiftText = "1";
        Show(0, 2000);
        Assert.Contains("AI0 (V, here °C)", _logger.ComparisonNote, StringComparison.Ordinal);

        _logger.DisplayLoggingSession(celsius);
        await _logger.CompareCommand.ExecuteAsync(celsius2);
        Assert.Equal("AI0 · Celsius again", Assert.Single(Compared()).Title);
        Assert.Empty(_logger.ComparisonNote);
        await _logger.CompareCommand.ExecuteAsync(noUnit);
        Assert.Empty(Compared());
        Assert.Contains("AI0 (°C, here no unit)", _logger.ComparisonNote, StringComparison.Ordinal);
    }

    /// <summary>
    /// A recording with more samples than the first read has: the line keeps a pulse of one sample, the mean counts
    /// every sample, and a zoom reads all the samples that show.
    /// </summary>
    [Fact]
    public async Task A_long_recording_keeps_its_pulses_and_a_zoom_shows_every_sample()
    {
        const int samples = SessionDataRepository.INITIAL_LOAD_POINTS + 20_000;
        const int pulseAt = 70_123;
        var open = LongSession(1, 1, 3);
        var other = LongSession(2, 2, 9);

        LoggingSession LongSession(int id, double value, double pulse)
        {
            var session = Session(id, "Long", Start);
            using var context = _contexts.CreateDbContext();
            context.Database.ExecuteSqlRaw(
                "WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {0}) " +
                "INSERT INTO Samples (LoggingSessionID, DeviceName, DeviceSerialNo, ChannelName, Type, Color, Value, TimestampTicks) " +
                "SELECT {1}, 'Nq1', 'S1', 'AI0', {2}, '#FFD32F2F', CASE WHEN i = {3} THEN {4} ELSE {5} END, {6} + i * 10000 FROM n",
                samples - 1, id, (int)ChannelType.Analog, pulseAt, pulse, value, Start);
            return session;
        }

        _logger.DisplayLoggingSession(open);
        Show(0, samples);
        await _logger.CompareCommand.ExecuteAsync(other);

        var line = Assert.Single(Compared());
        Assert.Contains((pulseAt, 9), Points(line));
        _logger.RefreshVisibleRangeStats();
        Assert.Equal(9, Item("AI0").Change!.Compared.Max);
        Assert.Equal(2 + 7.0 / samples, Item("AI0").Change!.Compared.Mean, 9);
        Assert.StartsWith("≈", Item("AI0").Change!.MeanText, StringComparison.Ordinal);

        Show(pulseAt - 50, pulseAt + 50);
        _logger.ComparisonShiftText = "0.001"; // as a settled zoom, this reads what shows
        await Eventually.True(() => !_logger.IsReadingComparison && Points(line).Count(point => point.X > pulseAt - 50 && point.X < pulseAt + 50) == 99);
        Assert.Contains((pulseAt + 1, 9), Points(line));

        // Line up finds the pulse again, from a wrong shift, although the app holds only parts of 40 ms of it.
        _logger.ComparisonShiftText = "20";
        await _logger.LineUpCommand.ExecuteAsync(null);
        Assert.Equal("20", _logger.ComparisonShiftText);
        Assert.Contains("Zoom out", _logger.ComparisonNote, StringComparison.Ordinal);
        Show(pulseAt - 1000, pulseAt + 1000);
        await _logger.LineUpCommand.ExecuteAsync(null);
        Assert.Equal("0", _logger.ComparisonShiftText);
    }

    [Fact]
    public async Task Line_up_puts_the_same_event_on_top_and_says_when_there_is_none()
    {
        var open = Session(1, "Open", Start, ("S1", "AI0", 1), ("S1", "AI1", 1));
        var other = Session(2, "Other", Start, ("S1", "AI0", 5));
        _logger.DisplayLoggingSession(open);
        await _logger.CompareCommand.ExecuteAsync(other);
        Show(0, 2000);
        _logger.ComparisonShiftText = "0.7";

        await _logger.LineUpCommand.ExecuteAsync(null);
        Assert.Equal("0", _logger.ComparisonShiftText); // two ramps
        Assert.Empty(_logger.ComparisonNote);

        // The one line that both have is hidden, so nothing says where the event is.
        _logger.ComparisonShiftText = "0.7";
        Item("AI0").IsVisible = false;
        await _logger.LineUpCommand.ExecuteAsync(null);
        Assert.Equal("0.7", _logger.ComparisonShiftText);
        Assert.Contains("No shift found", _logger.ComparisonNote, StringComparison.Ordinal);
        Assert.False(_logger.IsReadingComparison);
    }

    private LoggedSeriesLegendItem Item(string channel) => _logger.LegendItems.Single(item => item.ChannelName == channel);

    /// <summary>The user looks at a part of the recording. The model has it after an update, as with a view.</summary>
    private void Show(double from, double to)
    {
        var axis = _logger.PlotModel.Axes.First(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
        if (from == to) { (from, to) = (from - 1, to + 1); }
        axis.Zoom(from, to);
        ((IPlotModel)_logger.PlotModel).Update(true);
        _logger.RefreshVisibleRangeStats();
    }

    private void Units(int session, params RecordedChannel[] channels)
    {
        using var context = _contexts.CreateDbContext();
        context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
        {
            LoggingSessionID = session, DeviceSerialNo = "S1", DeviceName = "Nq1", Channels = SessionDeviceMetadata.SerializeChannels([.. channels]),
        });
        context.SaveChanges();
    }

    private void AssertEnded()
    {
        Assert.False(_logger.IsComparing);
        Assert.Empty(Compared());
    }

    private IEnumerable<ChannelLineSeries> Compared() => _logger.PlotModel.Series.OfType<ChannelLineSeries>().Where(line => line.Under is not null);

    private static List<(double X, double Y)> Points(LineSeries line) =>
        [.. ((IEnumerable<DataPoint>)line.ItemsSource).Where(point => double.IsFinite(point.X)).Select(point => (point.X, point.Y)).Distinct()];

    /// <summary>Three samples of each channel, one second apart, each one more than the one before it. A digital one changes.</summary>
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
                var isDigital = channel.StartsWith("DIO", StringComparison.Ordinal);
                context.Samples.Add(new Daqifi.Desktop.Channel.DataSample
                {
                    LoggingSessionID = id, DeviceName = "Nq1", DeviceSerialNo = serial, ChannelName = channel,
                    Type = isDigital ? ChannelType.Digital : ChannelType.Analog,
                    Color = "#FFD32F2F", Value = isDigital ? (first + i) % 2 : first + i, TimestampTicks = start + i * TimeSpan.TicksPerSecond,
                });
            }
        }

        context.SaveChanges();
        return session;
    }
}
