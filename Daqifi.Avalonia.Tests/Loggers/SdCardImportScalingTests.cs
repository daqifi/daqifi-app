using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Exporter;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #1345: the board writes raw counts to the card and does not know the SCALING of a channel,
/// so an import gave volts where a recording to the app gave the scaled value, and nothing said so.
/// The record that the app keeps of each log now has the scale expressions too.
/// </summary>
public sealed class SdCardImportScalingTests : IDisposable
{
    private const string FileName = "log_20261221_101500.bin";
    private const string Serial = "334"; // the serial SdCardCsvExportTests.WriteLog states
    private const string Scale = "x * 10 + 5";
    private const int TimePoints = 12;

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-scaling-1345-" + Guid.NewGuid().ToString("N"));

    private readonly RecordingAppLogger _log = new();
    private readonly SdCardLogChannelStore _store;

    public SdCardImportScalingTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
        _store = new SdCardLogChannelStore(StorePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");
    private string StorePath => Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME);

    #region The import

    /// <summary>
    /// The issue's case. AI0 has the values that a live recording of the same volts has, with the
    /// same mark, so no unit; AI1 stays in volts. The device's own scaling at the time of the import
    /// is another one, and is not used.
    /// </summary>
    [Fact]
    public async Task An_import_uses_the_scale_of_the_recording()
    {
        Record(new() { [0] = Scale });
        var device = Device(scaleNow: "x * 1000");

        var result = await Importer().ImportFromDeviceAsync(device, FileName);

        Assert.Equal(string.Empty, result.OutcomeGuidance);
        Assert.Equal(TimePoints * 2, result.SamplesImported);
        Assert.Equal(Volts(0).Select(LiveValue), ValuesOf(result, "AI0"));
        Assert.Equal(Volts(1), ValuesOf(result, "AI1"));
        Assert.Equal(
            [new RecordedChannel("AI0", "AI0", Scaled: true), new RecordedChannel("AI1", "AI1", Scaled: false)],
            ListOf(result.Session.ID));

        double LiveValue(double volts)
        {
            var live = new AnalogChannel(device, new CoreAnalogChannel(0)) { ScaleExpression = Scale, IsScalingActive = true };
            live.ActiveSample = new DataSample { Value = volts };
            return live.ActiveSample!.Value;
        }
    }

    /// <summary>
    /// With no record, or a record from before the app kept the scaling, today's expression is not
    /// used, and the user is told, but only when a channel of the device applies a scale.
    /// </summary>
    [Theory]
    [InlineData(false, Scale, true, true)]
    [InlineData(false, Scale, false, false)]
    [InlineData(false, "x * * 2", true, false)]
    [InlineData(true, Scale, true, true)]
    [InlineData(true, Scale, false, false)]
    public async Task With_no_known_scale_the_values_stay_volts_and_the_user_is_told(
        bool oldRecord, string scaleNow, bool scalingOn, bool told)
    {
        if (oldRecord)
        {
            File.WriteAllText(StorePath, $"{Serial}\t{FileName}\t0,1\t\n");
        }

        var result = await Importer().ImportFromDeviceAsync(Device(scaleNow, scalingOn), FileName);

        Assert.Equal(Volts(0), ValuesOf(result, "AI0"));
        Assert.All(ListOf(result.Session.ID), channel => Assert.False(channel.Scaled));
        Assert.Equal(told, result.OutcomeGuidance.Contains(SdCardImportGuidance.NoRecordOfScaling, StringComparison.Ordinal));
        Assert.Equal(told, result.GuidanceNamesFile);
    }

    /// <summary>The record says that nothing was scaled, so scaling that is on now is no news.</summary>
    [Fact]
    public async Task A_recording_with_scaling_off_says_nothing()
    {
        Record([]);

        var result = await Importer().ImportFromDeviceAsync(Device(Scale), FileName);

        Assert.Equal(Volts(0), ValuesOf(result, "AI0"));
        Assert.Equal(string.Empty, result.OutcomeGuidance);
    }

    /// <summary>A record of another size cannot be of this log, so its scale and names are not used.</summary>
    [Fact]
    public async Task The_scale_of_a_record_that_does_not_fit_is_not_used()
    {
        _store.Record(Serial, FileName, new SdCardLogChannels(
            [0], [], new Dictionary<int, string> { [0] = Scale }, new Dictionary<string, string> { ["AI0"] = "Motor temp" }));

        var result = await Importer().ImportFromDeviceAsync(Device(Scale), FileName);

        Assert.Equal(Volts(0), ValuesOf(result, "AI0"));
        Assert.Contains(SdCardImportGuidance.NoRecordOfScaling, result.OutcomeGuidance, StringComparison.Ordinal);
    }

    /// <summary>A recorded expression that the app refuses is not used, and the user is told.</summary>
    [Fact]
    public async Task A_refused_recorded_scale_is_not_used()
    {
        Record(new() { [0] = "x * * 2" });

        var result = await Importer().ImportFromDeviceAsync(Device(), FileName);

        Assert.Equal(Volts(0), ValuesOf(result, "AI0"));
        Assert.Equal(SdCardImportGuidance.RecordedScalingNotUsed, result.OutcomeGuidance);
        Assert.Single(_log.Warnings, w => w.Contains("scale expression of AI0 was refused", StringComparison.Ordinal));
    }

    /// <summary>An expression is for volts. Raw counts (#801) keep their value and their label.</summary>
    [Fact]
    public async Task Raw_counts_are_not_scaled()
    {
        Record(new() { [0] = Scale });

        var result = await Importer().ImportFromDeviceAsync(Device(fullScaleCount: 0), FileName);

        Assert.Equal(1000, ValuesOf(result, "AI0")[0]);
        Assert.All(ListOf(result.Session.ID), channel => Assert.False(channel.Scaled));
        Assert.Contains(SdCardImportGuidance.CalibrationUnknownRawCounts, result.OutcomeGuidance, StringComparison.Ordinal);
        Assert.Contains(SdCardImportGuidance.RecordedScalingNotUsed, result.OutcomeGuidance, StringComparison.Ordinal);

        // All readings are in the app, so a note about their unit does not make the import partial.
        Assert.Equal("Import Complete", SdCardImportReport.DescribeImport(FileName, result).Title);
        Assert.Equal("Import Complete", ImportAllOf(result).Title);
    }

    /// <summary>
    /// A log with raw counts and volts, and no calibration, keeps only the unit it starts in: a column
    /// must not have both (review of PR #1350). The other unit starts after a batch is committed.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_log_with_two_units_keeps_the_unit_it_starts_in(bool rawFirst)
    {
        const int first = SdCardSessionImporter.BatchSize + 10;
        var log = new SdCardLogSession(FileName, DateTime.UtcNow, null, Mixed());

        var result = await Importer().ImportSessionAsync(
            log, progress: null, CancellationToken.None,
            new SdCardSessionImporter.ImportChannelHints(Scales: new Dictionary<int, string> { [0] = Scale }));

        Assert.Equal(Enumerable.Repeat(rawFirst ? 1000.0 : 25.0, first), ValuesOf(result, "AI0"));
        Assert.Equal(!rawFirst, Assert.Single(ListOf(result.Session.ID)).Scaled);
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        Assert.Equal(rawFirst, context.Sessions.Single(s => s.ID == result.Session.ID).AnalogValuesAreRawCounts);
        Assert.Contains(SdCardImportGuidance.OtherUnitLeftOut, result.OutcomeGuidance, StringComparison.Ordinal);
        Assert.True(result.GuidanceNamesFile);
        AssertUserIsToldToKeepTheFile(result, "20 readings in another unit");

        async IAsyncEnumerable<SdCardLogEntry> Mixed()
        {
            for (var i = 0; i < first + 20; i++)
            {
                var raw = rawFirst == i < first;
                yield return new SdCardLogEntry
                {
                    Timestamp = new DateTime(2026, 12, 21).AddMilliseconds(i * 10),
                    AnalogValues = [raw ? 1000 : 2],
                    DigitalData = 0,
                    AnalogTimestamps = null,
                    SourceAnalogValueUnit = raw ? SdCardAnalogValueUnit.RawAdcCodes : SdCardAnalogValueUnit.Volts,
                };
                await Task.Yield();
            }
        }
    }

    /// <summary>
    /// The digital readings of an entry have no unit, so they stay when its analog values are left out
    /// (review of PR #1350), also when only the log itself says which digital channel was on.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_log_with_two_units_keeps_all_its_digital_readings(bool digitalRecorded)
    {
        var digitalPortsOnly = new SdCardDeviceConfiguration
        {
            AnalogPortCount = 0,
            DigitalPortCount = 16,
            TimestampFrequencyHz = 0,
            DeviceSerialNumber = Serial,
            DevicePartNumber = "Nq1",
            FirmwareVersion = null,
            CalibrationValues = null,
        };
        var log = new SdCardLogSession(FileName, DateTime.UtcNow, digitalPortsOnly, Alternating());

        var result = await Importer().ImportSessionAsync(
            log, progress: null, CancellationToken.None,
            new SdCardSessionImporter.ImportChannelHints(Digital: digitalRecorded ? [0] : null));

        Assert.Equal([1000, 1000], ValuesOf(result, "AI0"));
        Assert.Equal([0, 1, 0, 1], ValuesOf(result, "DI0"));

        static async IAsyncEnumerable<SdCardLogEntry> Alternating()
        {
            for (var i = 0; i < 4; i++)
            {
                var raw = i % 2 == 0;
                yield return new SdCardLogEntry
                {
                    Timestamp = new DateTime(2026, 12, 21).AddMilliseconds(i * 10),
                    AnalogValues = [raw ? 1000 : 2],
                    DigitalData = raw ? 0u : 1u,
                    HasDigitalData = true,
                    AnalogTimestamps = null,
                    SourceAnalogValueUnit = raw ? SdCardAnalogValueUnit.RawAdcCodes : SdCardAnalogValueUnit.Volts,
                };
                await Task.Yield();
            }
        }
    }

    /// <summary>
    /// A valid expression can have no result for some values. They are left out, as in a live
    /// recording (#540), and never stored as volts beside scaled values.
    /// </summary>
    [Fact]
    public async Task A_reading_with_no_valid_result_is_left_out_and_the_user_is_told()
    {
        Record(new() { [0] = "Sqrt(x - 3)" });
        var valid = Volts(0).Where(v => v >= 3).Select(v => Math.Sqrt(v - 3)).ToList();
        Assert.InRange(valid.Count, 1, TimePoints - 1); // premise

        var result = await Importer().ImportFromDeviceAsync(Device(), FileName);

        Assert.Equal(valid, ValuesOf(result, "AI0"));
        Assert.Equal(TimePoints, ValuesOf(result, "AI1").Count);
        Assert.Equal(TimePoints - valid.Count, result.ReadingsNotScaled);
        Assert.Equal(SdCardImportGuidance.ReadingsNotScaledLeftOut, result.OutcomeGuidance);
        var lost = TimePoints - valid.Count;
        AssertUserIsToldToKeepTheFile(result, $"{lost} {(lost == 1 ? "reading" : "readings")} that could not be scaled");
    }

    /// <summary>
    /// The import left readings out, so the file has the only copy of them. No title may say "Import Complete":
    /// a user who reads only that can erase the card (review of PR #1726).
    /// </summary>
    private static void AssertUserIsToldToKeepTheFile(SdCardImportResult result, string leftOut)
    {
        var one = SdCardImportReport.DescribeImport(FileName, result);
        Assert.Equal("Partial Import", one.Title);
        Assert.EndsWith("Keep the original file.", one.Message, StringComparison.Ordinal);
        Assert.Equal("Partial Export", SdCardImportReport.DescribeCsvExport(FileName, "a.csv", written: true, result).Title);

        var all = ImportAllOf(result);
        Assert.Equal("Partial Import", all.Title);
        Assert.Contains(
            $"Some readings were left out. Keep these original files.\n  • {FileName} — {leftOut}", all.Message, StringComparison.Ordinal);
    }

    private static SdCardOutcome ImportAllOf(SdCardImportResult result)
    {
        var batch = new ImportAllOutcome { TotalCount = 1, ImportedCount = 1 };
        batch.RecordIncompleteData(FileName, result);
        batch.RecordNotice(result.OutcomeGuidance, FileName);
        return SdCardImportReport.DescribeImportAll(batch);
    }

    /// <summary>With no result for any reading there is nothing to store, and neither text says "no samples".</summary>
    [Fact]
    public async Task A_log_with_no_valid_result_says_why_it_is_empty()
    {
        Record(new() { [0] = "Sqrt(-x)", [1] = "Sqrt(-x)" });

        var result = await Importer().ImportFromDeviceAsync(Device(), FileName);

        Assert.False(result.SessionPersisted);
        Assert.StartsWith("The scale expression of the recording gave no valid result for any reading", result.OutcomeGuidance);
        var export = SdCardImportReport.DescribeCsvExport(FileName, "out.csv", written: false, result);
        Assert.Equal("No CSV Written", export.Title);
        Assert.Equal(
            $"The scale expression of the recording gave no valid result for any reading in {FileName}, so no CSV was written." +
            "\n\nKeep the original file.",
            export.Message);
    }

    /// <summary>
    /// The first committed batch already says which channels are scaled. An app that stops in the
    /// middle of an import must not leave scaled values that read as volts.
    /// </summary>
    [Fact]
    public async Task The_scaled_mark_is_stored_with_the_first_batch()
    {
        Record(new() { [0] = Scale });
        var timePoints = SdCardSessionImporter.BatchSize * 2;
        List<IReadOnlyList<RecordedChannel>> lists = [];
        var progress = new InlineProgress(report =>
        {
            if (report.SamplesProcessed > 0) { lists.Add(ListOf(sessionId: null)); }
        });

        var result = await Importer().ImportFromDeviceAsync(Device(timePoints: timePoints), FileName, progress);

        Assert.True(lists.Count > 1);
        Assert.All(lists, list => Assert.Equal(ListOf(result.Session.ID), list));
        Assert.True(lists[0].Single(channel => channel.Name == "AI0").Scaled);
    }

    /// <summary>
    /// The first batch stores a list with no rate, and a later batch or the end writes over it, in both formats.
    /// AI1 has readings only after the first batch.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task The_list_of_the_first_batch_is_written_over(bool inChunks, bool secondChannelLater)
    {
        const int later = 10;
        var entries = secondChannelLater ? SdCardSessionImporter.BatchSize + later : 200;
        var log = new SdCardLogSession(FileName, DateTime.UtcNow, null, Entries());

        var result = await new SdCardSessionImporter(
                TestDatabase.Contexts(DatabasePath), TimeSpan.FromSeconds(30), _log, _store, newRecordingsInChunks: () => inChunks)
            .ImportSessionAsync(log, progress: null, CancellationToken.None,
                new SdCardSessionImporter.ImportChannelHints(Scales: new Dictionary<int, string> { [0] = Scale }));

        var samples = entries + (secondChannelLater ? later : 0);
        Assert.Equal((SessionStatus.Complete, samples), (result.Session.Status, result.SamplesImported));
        Assert.Empty(_log.Warnings);
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        Assert.Equal(samples, SampleChunkStore.CountSamples(context, result.Session.ID));
        var stored = Assert.Single(context.SessionDeviceMetadata.Where(m => m.LoggingSessionID == result.Session.ID));
        var returned = Assert.Single(result.Session.DeviceMetadata);
        Assert.Equal((100, 100), (stored.SamplingFrequencyHz, returned.SamplingFrequencyHz));
        Assert.Equal(stored.Channels, returned.Channels);
        Assert.Equal(
            secondChannelLater ? [("AI0", true), ("AI1", false)] : [("AI0", true)],
            ListOf(result.Session.ID).Select(channel => (channel.Name, channel.Scaled)));

        async IAsyncEnumerable<SdCardLogEntry> Entries()
        {
            for (var i = 0; i < entries; i++)
            {
                yield return new SdCardLogEntry
                {
                    Timestamp = new DateTime(2026, 12, 21).AddMilliseconds(i * 10),
                    AnalogValues = i < SdCardSessionImporter.BatchSize ? [2] : [2, 3],
                    DigitalData = 0,
                    AnalogTimestamps = null,
                    SourceAnalogValueUnit = SdCardAnalogValueUnit.Volts,
                };
                await Task.Yield();
            }
        }
    }

    #endregion

    #region The record

    /// <summary>The expression comes back as it was, whatever the user typed in it.</summary>
    [Theory]
    [InlineData("x * 10 + 5")]
    [InlineData("Pow(x, 2)\t+ 1")]
    [InlineData("if(x > 1, 100 % 7, [x]) // 5:3\r\n")]
    public void A_scale_survives_the_file(string expression)
    {
        Record(new() { [0] = expression, [1] = "x" });

        var found = new SdCardLogChannelStore(StorePath).Find(Serial, FileName);

        Assert.NotNull(found);
        Assert.Equal([0, 1], found.Analog);
        Assert.Equal(new Dictionary<int, string> { [0] = expression, [1] = "x" }, found.Scales);
        Assert.Single(File.ReadAllLines(StorePath));
    }

    /// <summary>
    /// A line from before the app kept the scaling still names the channels, and its scaling is not
    /// known, also after the import binds it to the log's path. That is not "no scaling".
    /// </summary>
    [Fact]
    public void An_old_line_is_read_and_its_scaling_is_not_known()
    {
        File.WriteAllText(StorePath, $"{Serial}\t{FileName}\t0,1\t3\n");

        var old = _store.Find(Serial, FileName);
        Assert.NotNull(old);
        Assert.Equal([0, 1], old.Analog);
        Assert.Equal([3], old.Digital);
        Assert.Null(old.Scales);

        _store.Bind(Serial, "P001/" + FileName, old);
        Assert.Null(_store.Find(Serial, "P001/" + FileName)!.Scales);

        Record([]);
        Assert.Empty(_store.Find(Serial, FileName)!.Scales!);
    }

    /// <summary>A line whose scales cannot be read is a bad line, so it is no record.</summary>
    [Theory]
    [InlineData("0")]
    [InlineData("a:x")]
    [InlineData("0:x,0:x")]
    public void A_line_with_bad_scales_is_no_record(string scales)
    {
        File.WriteAllText(StorePath, $"{Serial}\t{FileName}\t0,1\t\t{scales}\n");

        Assert.Null(_store.Find(Serial, FileName));
    }

    #endregion

    #region What the download reports (#1252)

    /// <summary>
    /// Each chunk that Core reports reaches the caller, and the end of the download is its own report:
    /// the parse can take seconds before its first batch, and the caller must not say "Downloading" then.
    /// </summary>
    [Fact]
    public async Task The_bytes_of_the_download_are_reported_and_then_its_end()
    {
        var device = Device();
        var download = device.OnDownload!;
        device.OnDownload = (name, ct) =>
        {
            foreach (var bytes in new[] { 16_384L, 32_768L })
            {
                device.DownloadProgress!.Report(new SdCardTransferProgress { FileName = name, BytesReceived = bytes });
            }

            return download(name, ct);
        };
        var reports = new List<(long?, long)>();

        await Importer().ImportFromDeviceAsync(
            device, FileName, new InlineProgress(report => reports.Add((report.BytesDownloaded, report.SamplesProcessed))));

        Assert.Equal([(16_384, 0), (32_768, 0), (null, 0), (null, 2 * TimePoints)], reports);
    }

    #endregion

    #region Helpers

    private void Record(Dictionary<int, string> scales) =>
        _store.Record(Serial, FileName, new SdCardLogChannels([0, 1], [], scales));

    /// <summary>The volts of channel <paramref name="k"/> in the log that <see cref="Device"/> serves.</summary>
    private static List<double> Volts(int k) =>
        [.. Enumerable.Range(0, TimePoints).Select(i => (1000 + 100 * i + k) / 4096.0 * 10)];

    /// <summary>A device that serves a log of AI0 and AI1, with <paramref name="scaleNow"/> on AI0 now.</summary>
    private static RecordingStreamingDevice Device(
        string? scaleNow = null, bool scalingOn = true, uint fullScaleCount = 4096, int timePoints = TimePoints)
    {
        var device = new RecordingStreamingDevice(Serial)
        {
            SdCardConfiguration = new SdCardDeviceConfiguration
            {
                AnalogPortCount = 16,
                DigitalPortCount = 16,
                TimestampFrequencyHz = 42_000_000,
                DeviceSerialNumber = Serial,
                DevicePartNumber = "Nq1",
                FirmwareVersion = "3.9.1",
                CalibrationValues = Enumerable.Repeat((1.0, 0.0), 16).ToArray(),
                FullScaleCount = fullScaleCount,
                PortRange = Enumerable.Repeat(10.0, 16).ToArray(),
                InternalScaleM = Enumerable.Repeat(1.0, 16).ToArray(),
            },
            OnDownload = (name, _) => Task.FromResult(SdCardCsvExportTests.Downloaded(
                name, SdCardCsvExportTests.WriteLog(SdCardCsvExportTests.TempLogPath(), analogPerEntry: 2, timePoints))),
        };
        if (scaleNow != null)
        {
            device.DataChannels.Add(new AnalogChannel(device, new CoreAnalogChannel(0))
            {
                ScaleExpression = scaleNow,
                IsScalingActive = scalingOn,
            });
        }

        return device;
    }

    private List<double> ValuesOf(SdCardImportResult result, string channel)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return [.. context.Samples.AsNoTracking()
            .Where(s => s.LoggingSessionID == result.Session.ID && s.ChannelName == channel)
            .OrderBy(s => s.TimestampTicks).Select(s => s.Value)];
    }

    /// <summary>The channel list of the session, or of the only session.</summary>
    private IReadOnlyList<RecordedChannel> ListOf(int? sessionId)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        var row = Assert.Single(context.SessionDeviceMetadata.AsNoTracking()
            .Where(m => sessionId == null || m.LoggingSessionID == sessionId));
        return [.. row.ReadChannels().OrderBy(channel => channel.Name, StringComparer.Ordinal)];
    }

    private SdCardSessionImporter Importer() =>
        new(TestDatabase.Contexts(DatabasePath), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log, _store);

    private sealed class InlineProgress(Action<ImportProgress> onReport) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => onReport(value);
    }

    #endregion
}
