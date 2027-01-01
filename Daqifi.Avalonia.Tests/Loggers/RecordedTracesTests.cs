using System.Text.Json;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using OxyPlot.Series;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>The desktop's Logged Data pane and the phone's viewer show one recording with the same traces.</summary>
public sealed class RecordedTracesTests : IDisposable
{
    private const string Red = "#FFD32F2F";
    private static readonly long Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-recorded-traces-").FullName;
    private readonly string _database;

    public RecordedTracesTests()
    {
        _database = Path.Combine(_directory, "test.db");
        using var context = TestDatabase.Contexts(_database).CreateDbContext();
        context.Database.Migrate();
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private sealed record Shown(
        string Name, string Device, OxyColor Color, string Dashes, string? Unit, string? DeviceLabel, string Axis, string Tracker);

    [Fact]
    public void Both_viewers_show_a_recording_of_two_boards_with_the_same_traces()
    {
        Insert("S1", "Bench", new RecordedChannel("Oven", "AI0", Scaled: true, Unit: "°C"), new RecordedChannel("AI1", "AI1", Scaled: false));
        Insert("S2", null, new RecordedChannel("AI0", "AI0", Scaled: true), new RecordedChannel("DIO0", "DIO0", Scaled: false));
        AddSamples([("S1", "Oven", 21), ("S1", "AI1", 1), ("S2", "AI0", 2), ("S2", "DIO0", 1)], times: 5);

        var (desktop, desktopAxis) = OnDesktop();
        var (phone, phoneAxis) = OnPhone();

        Assert.Equal(4, desktop.Count);
        Assert.Equal(desktop.ToHashSet(), phone.ToHashSet());
        Assert.Equal(desktopAxis, phoneAxis);

        var oven = phone.Single(trace => trace.Name == "Oven");
        Assert.Equal("°C", oven.Unit);
        Assert.Contains("Bench", oven.Tracker);
        // Two boards can both have an "AI0", so each entry of the phone's legend says its board.
        Assert.Contains("Oven, Bench", OpenOnPhone().Legend.Select(item => item.SpokenName));
        Assert.All(OpenOnPhone().Legend, item => Assert.True(item.NamesDevice));
        // All have one colour, so the lines of the analog traces differ.
        var analog = phone.Where(trace => trace.Axis == PlotModelFactory.ANALOG_AXIS_KEY).ToList();
        Assert.Equal(analog.Count, analog.Select(trace => trace.Dashes).Distinct().Count());
    }

    [Fact]
    public void Only_the_desktop_names_the_board_of_a_recording_that_has_one()
    {
        Insert("S1", "Bench", new RecordedChannel("AI0", "AI0", Scaled: false));
        AddSamples([("S1", "AI0", 1)], times: 5);

        Assert.Contains("Bench", Assert.Single(OnDesktop().Traces).Tracker);
        Assert.Equal(PlotModelFactory.TrackerFormat(null), Assert.Single(OnPhone().Traces).Tracker);
        var entry = Assert.Single(OpenOnPhone().Legend);
        Assert.False(entry.NamesDevice);
        Assert.Equal("AI0", entry.SpokenName);
    }

    /// <summary>Beside the rates of two boards, a phone had room for "Sessi…" only.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void The_rates_of_several_boards_get_a_line_below_the_name(int boards, bool expected)
    {
        for (var i = 0; i < boards; i++) { Insert($"S{i}", null, new RecordedChannel("AI0", "AI0", Scaled: false)); }
        var viewer = new LoggedSessionsMobileViewModel(static () => [], static action => { action(); return Task.CompletedTask; });

        using var context = TestDatabase.Contexts(_database).CreateDbContext();
        viewer.ViewerRate = context.Sessions.Include(session => session.DeviceMetadata).Single().FrequencyDisplay;

        Assert.True(viewer.HasViewerRate);
        Assert.Equal(expected, viewer.ViewerHasSeveralRates);
    }

    /// <summary>The first rows have the value 1, and the extremes come after all the rows of the first read.</summary>
    [Fact]
    public void Both_viewers_show_the_extremes_of_a_large_recording_whose_samples_have_one_time()
    {
        Insert("S1", null, new RecordedChannel("AI0", "AI0", Scaled: false));
        AddSamples([("S1", "AI0", 1)], times: SessionDataRepository.INITIAL_LOAD_POINTS + 10, tickStep: 0);
        AddSamples([("S1", "AI0", -5), ("S1", "AI0", 7)], times: 1);

        using var logger = new DatabaseLogger(TestDatabase.Contexts(_database));
        logger.DisplayLoggingSession(Session());

        double[] extremes = [-5, 7];
        Assert.Equal(extremes, Values(logger.PlotModel));
        Assert.Equal(extremes, Values(OpenOnPhone().Model));
    }

    private static IEnumerable<double> Values(PlotModel model) =>
        ((IEnumerable<DataPoint>)Assert.Single(model.Series.OfType<LineSeries>()).ItemsSource).Select(point => point.Y).Order();

    private LoggingSession Session() => new LoggingSession(1, "Session 1").AsStored(_database);

    private (List<Shown> Traces, string? AnalogAxis) OnDesktop()
    {
        using var logger = new DatabaseLogger(TestDatabase.Contexts(_database));
        logger.DisplayLoggingSession(Session());
        return Read(logger.PlotModel, logger.LegendItems);
    }

    private (List<Shown> Traces, string? AnalogAxis) OnPhone()
    {
        var (model, legend) = OpenOnPhone();
        return Read(model, legend);
    }

    private (PlotModel Model, List<LoggedSeriesLegendItem> Legend) OpenOnPhone()
    {
        var viewer = new LoggedSessionsMobileViewModel(static () => [], static action => { action(); return Task.CompletedTask; });
        var repository = new SessionDataRepository(TestDatabase.Contexts(_database), new RecordingAppLogger());
        var built = viewer.BuildSessionPlot(repository, Session(), CancellationToken.None)!.Value;
        return (built.model, built.channels);
    }

    private static (List<Shown> Traces, string? AnalogAxis) Read(PlotModel model, IEnumerable<LoggedSeriesLegendItem> legend) => (
        [.. legend.Select(item =>
        {
            var line = (ChannelLineSeries)item.ActualSeries;
            Assert.Contains(line, model.Series);
            return new Shown(item.ChannelName, item.DeviceSerialNo, line.Color, string.Join(" ", line.Dashes ?? []), item.Unit,
                item.DeviceLabel, line.YAxisKey, line.TrackerFormatString);
        })],
        model.Axes.Single(axis => axis.Key == PlotModelFactory.ANALOG_AXIS_KEY).Title);

    private void Insert(string serial, string? label, params RecordedChannel[] channels)
    {
        using var context = TestDatabase.Contexts(_database).CreateDbContext();
        if (!context.Sessions.Any()) { context.Sessions.Add(new LoggingSession(1, "Session 1")); }
        context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
        {
            LoggingSessionID = 1,
            DeviceSerialNo = serial,
            DeviceName = "Nq1",
            DeviceLabel = label,
            SamplingFrequencyHz = 1000,
            Channels = JsonSerializer.Serialize(channels.ToList())
        });
        context.SaveChanges();
    }

    private void AddSamples((string Serial, string Name, double Value)[] frame, int times, long tickStep = 10_000)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(_database));
        connection.Open();
        using var transaction = connection.BeginTransaction();
        foreach (var (serial, name, value) in frame)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText =
                "WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < $times) " +
                "INSERT INTO Samples (LoggingSessionID, ChannelName, DeviceName, DeviceSerialNo, Color, Type, Value, TimestampTicks) " +
                "SELECT 1, $name, 'Nq1', $serial, $color, $type, $value, $start + i * $step FROM n";
            insert.Parameters.AddWithValue("$times", times);
            insert.Parameters.AddWithValue("$name", name);
            insert.Parameters.AddWithValue("$serial", serial);
            insert.Parameters.AddWithValue("$color", Red);
            insert.Parameters.AddWithValue("$type", name.StartsWith("DIO", StringComparison.Ordinal) ? 0 : 1);
            insert.Parameters.AddWithValue("$value", value);
            insert.Parameters.AddWithValue("$start", Start);
            insert.Parameters.AddWithValue("$step", tickStep);
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }
}
