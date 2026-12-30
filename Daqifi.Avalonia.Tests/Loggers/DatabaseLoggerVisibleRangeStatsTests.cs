using System.Reflection;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// How <see cref="DatabaseLogger"/> feeds <see cref="VisibleRangeStats"/>: which points it reads, for
/// which series, over which range. Uses a real (throwaway) SQLite session.
/// </summary>
public sealed class DatabaseLoggerVisibleRangeStatsTests : IDisposable
{
    private const int SessionId = 1;
    private static readonly long T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "visible-stats-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public DatabaseLoggerVisibleRangeStatsTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// A short session is held in full, so the statistics come from every sample, not from the
    /// plotted points. 10,000 samples per channel is more than the plot draws (it min/max-downsamples
    /// to at most 4,000), so a mean taken from the plotted points would be off; this one is exact.
    /// </summary>
    [Fact]
    public void A_short_session_gets_exact_statistics_from_every_sample()
    {
        SeedSession();
        // AI0: value i % 10 at i ms, so every full window of 10 samples averages 4.5.
        SeedSamples("AI0", count: 10_000, value: i => i % 10);

        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));
        ZoomTime(logger, 0, 9_999);

        logger.RefreshVisibleRangeStats();

        var stats = Item(logger, "AI0").VisibleStats;
        Assert.True(stats.IsExact);
        Assert.Equal(10_000, stats.Count);
        Assert.Equal(0, stats.Min);
        Assert.Equal(9, stats.Max);
        Assert.Equal(4.5, stats.Mean, 12);
        Assert.Equal(9, stats.PeakToPeak);
    }

    [Fact]
    public void Statistics_follow_the_visible_time_range()
    {
        SeedSession();
        // A ramp: value = i at i ms.
        SeedSamples("AI0", count: 1_000, value: i => i);

        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));
        ZoomTime(logger, 100, 200);

        logger.RefreshVisibleRangeStats();

        var stats = Item(logger, "AI0").VisibleStats;
        Assert.Equal(101, stats.Count);
        Assert.Equal(100, stats.Min);
        Assert.Equal(200, stats.Max);
        Assert.Equal(150, stats.Mean, 12);
    }

    [Fact]
    public void A_hidden_series_is_excluded()
    {
        SeedSession();
        SeedSamples("AI0", count: 100, value: i => i);
        SeedSamples("AI1", count: 100, value: i => -i);

        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));
        ZoomTime(logger, 0, 99);
        logger.RefreshVisibleRangeStats();
        Assert.True(Item(logger, "AI1").VisibleStats.HasValues);

        // Hide AI1 by swapping in a legend item built hidden. Setting IsVisible on the live item would
        // reach Dispatcher.UIThread.Invoke, which never returns in this host when another test class
        // touched the dispatcher first (it hung the whole suite on the first attempt).
        var shown = Item(logger, "AI1");
        var hidden = new LoggedSeriesLegendItem(
            shown.DisplayName, shown.ChannelName, shown.DeviceSerialNo, shown.SeriesColor,
            isVisible: false, shown.ActualSeries, logger.PlotModel);
        logger.LegendItems[logger.LegendItems.IndexOf(shown)] = hidden;
        logger.RefreshVisibleRangeStats();

        Assert.Equal(VisibleRangeStats.Empty, hidden.VisibleStats);
        Assert.Equal(99, Item(logger, "AI0").VisibleStats.Max);
    }

    /// <summary>
    /// A session longer than the in-memory cap is held only as a sample, so its statistics are
    /// estimates from the plotted points and must say so.
    /// </summary>
    [Fact]
    public void A_long_session_gets_statistics_marked_approximate()
    {
        SeedSession();
        SeedSamples("AI0", count: SessionDataRepository.INITIAL_LOAD_POINTS + 10, value: i => i % 7);

        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));
        ZoomTime(logger, 0, SessionDataRepository.INITIAL_LOAD_POINTS + 9);

        logger.RefreshVisibleRangeStats();

        var stats = Item(logger, "AI0").VisibleStats;
        Assert.False(stats.IsExact);
        Assert.True(stats.HasValues);
        Assert.True(stats.Count < SessionDataRepository.INITIAL_LOAD_POINTS);
        Assert.StartsWith("≈", stats.MeanText);
    }

    [Fact]
    public void Clearing_the_plot_drops_the_exact_flag_with_the_session()
    {
        SeedSession();
        SeedSamples("AI0", count: 100, value: i => i);

        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));
        Assert.True(CompleteFlag(logger));

        logger.ClearPlot();

        Assert.False(CompleteFlag(logger));
    }

    /// <summary>
    /// Issue #862: each row writes the unit the CSV export writes for the same channel. Volts for an
    /// analog channel with no scale expression, none for a scaled one, 0/1 for digital.
    /// </summary>
    [Fact]
    public void Each_row_gets_the_unit_of_its_recorded_channel()
    {
        SeedSession();
        SeedSamples("AI0", count: 10, value: i => i / 1000.0);
        SeedSamples("Temp", count: 10, value: i => 20 + i);
        SeedSamples("DIO0", count: 10, value: i => i % 2, ChannelType.Digital);
        SeedRecordedChannels(new RecordedChannel("AI0", "AI0", Scaled: false), new RecordedChannel("Temp", "AI3", Scaled: true));

        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));
        Assert.True(Item(logger, "AI0").VisibleStats.IsPending);
        ZoomTime(logger, 0, 9);

        logger.RefreshVisibleRangeStats();

        Assert.Equal(RecordedChannel.VOLTS, Item(logger, "AI0").VisibleStats.Unit);
        Assert.EndsWith(" mV", Item(logger, "AI0").VisibleStats.MaxText);
        Assert.Null(Item(logger, "Temp").VisibleStats.Unit);
        Assert.Equal(RecordedChannel.DIGITAL_UNIT, Item(logger, "DIO0").VisibleStats.Unit);
        Assert.Equal("Analog", AnalogTitle(logger));
    }

    [Theory]
    [InlineData("Probe", true, "Analog")]
    [InlineData("Probe", false, "Analog (V)")]
    [InlineData("Other", false, "Analog")] // Missing metadata for a channel on a listed device (#1003).
    public void The_recorded_axis_does_not_claim_volts_for_unknown_units(string recordedName, bool scaled, string title)
    {
        SeedSession();
        SeedSamples("Probe", count: 10, value: i => 100 + i);
        SeedRecordedChannels(new RecordedChannel(recordedName, "AI0", scaled));

        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));
        Assert.Equal(title, AnalogTitle(logger));
        logger.ClearPlot();
        Assert.Equal("Analog (V)", AnalogTitle(logger));
    }

    [Theory]
    [InlineData(false, false, false, "Analog (V)")]
    [InlineData(false, true, false, "Analog")]
    [InlineData(false, true, true, "Analog")]
    [InlineData(true, false, false, "Analog (raw counts)")]
    public void Mobile_replay_uses_the_session_and_recorded_channel_units(
        bool rawCounts, bool scaled, bool mixed, string title)
    {
        SeedSession();
        SeedSamples("Probe", count: 10, value: i => i + 1);
        if (mixed) { SeedSamples("AI1", count: 10, value: i => i / 10.0); }
        if (!rawCounts)
        {
            SeedRecordedChannels(new RecordedChannel("Probe", "AI0", scaled), new RecordedChannel("AI1", "AI1", false));
        }

        var repo = new SessionDataRepository(TestDatabase.Contexts(DatabasePath), new RecordingAppLogger());
        var viewer = new Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel(
            () => [], action => { action(); return Task.CompletedTask; });
        var session = new LoggingSession(SessionId, "Session") { AnalogValuesAreRawCounts = rawCounts };
        var plot = viewer.BuildSessionPlot(repo, session, CancellationToken.None);

        Assert.NotNull(plot);
        Assert.Equal(mixed ? 2 : 1, plot.Value.channels.Count);
        // Each chip controls its own plotted trace (#1137).
        Assert.Equal(plot.Value.model.Series, plot.Value.channels.Select(c => c.ActualSeries));
        Assert.Equal(title, plot.Value.model.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY).Title);
    }

    /// <summary>
    /// Issue #1193: both session plots round the tracker time to the stored sample rate. The real
    /// 1 kHz times of a USB recording are 55.0079999 s and 768.7899992 s (the board clock is not
    /// exact); they read to the millisecond, and the plotted points keep every digit. A session with
    /// no stored rate keeps all the digits, and closing a session forgets its rate.
    /// </summary>
    [Theory]
    [InlineData(1000, "0:55.008", "12:48.790")]
    [InlineData(20000, "0:55.008", "12:48.790")]
    [InlineData(0, "0:55.0079999", "12:48.7899992")]
    public void Session_tracker_time_reads_to_the_stored_sample_rate(int frequencyHz, string first, string second)
    {
        double[] times = [0, 55_007.9999, 768_789.9992];
        SeedSession();
        SeedSamples("AI0", count: times.Length, value: _ => 40 / 4096.0, atMs: i => times[i]);
        if (frequencyHz > 0) { SeedMetadata(frequencyHz); }

        var repo = new SessionDataRepository(TestDatabase.Contexts(DatabasePath), new RecordingAppLogger());
        var viewer = new Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel(
            () => [], action => { action(); return Task.CompletedTask; });
        var plot = viewer.BuildSessionPlot(repo, new LoggingSession(SessionId, "Session"), CancellationToken.None);
        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));

        Assert.NotNull(plot);
        var series = plot.Value.model.Series.OfType<LineSeries>().Single();
        Assert.Equal(times, series.ItemsSource.Cast<DataPoint>().Select(p => p.X).Where(double.IsFinite));
        foreach (var model in new[] { plot.Value.model, logger.PlotModel })
        {
            var timeAxis = model.Axes.Single(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
            Assert.Equal(first, timeAxis.GetValue(times[1]));
            Assert.Equal(second, timeAxis.GetValue(times[2]));
        }

        logger.ClearPlot();
        Assert.Equal("0:55.0079999",
            logger.PlotModel.Axes.Single(a => a.Key == PlotModelFactory.TIME_AXIS_KEY).GetValue(times[1]));
    }

    /// <summary>
    /// The phone viewer's tracker (#1129): with one device, the channel name alone (the A16 run showed
    /// "AI1 (Device E898)"); with two, the device label the desktop pane uses (#836). A legend chip
    /// (#1137) still hides its own trace, and the other trace keeps its tracker text.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mobile_tracker_names_the_device_only_when_the_session_has_two(bool twoDevices)
    {
        SeedSession();
        SeedSamples("AI0", count: 10, value: i => i);
        if (twoDevices) { SeedSamples("AI1", count: 10, value: i => i, serial: "SERIAL-B"); }

        var repo = new SessionDataRepository(TestDatabase.Contexts(DatabasePath), new RecordingAppLogger());
        var viewer = new Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel(
            () => [], action => { action(); return Task.CompletedTask; });
        var plot = viewer.BuildSessionPlot(repo, new LoggingSession(SessionId, "Session"), CancellationToken.None);

        Assert.NotNull(plot);
        var tracker = plot.Value.model.Series.OfType<LineSeries>().Single(s => s.Title == "AI0").TrackerFormatString;
        var expected = twoDevices
            ? $"{{0}} ({Daqifi.Desktop.Device.DeviceLabels.ForStored("Nq1", "SERIAL-A")})\n"
            : "{0}\n";
        Assert.StartsWith(expected, tracker);
        Assert.DoesNotContain("Device ", tracker);

        if (!twoDevices) { return; }
        viewer.SessionPlotModel = plot.Value.model;
        foreach (var chip in plot.Value.channels) { viewer.ViewerChannels.Add(chip); }
        var ai1 = viewer.ViewerChannels.Single(c => c.ChannelName == "AI1");
        viewer.ToggleViewerChannelCommand.Execute(ai1);

        Assert.False(ai1.ActualSeries.IsVisible);
        var ai0 = viewer.ViewerChannels.Single(c => c.ChannelName == "AI0").ActualSeries;
        Assert.True(ai0.IsVisible);
        Assert.StartsWith(expected, ((LineSeries)ai0).TrackerFormatString);
    }

    /// <summary>
    /// #1178: the phone viewer drew same-colour traces all solid. It now gives them the dash
    /// patterns of the desktop Logged Data plot (#1090), across two devices too, and each chip
    /// shows the pattern of its own trace. Every seeded sample has the same colour.
    /// </summary>
    [Fact]
    public void Mobile_viewer_dashes_same_colour_traces_as_the_desktop_does()
    {
        SeedSession();
        SeedSamples("AI0", count: 10, value: i => i);
        SeedSamples("AI1", count: 10, value: i => i);
        SeedSamples("AI0", count: 10, value: i => i, serial: "SERIAL-B");

        var repo = new SessionDataRepository(TestDatabase.Contexts(DatabasePath), new RecordingAppLogger());
        var viewer = new Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel(
            () => [], action => { action(); return Task.CompletedTask; });
        var plot = viewer.BuildSessionPlot(repo, new LoggingSession(SessionId, "Session"), CancellationToken.None);
        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));

        Assert.NotNull(plot);
        var phone = plot.Value.channels;
        Assert.Equal(3, phone.Count);
        Assert.Equal(3, phone.Select(c => string.Join(",", c.ActualSeries.Dashes ?? [])).Distinct().Count());
        foreach (var chip in phone)
        {
            var desktop = logger.LegendItems.Single(i => i.DeviceSerialNo == chip.DeviceSerialNo && i.ChannelName == chip.ChannelName);
            Assert.Equal(desktop.ActualSeries.Dashes, chip.ActualSeries.Dashes);
            Assert.Equal(chip.ActualSeries.Dashes, chip.TraceDashes?.ToArray());
        }
        Assert.Null(phone.Single(c => c.DeviceSerialNo == "SERIAL-A" && c.ChannelName == "AI0").ActualSeries.Dashes);
    }

    /// <summary>The zoom buttons of the time axis keep the middle of the view, and the plot draws the new range.</summary>
    [Fact]
    public void The_time_zoom_buttons_keep_the_middle_of_the_view()
    {
        SeedSession();
        SeedSamples("AI0", count: 1_000, value: i => i);
        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));
        ZoomTime(logger, 400, 600);

        Draw(logger);
        logger.ZoomInXCommand.Execute(null);

        var time = Axis(logger, PlotModelFactory.TIME_AXIS_KEY);
        Assert.Equal(420, time.ActualMinimum, 6);
        Assert.Equal(580, time.ActualMaximum, 6);
        // One more point on each side, so that the line goes to the edge of the plot.
        Assert.Equal((419, 581), DrawnRange(logger));

        Draw(logger);
        logger.ZoomOutXCommand.Execute(null);

        Assert.Equal(400, time.ActualMinimum, 6);
        Assert.Equal(600, time.ActualMaximum, 6);
        Assert.Equal((399, 601), DrawnRange(logger));
    }

    [Fact]
    public void The_value_zoom_buttons_keep_the_middle_of_the_view_and_the_time_range()
    {
        SeedSession();
        SeedSamples("AI0", count: 1_000, value: i => i);
        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));
        ZoomTime(logger, 400, 600);
        var value = Axis(logger, PlotModelFactory.ANALOG_AXIS_KEY);
        value.Zoom(0, 100);

        Draw(logger);
        logger.ZoomInYCommand.Execute(null);

        Assert.Equal(10, value.ActualMinimum, 6);
        Assert.Equal(90, value.ActualMaximum, 6);

        Draw(logger);
        logger.ZoomOutYCommand.Execute(null);

        Assert.Equal(0, value.ActualMinimum, 6);
        Assert.Equal(100, value.ActualMaximum, 6);
        Assert.Equal(400, Axis(logger, PlotModelFactory.TIME_AXIS_KEY).ActualMinimum);
        Assert.Equal(600, Axis(logger, PlotModelFactory.TIME_AXIS_KEY).ActualMaximum);
    }

    /// <summary>
    /// The plotted points of a zoomed plot are only those of the view, so a reset that took its range
    /// from them would stay zoomed in. It goes back to the whole recording: from the first sample of any
    /// channel to the last one of any channel.
    /// </summary>
    [Fact]
    public void Reset_zoom_shows_the_whole_recording_of_all_channels()
    {
        SeedSession();
        SeedSamples("AI0", count: 1_000, value: i => i);
        SeedSamples("AI1", count: 500, value: i => i, atMs: i => 1_000 + i);
        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));
        ZoomTime(logger, 400, 600);
        Axis(logger, PlotModelFactory.ANALOG_AXIS_KEY).Zoom(0, 100);
        logger.OnMinimapViewportChanged();
        Assert.Equal((399, 601), DrawnRange(logger));

        logger.ResetZoomCommand.Execute(null);
        ((IPlotModel)logger.PlotModel).Update(true);

        var time = Axis(logger, PlotModelFactory.TIME_AXIS_KEY);
        Assert.Equal(0, time.ActualMinimum);
        Assert.Equal(1_499, time.ActualMaximum);
        Assert.Equal((0, 999), DrawnRange(logger));
        // The value axis fits the data again.
        Assert.True(Axis(logger, PlotModelFactory.ANALOG_AXIS_KEY).ActualMaximum >= 999);
    }

    /// <summary>The zoom buttons take the middle of the view from the size of the drawn plot.</summary>
    private static void Draw(DatabaseLogger logger) =>
        SvgExporter.ExportToString(logger.PlotModel, 1200, 500, isDocument: false);

    private static Axis Axis(DatabaseLogger logger, string key) => logger.PlotModel.Axes.Single(a => a.Key == key);

    /// <summary>The times of the first and the last point that the plot has for AI0.</summary>
    private static (double First, double Last) DrawnRange(DatabaseLogger logger)
    {
        var points = Assert.IsAssignableFrom<IEnumerable<DataPoint>>(((LineSeries)Item(logger, "AI0").ActualSeries).ItemsSource).ToList();
        return (points[0].X, points[^1].X);
    }

    private static string AnalogTitle(DatabaseLogger logger) =>
        logger.PlotModel.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY).Title;

    /// <summary>A session recorded before the channels were stored is taken as volts, as the plot takes it.</summary>
    [Fact]
    public void A_session_with_no_recorded_channels_is_taken_as_volts()
    {
        SeedSession();
        SeedSamples("AI0", count: 10, value: i => i);

        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));
        ZoomTime(logger, 0, 9);
        logger.RefreshVisibleRangeStats();

        Assert.Equal(RecordedChannel.VOLTS, Item(logger, "AI0").VisibleStats.Unit);
    }

    [Fact]
    public void A_raw_counts_session_writes_counts()
    {
        SeedSession();
        SeedSamples("AI0", count: 10, value: i => 2000 + i);

        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session") { AnalogValuesAreRawCounts = true }.AsStored(DatabasePath));
        ZoomTime(logger, 0, 9);
        logger.RefreshVisibleRangeStats();

        Assert.Equal(DatabaseLogger.RAW_COUNTS_STATS_UNIT, Item(logger, "AI0").VisibleStats.Unit);
        Assert.Equal("2009", Item(logger, "AI0").VisibleStats.MaxText);
        Assert.Equal("counts", Item(logger, "AI0").StatsRowUnit);
        Assert.Equal("Analog (raw counts)", AnalogTitle(logger));
    }

    [Fact]
    public void Recording_gaps_break_the_detail_overview_and_zoom_but_not_the_statistics()
    {
        SeedSession();
        SeedRecordedChannels();
        // The four 1 kHz bursts recorded on a Nyquist 1 in #1065, rounded to ms.
        SeedSamples("AI0", 505, i => i, atMs: i => i switch
        {
            < 198 => i,
            < 300 => i + 5_052,
            < 403 => i + 20_104,
            _ => i + 25_155
        });
        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));

        static DataPoint[] Displayed(PlotModel model) =>
            Assert.IsAssignableFrom<IEnumerable<DataPoint>>(Assert.IsAssignableFrom<LineSeries>(Assert.Single(model.Series)).ItemsSource).ToArray();
        var detail = Displayed(logger.PlotModel);
        Assert.Equal(505 + 3, detail.Length);
        Assert.Equal(detail, Displayed(logger.MinimapPlotModel));
        Assert.Equal([197, 5_351, 20_506], Edges(-1));
        Assert.Equal([5_250, 20_404, 25_558], Edges(1));
        double[] Edges(int offset) => Enumerable.Range(0, detail.Length)
            .Where(i => double.IsNaN(detail[i].X)).Select(i => detail[i + offset].X).ToArray();

        ZoomTime(logger, 0, 25_659);
        logger.RefreshVisibleRangeStats();
        var stats = Item(logger, "AI0").VisibleStats;
        Assert.Equal(505, logger.CurrentSessionSampleCount);
        Assert.Equal(505, stats.Count);
        Assert.Equal(0, stats.NonFiniteCount);
        Assert.Equal(252, stats.Mean);

        // Range lookup pads the viewport with a point on either side for continuity. Those
        // two real points must never form a line across a viewport wholly inside the hole.
        ZoomTime(logger, 6_000, 18_000);
        logger.OnMinimapViewportChanged();
        var zoom = Displayed(logger.PlotModel);
        Assert.Equal(3, zoom.Length);
        Assert.True(double.IsNaN(zoom[1].X));
        logger.RefreshVisibleRangeStats();
        Assert.Equal(0, Item(logger, "AI0").VisibleStats.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15_000)]
    public void Min_max_reduction_preserves_real_breaks_without_inventing_them(int holeMs)
    {
        SeedSession();
        SeedRecordedChannels();
        const int count = SessionDataRepository.INITIAL_LOAD_POINTS + 10;
        SeedSamples("AI0", count, i => i % 7, atMs: i => i < count / 2 ? i : i + holeMs);
        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));

        foreach (var plot in new[] { logger.PlotModel, logger.MinimapPlotModel })
        {
            var points = Assert.IsAssignableFrom<IEnumerable<DataPoint>>(Assert.IsAssignableFrom<LineSeries>(Assert.Single(plot.Series)).ItemsSource).ToList();
            Assert.InRange(points.Count, 2, 4001);
            Assert.Equal(holeMs == 0 ? 0 : 1, points.Count(p => double.IsNaN(p.X)));
            if (holeMs > 0)
            {
                var i = points.FindIndex(p => double.IsNaN(p.X));
                Assert.True(points[i - 1].X < count / 2 && points[i + 1].X >= count / 2 + holeMs);
            }
        }
        ZoomTime(logger, 0, count + holeMs);
        logger.RefreshVisibleRangeStats();
        var stats = Item(logger, "AI0").VisibleStats;
        Assert.False(stats.IsExact);
        Assert.Equal(0, stats.NonFiniteCount);
    }

    [Theory]
    [InlineData(505)]
    [InlineData(320_000)] // Above the Phase 1 cap, with >100 rows per nonempty seek window.
    public void A_legacy_requested_rate_above_the_actual_rate_preserves_the_trace_and_the_hole(int count)
    {
        SeedSession();
        SeedMetadata(22_000);
        // #980: the device actually ran at 3518 Hz. The requested rate would flag every pair.
        const double period = 1000.0 / 3518;
        const int holeMs = 15_000;
        SeedSamples("AI0", count, i => i % 7, atMs: i => i * period + (i < count / 2 ? 0 : holeMs));
        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session").AsStored(DatabasePath));

        foreach (var plot in new[] { logger.PlotModel, logger.MinimapPlotModel })
        {
            var line = Assert.IsAssignableFrom<LineSeries>(Assert.Single(plot.Series));
            var points = Assert.IsAssignableFrom<IEnumerable<DataPoint>>(line.ItemsSource).ToList();
            var split = points.FindIndex(p => double.IsNaN(p.X));
            Assert.Equal(1, points.Count(p => double.IsNaN(p.X)));
            Assert.InRange(split, 2, points.Count - 3);
            Assert.True(points[split - 1].X < count / 2 * period);
            Assert.True(points[split + 1].X >= count / 2 * period + holeMs - 0.0001);
        }
    }

    #region Helpers

    private void SeedRecordedChannels(params RecordedChannel[] channels) => SeedMetadata(1000, channels);

    private void SeedMetadata(int frequencyHz, params RecordedChannel[] channels)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
        {
            LoggingSessionID = SessionId,
            DeviceSerialNo = "SERIAL-A",
            DeviceName = "Nq1",
            SamplingFrequencyHz = frequencyHz,
            Channels = SessionDeviceMetadata.SerializeChannels(channels)
        });
        context.SaveChanges();
    }

    private DatabaseLogger Logger()
    {
        var logger = new DatabaseLogger(TestDatabase.Contexts(DatabasePath));
        return logger;
    }

    private static bool CompleteFlag(DatabaseLogger logger) =>
        (bool)typeof(DatabaseLogger)
            .GetField("_sessionPointsComplete", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(logger)!;

    private static LoggedSeriesLegendItem Item(DatabaseLogger logger, string channel) =>
        logger.LegendItems.Single(i => i.ChannelName == channel);

    /// <summary>Sets the time axis to [<paramref name="min"/>, <paramref name="max"/>] ms, as a zoom would.</summary>
    private static void ZoomTime(DatabaseLogger logger, double min, double max)
    {
        var axis = logger.PlotModel.Axes.Single(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
        axis.Zoom(min, max);
        ((IPlotModel)logger.PlotModel).Update(true);
        Assert.Equal(min, axis.ActualMinimum);
        Assert.Equal(max, axis.ActualMaximum);
    }

    private void SeedSession()
    {
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);

        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO Sessions (ID, SessionStart, Name) VALUES ($id, $start, 'Session')";
        insert.Parameters.AddWithValue("$id", SessionId);
        insert.Parameters.AddWithValue("$start", "2026-01-01 00:00:00");
        insert.ExecuteNonQuery();
    }

    /// <summary>One sample per millisecond from the session origin unless explicit times are supplied.</summary>
    private void SeedSamples(string channel, int count, Func<int, double> value, ChannelType type = ChannelType.Analog,
        Func<int, double>? atMs = null, string serial = "SERIAL-A")
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            "INSERT INTO Samples (LoggingSessionID, ChannelName, DeviceName, DeviceSerialNo, Color, Type, Value, TimestampTicks) " +
            "VALUES ($session, $channel, 'Nq1', $serial, '#FFD32F2F', $type, $value, $ticks)";
        insert.Parameters.AddWithValue("$session", SessionId);
        insert.Parameters.AddWithValue("$serial", serial);
        insert.Parameters.AddWithValue("$channel", channel);
        insert.Parameters.AddWithValue("$type", (int)type);
        var valueParam = insert.Parameters.Add("$value", SqliteType.Real);
        var ticksParam = insert.Parameters.Add("$ticks", SqliteType.Integer);
        for (var i = 0; i < count; i++)
        {
            valueParam.Value = value(i);
            ticksParam.Value = T0 + (long)Math.Round((atMs?.Invoke(i) ?? i) * TimeSpan.TicksPerMillisecond);
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    #endregion
}
