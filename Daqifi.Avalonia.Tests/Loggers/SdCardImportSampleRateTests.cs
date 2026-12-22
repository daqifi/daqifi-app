using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #1214: an imported SD session showed no sample rate on its row and in its header, where a
/// recorded session shows one. The import now stores the rate that the steps between the
/// timestamps of the log give, and 0 (not known) when they give none.
/// </summary>
public sealed class SdCardImportSampleRateTests : IDisposable
{
    private const int AnalogChannels = 2;
    private static readonly DateTime Start = new(2026, 12, 17, 18, 57, 44, DateTimeKind.Utc);

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-import-rate-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public SdCardImportSampleRateTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// The log of the issue has 2 ms between samples. The stored rate is 500 Hz, and the session that
    /// the import gives to the session list shows it at once, as a recorded session's row does.
    /// </summary>
    [Fact]
    public async Task An_import_with_2_ms_steps_stores_500_Hz()
    {
        var result = await Import(entries: 200, step: _ => TimeSpan.FromMilliseconds(2));

        Assert.Equal(500, StoredRate(result.Session.ID));
        Assert.Equal(500, Assert.Single(result.Session.DeviceMetadata).SamplingFrequencyHz);
        Assert.Equal("500 Hz", result.Session.FrequencyDisplay);
    }

    /// <summary>One sample has no step, so the rate is not known, and nothing shows a rate.</summary>
    [Fact]
    public async Task A_one_sample_import_stores_no_rate()
    {
        var result = await Import(entries: 1, step: _ => TimeSpan.FromMilliseconds(2));

        Assert.Equal(0, StoredRate(result.Session.ID));
        Assert.False(result.Session.HasFrequencyDisplay);
    }

    /// <summary>Steps that are not one rate store no rate: a wrong rate is worse than none.</summary>
    [Fact]
    public async Task An_import_with_irregular_steps_stores_no_rate()
    {
        var result = await Import(
            entries: 200, step: i => TimeSpan.FromMilliseconds(i % 2 == 0 ? 2 : 5));

        Assert.Equal(0, StoredRate(result.Session.ID));
        Assert.False(result.Session.HasFrequencyDisplay);
    }

    /// <summary>
    /// The plot finds the rate by the stored serial, and with it the break at a gap, so a log that states
    /// no serial needs a stored one too. With an empty one, a line went across the second with no
    /// readings (review of PR #1445).
    /// </summary>
    [Theory]
    [InlineData("777")]
    [InlineData(null)]
    public async Task A_reopened_import_has_its_rate_and_a_break_at_a_gap(string? serial)
    {
        var result = await Import(
            entries: 200, step: i => TimeSpan.FromMilliseconds(i == 100 ? 1000 : 2), serial);

        var rates = new SessionDataRepository(TestDatabase.Contexts(DatabasePath), new RecordingAppLogger())
            .LoadSessionDeviceFrequency(result.Session.ID);
        var points = StoredPoints(result.Session.ID);
        Assert.Equal(AnalogChannels, points.Count);
        var gaps = LoggedPlotGaps.Find(points, rates);
        Assert.All(points, channel =>
        {
            Assert.Equal(500, rates[channel.Key.Serial]);
            Assert.Equal(101, gaps.Apply(channel.Key, channel.Value).FindIndex(point => !point.IsDefined()));
        });
    }

    private Dictionary<(string Serial, string Channel), List<DataPoint>> StoredPoints(int sessionId)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return context.Samples.AsNoTracking().Where(s => s.LoggingSessionID == sessionId)
            .OrderBy(s => s.TimestampTicks).ToList()
            .GroupBy(s => (s.DeviceSerialNo, s.ChannelName))
            .ToDictionary(
                channel => channel.Key,
                channel => channel.Select(s => new DataPoint((s.TimestampTicks - Start.Ticks) / 10_000.0, s.Value)).ToList());
    }

    private async Task<SdCardImportResult> Import(int entries, Func<int, TimeSpan> step, string? serial = "777")
    {
        var importer = new SdCardSessionImporter(
            TestDatabase.Contexts(DatabasePath), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, new RecordingAppLogger(),
            new SdCardLogChannelStore(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME)));
        var result = await importer.ImportSessionAsync(
            new SdCardLogSession("log_20261217_185744.bin", Start, Config(serial), Log(entries, step)), null, CancellationToken.None);

        Assert.True(result.SessionPersisted, result.OutcomeGuidance);
        return result;
    }

    private int StoredRate(int sessionId)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return Assert.Single(context.SessionDeviceMetadata.AsNoTracking().Where(m => m.LoggingSessionID == sessionId))
            .SamplingFrequencyHz;
    }

    private static SdCardDeviceConfiguration Config(string? serial) => new()
    {
        AnalogPortCount = AnalogChannels,
        DigitalPortCount = 0,
        TimestampFrequencyHz = 0,
        DeviceSerialNumber = serial,
        DevicePartNumber = "Nq1",
        FirmwareVersion = null,
        CalibrationValues = null,
    };

    /// <summary><paramref name="count"/> entries in volts; <paramref name="step"/> is the time after entry i.</summary>
    private static async IAsyncEnumerable<SdCardLogEntry> Log(int count, Func<int, TimeSpan> step)
    {
        int[] channels = [.. Enumerable.Range(0, AnalogChannels)];
        var timestamp = Start;
        for (var i = 0; i < count; i++)
        {
            yield return new SdCardLogEntry
            {
                Timestamp = timestamp,
                AnalogValues = [.. channels.Select(k => i * 0.01 + k)],
                AnalogChannelNumbers = channels,
                DigitalData = 0,
                AnalogTimestamps = null,
                SourceAnalogValueUnit = SdCardAnalogValueUnit.Volts,
            };
            timestamp += step(i);
        }

        await Task.CompletedTask;
    }
}
