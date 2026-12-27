using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #1450: the import of a CSV export stored no sample rate, so the session list showed none, and
/// the plot drew a line across a time with no readings. Each test exports a session with the production
/// exporter, imports the file, and reads the new session again from the database, as Logged Data does.
/// </summary>
public sealed class CsvImportSampleRateTests : IDisposable
{
    private const int SourceId = 1;
    private const int Rows = 90;
    private const int GapAfter = 44; // The end of a window of 3 rows, so an averaged file has the gap too.
    private static readonly DateTime Start = new(2026, 12, 17, 9, 30, 0, DateTimeKind.Unspecified);

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "csv-rate-1450-" + Guid.NewGuid().ToString("N"));

    private readonly RecordingAppLogger _log = new();

    public CsvImportSampleRateTests()
    {
        Directory.CreateDirectory(_root);
        DatabaseMigrator.ApplyMigrations(Contexts(), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private string DatabasePath => Path.Combine(_root, "DAQiFiDatabase.db");

    private IDbContextFactory<LoggingContext> Contexts() => TestDatabase.Contexts(DatabasePath);

    /// <summary>The recording is 100 Hz and stops for 1 s. An average of 3 rows is a file of 33 Hz.</summary>
    [Theory]
    [InlineData(false, 1, 100, "100 Hz")]
    [InlineData(true, 1, 100, "100 Hz")]
    [InlineData(false, 3, 33, "33 Hz")]
    [InlineData(true, 3, 33, "33 Hz")]
    public async Task The_session_has_the_rate_and_a_break_at_the_gap(bool relativeTime, int average, int expectedHz, string shown)
    {
        Seed(new Device("9090539562006014104", null, StepMs: 10));

        var result = await Import(Export(relativeTime, average));

        Assert.Equal(shown, result.Session.FrequencyDisplay);
        var (rates, breaks) = Reopen(result.Session.ID);
        Assert.Equal([expectedHz], rates.Values);
        Assert.Equal([(GapAfter + 1) / average], breaks.Values);
        Assert.Empty(_log.Warnings);
    }

    /// <summary>The rows of the two devices are mixed in the file. A row of one is no time point of the other.</summary>
    [Fact]
    public async Task Each_of_two_devices_has_its_own_rate_and_break()
    {
        Seed(new Device("9090539562006014104", "Kiln rig", StepMs: 10), new Device("9090539562006014105", "Pump", StepMs: 25));

        var result = await Import(Export());

        var (rates, breaks) = Reopen(result.Session.ID);
        Assert.Equal(new Dictionary<string, int> { ["Kiln rig"] = 100, ["Pump"] = 40 }, rates);
        Assert.Equal(new Dictionary<string, int> { ["Kiln rig"] = GapAfter + 1, ["Pump"] = GapAfter + 1 }, breaks);
        Assert.Equal("Kiln rig: 100 Hz · Pump: 40 Hz", result.Session.FrequencyDisplay);
    }

    /// <summary>Digital readings between the analog ones do not change the rate, as in an SD import.</summary>
    [Fact]
    public async Task A_digital_reading_between_two_analog_ones_is_no_time_point()
    {
        Seed(new Device("9090539562006014104", null, StepMs: 10, DigitalBetween: true));

        var result = await Import(Export());

        Assert.Equal([100], Reopen(result.Session.ID).Rates.Values);
    }

    /// <summary>A file with only digital channels has the rate of those.</summary>
    [Fact]
    public async Task A_digital_only_file_has_a_rate()
    {
        Seed(new Device("9090539562006014104", null, StepMs: 10, Type: ChannelType.Digital));

        var result = await Import(Export());

        Assert.Equal([100], Reopen(result.Session.ID).Rates.Values);
    }

    /// <summary>
    /// Irregular times give no rate: a wrong rate is worse than none. The relative time of an older export
    /// has milliseconds only, so a fast recording repeats a time. The import moves each repeated time by
    /// one tick, and those steps must not become a rate of 10 MHz.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Times_that_give_no_rate_store_none(bool repeated)
    {
        var path = Path.Combine(_root, "source.csv");
        var time = 0;
        File.WriteAllLines(path,
        [
            $"{CsvExportFile.RelativeTimeHeader},AI0 (V)",
            .. Enumerable.Range(0, 200).Select(i =>
            {
                time += repeated ? (i % 22 == 0 ? 1 : 0) : (i % 2 == 0 ? 2 : 5);
                return FormattableString.Invariant($"{time / 1000.0:F3},{i}");
            }),
        ]);

        var result = await Import(path);

        Assert.Equal(200, result.SamplesImported);
        Assert.False(result.Session.HasFrequencyDisplay);
        var (rates, breaks) = Reopen(result.Session.ID);
        Assert.Equal([0], rates.Values);
        Assert.Equal([-1], breaks.Values);
    }

    /// <summary>An import that stops keeps the rows it committed, and their rate, as an SD import does.</summary>
    [Fact]
    public async Task An_import_that_stops_keeps_the_rate()
    {
        var path = Path.Combine(_root, "source.csv");
        File.WriteAllLines(path,
            ["Time,AI0 (V)", .. Enumerable.Range(0, SdCardSessionImporter.BatchSize * 2).Select(i => $"{Start.AddMilliseconds(i * 10):O}+00:00,{i}")]);
        using var stop = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Importer().ImportFromFileAsync(path, new InlineProgress(stop.Cancel), stop.Token));

        using var context = Contexts().CreateDbContext();
        Assert.Equal(100, Assert.Single(context.SessionDeviceMetadata.AsNoTracking()).SamplingFrequencyHz);
    }

    #region Helpers

    private sealed record Device(
        string Serial, string? Label, int StepMs, bool DigitalBetween = false, ChannelType Type = ChannelType.Analog);

    /// <summary>A recording of <see cref="Rows"/> readings per device, 1 s later after the first half.</summary>
    private void Seed(params Device[] devices)
    {
        using var context = Contexts().CreateDbContext();
        context.Sessions.Add(new LoggingSession(SourceId, "Source")
        {
            SessionStart = Start,
            DeviceMetadata = [.. devices.Select(d => new SessionDeviceMetadata
            {
                DeviceSerialNo = d.Serial, DeviceName = "Nq1", DeviceLabel = d.Label, SamplingFrequencyHz = 1000 / d.StepMs,
            })],
        });
        foreach (var device in devices)
        {
            for (var i = 0; i < Rows; i++)
            {
                var time = Start.AddMilliseconds(i * device.StepMs + (i > GapAfter ? 1000 : 0));
                // Two channels in each row: a row is one time point.
                var prefix = device.Type == ChannelType.Analog ? "AI" : "DIO";
                context.Samples.Add(Sample(device, prefix + "0", device.Type, time, i % 2));
                context.Samples.Add(Sample(device, prefix + "1", device.Type, time, i % 2));
                if (device.DigitalBetween)
                {
                    context.Samples.Add(Sample(device, "DIO2", ChannelType.Digital, time.AddMilliseconds(3), i % 2));
                }
            }
        }

        context.SaveChanges();
    }

    private static DataSample Sample(Device device, string channel, ChannelType type, DateTime time, double value) => new()
    {
        LoggingSessionID = SourceId, DeviceName = "Nq1", DeviceSerialNo = device.Serial, ChannelName = channel,
        Type = type, Color = "#FF0288D1", TimestampTicks = time.Ticks, Value = value,
    };

    private string Export(bool relativeTime = false, int average = 1)
    {
        var path = Path.Combine(_root, "source.csv");
        var exporter = new OptimizedLoggingSessionExporter(Contexts()) { LocalZone = TimeZoneInfo.Utc };
        var session = new LoggingSession { ID = SourceId };
        Assert.True(average == 1
            ? exporter.ExportLoggingSession(session, path, relativeTime, null!, CancellationToken.None, 0, 1)
            : exporter.ExportAverageSamples(session, path, average, relativeTime, null!, CancellationToken.None, 0, 1));
        return path;
    }

    private SdCardSessionImporter Importer() =>
        new(Contexts(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log) { LocalZone = TimeZoneInfo.Utc };

    private async Task<SdCardImportResult> Import(string path)
    {
        var result = await Importer().ImportFromFileAsync(path);
        Assert.True(result.SessionPersisted, result.OutcomeGuidance);
        return result;
    }

    /// <summary>
    /// The rate of each device, found by the serial the samples have, and where its line has its first
    /// break: the index of the first reading after the gap, or -1.
    /// </summary>
    private (Dictionary<string, int> Rates, Dictionary<string, int> Breaks) Reopen(int sessionId)
    {
        var rates = new SessionDataRepository(Contexts(), _log).LoadSessionDeviceFrequency(sessionId);
        using var context = Contexts().CreateDbContext();
        var points = context.Samples.AsNoTracking().Where(s => s.LoggingSessionID == sessionId)
            .OrderBy(s => s.TimestampTicks).ToList()
            .GroupBy(s => (s.DeviceSerialNo, s.ChannelName))
            .ToDictionary(
                channel => channel.Key,
                channel => channel.Select(s => new DataPoint(s.TimestampTicks / 10_000 % 100_000_000, s.Value)).ToList());
        var gaps = LoggedPlotGaps.Find(points, rates);
        return (
            points.Keys.Select(key => key.DeviceSerialNo).Distinct().ToDictionary(serial => serial, serial => rates[serial]),
            points.GroupBy(channel => channel.Key.DeviceSerialNo).ToDictionary(
                device => device.Key,
                device => gaps.Apply(device.First().Key, device.First().Value).FindIndex(point => !point.IsDefined())));
    }

    private sealed class InlineProgress(Action onReport) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => onReport();
    }

    #endregion
}
