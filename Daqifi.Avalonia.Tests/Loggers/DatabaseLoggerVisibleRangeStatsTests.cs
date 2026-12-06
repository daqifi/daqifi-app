using System.Reflection;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using OxyPlot;
using OxyPlot.Axes;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// How <see cref="DatabaseLogger"/> feeds <see cref="VisibleRangeStats"/>: which points it reads, for
/// which series, over which range. Uses the synchronous-marshal seam described on
/// <c>DatabaseLoggerSessionOpenTests</c>, and a real (throwaway) SQLite session.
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
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session"));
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
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session"));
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
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session"));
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
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session"));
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
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session"));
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
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session"));
        Assert.True(Item(logger, "AI0").VisibleStats.IsPending);
        ZoomTime(logger, 0, 9);

        logger.RefreshVisibleRangeStats();

        Assert.Equal(RecordedChannel.VOLTS, Item(logger, "AI0").VisibleStats.Unit);
        Assert.EndsWith(" mV", Item(logger, "AI0").VisibleStats.MaxText);
        Assert.Null(Item(logger, "Temp").VisibleStats.Unit);
        Assert.Equal(RecordedChannel.DIGITAL_UNIT, Item(logger, "DIO0").VisibleStats.Unit);
    }

    /// <summary>A session recorded before the channels were stored is taken as volts, as the plot takes it.</summary>
    [Fact]
    public void A_session_with_no_recorded_channels_is_taken_as_volts()
    {
        SeedSession();
        SeedSamples("AI0", count: 10, value: i => i);

        using var logger = Logger();
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session"));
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
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session") { AnalogValuesAreRawCounts = true });
        ZoomTime(logger, 0, 9);
        logger.RefreshVisibleRangeStats();

        Assert.Equal(DatabaseLogger.RAW_COUNTS_STATS_UNIT, Item(logger, "AI0").VisibleStats.Unit);
        Assert.EndsWith(" counts", Item(logger, "AI0").VisibleStats.MaxText);
    }

    #region Helpers

    private void SeedRecordedChannels(params RecordedChannel[] channels)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
        {
            LoggingSessionID = SessionId,
            DeviceSerialNo = "SERIAL-A",
            DeviceName = "Nq1",
            SamplingFrequencyHz = 1000,
            Channels = SessionDeviceMetadata.SerializeChannels(channels)
        });
        context.SaveChanges();
    }

    private DatabaseLogger Logger()
    {
        var logger = new DatabaseLogger(TestDatabase.Contexts(DatabasePath));
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(logger, (Action<Action>)(action => action()));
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

    /// <summary>One sample per millisecond for <paramref name="count"/> ms, starting at the session origin.</summary>
    private void SeedSamples(string channel, int count, Func<int, double> value, ChannelType type = ChannelType.Analog)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            "INSERT INTO Samples (LoggingSessionID, ChannelName, DeviceName, DeviceSerialNo, Color, Type, Value, TimestampTicks) " +
            "VALUES ($session, $channel, 'Nq1', 'SERIAL-A', '#FFD32F2F', $type, $value, $ticks)";
        insert.Parameters.AddWithValue("$session", SessionId);
        insert.Parameters.AddWithValue("$channel", channel);
        insert.Parameters.AddWithValue("$type", (int)type);
        var valueParam = insert.Parameters.Add("$value", SqliteType.Real);
        var ticksParam = insert.Parameters.Add("$ticks", SqliteType.Integer);
        for (var i = 0; i < count; i++)
        {
            valueParam.Value = value(i);
            ticksParam.Value = T0 + i * TimeSpan.TicksPerMillisecond;
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    #endregion
}
