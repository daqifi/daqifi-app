using System.Globalization;
using System.Text;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #1125: IMPORT SD LOG gave a CSV that this app exported to the SD card parser, which skipped
/// every row and said "Incomplete Recording, 60,159 rows could not be read". An export must now
/// import back as a session that exports to the same file.
/// </summary>
/// <remarks>
/// Each round trip runs the production exporter and importer against a real SQLite database: export
/// the source session, import the file, export the imported session with All Samples and the same
/// time column, and compare the two files cell by cell.
/// </remarks>
public sealed class CsvExportImportTests : IDisposable
{
    private const int SourceId = 1;
    private static readonly DateTime Start = new(2026, 12, 17, 9, 30, 0, DateTimeKind.Unspecified);
    private const long TenMs = 10 * TimeSpan.TicksPerMillisecond;

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "csv-export-import-" + Guid.NewGuid().ToString("N"));

    private readonly RecordingAppLogger _log = new();

    public CsvExportImportTests()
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

    public enum Time { Absolute, Relative }

    /// <summary>
    /// Every export option on a session whose rows have empty cells: All Samples and an average of
    /// 3 rows, each with absolute and relative time, and the other delimiter of the setting. A sparse
    /// session gives an averaged file that repeats a time (#997); a dense one does not.
    /// </summary>
    [Theory]
    [InlineData(Time.Absolute, 1, true, false)]
    [InlineData(Time.Relative, 1, true, false)]
    [InlineData(Time.Absolute, 1, true, true)]
    [InlineData(Time.Relative, 1, true, true)]
    [InlineData(Time.Absolute, 3, true, false)]
    [InlineData(Time.Relative, 3, true, false)]
    [InlineData(Time.Absolute, 3, false, false)]
    [InlineData(Time.Relative, 3, false, false)]
    public async Task An_export_imports_back_and_exports_to_the_same_file(Time time, int average, bool sparse, bool otherDelimiter)
    {
        var source = SeedSource(rows: 40, period: TenMs, sparse);
        var exported = Export(SourceId, "source.csv", time, average);
        if (otherDelimiter)
        {
            // The setting decides the delimiter. No cell of this file holds either character.
            var text = File.ReadAllText(exported);
            var delimiter = text[(time == Time.Relative ? CsvExportFile.RelativeTimeHeader : "Time").Length];
            File.WriteAllText(exported, text.Replace(delimiter, delimiter == ',' ? ';' : ','), Encoding.UTF8);
        }

        var result = await Importer().ImportFromFileAsync(exported);

        Assert.True(result.SessionPersisted);
        Assert.Equal(0, result.RowsSkipped);
        Assert.False(result.Session.IsPartialImport);
        var outcome = SdCardImportReport.DescribeImport("source.csv", result);
        Assert.Equal("Import Complete", outcome.Title);
        Assert.DoesNotContain("could not be read", outcome.Message);
        Assert.Equal(time == Time.Relative, outcome.Message.Contains(SdCardSessionImporter.RelativeTimeStart, StringComparison.Ordinal));
        Assert.StartsWith(SdCardSessionImporter.CsvImportPrefix, result.Session.Name);
        Assert.DoesNotContain(_log.Warnings, w => w.Contains("Hz", StringComparison.Ordinal));
        Assert.Empty(_log.Errors);

        var reexported = Export(result.Session.ID, "imported.csv", time, average: 1);
        var before = Cells(exported);
        var after = Cells(reexported);

        // The header keeps every name, input and unit: "Light sensor [AI5] (V)", and no unit for
        // the scaled "Temp [AI3]".
        Assert.Equal(Cells(Export(SourceId, "header.csv", time, 1))[0], after[0]);
        Assert.Contains("Light sensor [AI5] (V)", after[0]);
        Assert.Contains("Temp [AI3]", after[0]);

        Assert.Equal(before.Count, after.Count);
        for (var i = 1; i < before.Count; i++)
        {
            Assert.Equal(before[i][1..], after[i][1..]);
        }

        Assert.Equal(ExpectedTimes(before, time), after.Skip(1).Select(r => r[0]));

        if (average == 1)
        {
            // Every channel has the same readings, in the same order, as the source session.
            Assert.Equal(Readings(source), Readings(result.Session.ID));
            Assert.Equal(Readings(source).Values.Sum(v => v.Count), result.SamplesImported);
        }
    }

    /// <summary>
    /// #1071: a relative time with milliseconds only, as Daqifi.Core 2.1.0 and earlier wrote it, at
    /// 4 rows per millisecond repeats each time four times. Every row must still be one row of the
    /// import, in the file's order. Core 2.2.0 writes 100 ns (daqifi-core#1181), so the file is cut
    /// back to 3 decimal places here, the form older exports on a user's disk still have.
    /// </summary>
    [Fact]
    public async Task A_relative_export_that_repeats_a_time_keeps_every_row()
    {
        var source = SeedSource(rows: 40, period: TimeSpan.TicksPerMillisecond / 4, sparse: false);
        var exported = Export(SourceId, "fast.csv", Time.Relative, 1);
        var delimiter = File.ReadAllLines(exported)[0][CsvExportFile.RelativeTimeHeader.Length];
        File.WriteAllLines(exported, File.ReadAllLines(exported).Select((line, i) => i == 0 ? line
            : decimal.Parse(line[..line.IndexOf(delimiter)], CultureInfo.InvariantCulture).ToString("F3", CultureInfo.InvariantCulture)
              + line[line.IndexOf(delimiter)..]));
        Assert.True(Cells(exported).Skip(1).Select(r => r[0]).Distinct().Count() < 40);

        var result = await Importer().ImportFromFileAsync(exported);

        Assert.True(result.SessionPersisted);
        Assert.Equal(Readings(source), Readings(result.Session.ID));
        var again = Cells(Export(result.Session.ID, "again.csv", Time.Relative, 1));
        Assert.Equal(Cells(exported).Count, again.Count);
        Assert.Equal(Cells(exported).Select(r => r[1..]), again.Select(r => r[1..]));
    }

    /// <summary>
    /// A file that was sorted or edited can have a row that is earlier than the row before it. Each
    /// later row was then moved to 100 ns after the latest time, and nothing said so.
    /// </summary>
    [Theory]
    [InlineData("02,01,00", "00,01,02")]
    [InlineData("00,01,50,03,04", "00,01,03,04,50")]
    public async Task Rows_with_an_earlier_time_keep_the_time_of_the_file(string fileSeconds, string sessionSeconds)
    {
        var path = Path.Combine(_root, "edited.csv");
        File.WriteAllLines(path, fileSeconds.Split(',')
            .Select(s => $"2026-12-17T09:30:{s}.0000000+00:00,{int.Parse(s, CultureInfo.InvariantCulture)}").Prepend("Time,AI0 (V)"));

        var result = await Importer().ImportFromFileAsync(path);

        using var context = Contexts().CreateDbContext();
        var samples = context.SamplesOf(result.Session.ID).OrderBy(s => s.TimestampTicks).ToList();
        Assert.Equal(sessionSeconds.Split(',').Select(s => $"09:30:{s}.0000000 = {int.Parse(s, CultureInfo.InvariantCulture)}"),
            samples.Select(s => string.Create(CultureInfo.InvariantCulture, $"{new DateTime(s.TimestampTicks):HH:mm:ss.fffffff} = {s.Value}")));
        Assert.Contains("earlier time than the row before", result.OutcomeGuidance);
    }

    /// <summary>
    /// Two joined files have each time twice. A CSV has one row for each time, so two readings at one
    /// time would be one reading in the next export. The long file is more than one batch.
    /// </summary>
    [Theory]
    [InlineData(2, false)]
    [InlineData(SdCardSessionImporter.BatchSize + 200, false)]
    [InlineData(2, true)]
    [InlineData(SdCardSessionImporter.BatchSize + 200, true)]
    public async Task A_time_that_comes_again_later_in_the_file_keeps_both_rows(int rows, bool inChunks)
    {
        var path = Path.Combine(_root, "joined.csv");
        File.WriteAllLines(path, Enumerable.Range(0, 2 * rows).Select(i => string.Create(CultureInfo.InvariantCulture,
            $"{new DateTimeOffset(Start, TimeSpan.Zero).AddSeconds(i % rows):O},{i}")).Prepend("Time,AI0 (V)"));

        var result = await Importer(inChunks).ImportFromFileAsync(path);

        var again = Cells(Export(result.Session.ID, "again.csv", Time.Absolute, 1)).Skip(1).ToList();
        Assert.Equal(Enumerable.Range(0, rows).SelectMany(i => new[] { i, i + rows }),
            again.Select(r => int.Parse(r[1], CultureInfo.InvariantCulture)));
    }

    /// <summary>With two devices each header starts with the device; each device gets its own channels.</summary>
    [Fact]
    public async Task An_export_of_two_devices_keeps_the_channels_of_each_device_apart()
    {
        using (var context = Contexts().CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession { ID = SourceId, Name = "Two", SessionStart = Start });
            foreach (var serial in new[] { "111", "222" })
            {
                for (var r = 0; r < 10; r++)
                {
                    context.Samples.Add(Sample(serial, "AI0", ChannelType.Analog, r * TenMs, r + (serial == "222" ? 0.5 : 0)));
                }
            }

            context.SaveChanges();
        }

        var exported = Export(SourceId, "two.csv", Time.Absolute, 1);
        Assert.Contains(CsvColumnHeaders.DeviceSeparator, File.ReadLines(exported).First());

        var result = await Importer().ImportFromFileAsync(exported);

        Assert.True(result.SessionPersisted);
        Assert.Equal(2, result.ChannelCount);
        var readings = Readings(result.Session.ID);
        Assert.Equal(2, readings.Count);
        Assert.Equal(new[] { Enumerable.Range(0, 10).Select(r => (double)r), Enumerable.Range(0, 10).Select(r => r + 0.5) },
            readings.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Value.AsEnumerable()));

        using var check = Contexts().CreateDbContext();
        Assert.Equal(2, check.SessionDeviceMetadata.Count(m => m.LoggingSessionID == result.Session.ID));
    }

    /// <summary>
    /// Review of PR #1141: each UTC time became a clock time of its own, so in America/Denver the
    /// second where summer time ends went back an hour and the two rows were stored one tick apart,
    /// and the second where it starts jumped an hour. The rows must keep their one-second distance.
    /// </summary>
    [Theory]
    [InlineData("2026-11-01T07:59:59.0000000+00:00", "2026-11-01T08:00:00.0000000+00:00", "2026-11-01T01:59:59")]
    [InlineData("2026-03-08T08:59:59.0000000+00:00", "2026-03-08T09:00:00.0000000+00:00", "2026-03-08T01:59:59")]
    public async Task Rows_keep_their_distance_where_summer_time_starts_or_ends(string first, string second, string firstClock)
    {
        var denver = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");
        var path = Path.Combine(_root, "dst.csv");
        File.WriteAllLines(path, ["Time,AI0 (V)", $"{first},1", $"{second},2"]);

        var result = await new SdCardSessionImporter(Contexts(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log)
        {
            LocalZone = denver,
        }.ImportFromFileAsync(path);

        Assert.True(result.SessionPersisted);
        using var context = Contexts().CreateDbContext();
        var ticks = context.SamplesOf(result.Session.ID)
            .OrderBy(s => s.TimestampTicks).Select(s => s.TimestampTicks).ToList();
        Assert.Equal(DateTime.Parse(firstClock, CultureInfo.InvariantCulture).Ticks, ticks[0]);
        Assert.Equal(TimeSpan.TicksPerSecond, ticks[1] - ticks[0]);
        Assert.Equal(new DateTime(ticks[0]), context.Sessions.Single(s => s.ID == result.Session.ID).SessionStart);
    }

    /// <summary>
    /// Review of PR #1141: import, export in America/Denver and import again must keep every distance
    /// where summer time starts or ends.
    /// </summary>
    [Theory]
    [InlineData(new[] { "2026-11-01T06:59:59Z", "2026-11-01T07:00:00Z" }, new[] { 1L })]
    [InlineData(new[] { "2026-03-08T08:59:59Z", "2026-03-08T09:59:59Z", "2026-03-08T10:00:00Z" }, new[] { 3600L, 1L })]
    public async Task An_export_across_summer_time_imports_back_with_the_same_distances(string[] times, long[] seconds)
    {
        var denver = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");
        var path = Path.Combine(_root, "utc.csv");
        File.WriteAllLines(path, ["Time,AI0 (V)", .. times.Select((t, i) => $"{t},{i}")]);
        SdCardSessionImporter Denver() =>
            new(Contexts(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log) { LocalZone = denver };

        var first = await Denver().ImportFromFileAsync(path);
        var exporter = new OptimizedLoggingSessionExporter(Contexts()) { LocalZone = denver };
        var exported = Path.Combine(_root, "denver.csv");
        Assert.True(exporter.ExportLoggingSession(
            new LoggingSession { ID = first.Session.ID }, exported, false, null!, CancellationToken.None, 0, 1));
        var second = await Denver().ImportFromFileAsync(exported);

        Assert.Equal(StoredTicks(first.Session.ID), StoredTicks(second.Session.ID));
        Assert.Equal(seconds.Select(s => s * TimeSpan.TicksPerSecond),
            StoredTicks(second.Session.ID).Zip(StoredTicks(second.Session.ID).Skip(1), (a, b) => b - a));
    }

    /// <summary>
    /// App 4.0.2 and earlier wrote each clock reading with the offset of that reading, so their files
    /// change offset where summer time starts or ends. Those files must still import with the distances
    /// the recording had.
    /// </summary>
    [Theory]
    [InlineData("2026-11-01T00:59:59.0000000-06:00", "2026-11-01T01:00:00.0000000-07:00")]
    [InlineData("2026-03-08T02:59:59.0000000-07:00", "2026-03-08T03:00:00.0000000-06:00")]
    public async Task An_older_export_that_changes_offset_keeps_its_distances(string first, string second)
    {
        var path = Path.Combine(_root, "older.csv");
        File.WriteAllLines(path, ["Time,AI0 (V)", $"{first},1", $"{second},2"]);

        var result = await new SdCardSessionImporter(Contexts(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log)
        {
            LocalZone = TimeZoneInfo.FindSystemTimeZoneById("America/Denver"),
        }.ImportFromFileAsync(path);

        var ticks = StoredTicks(result.Session.ID);
        Assert.Equal(TimeSpan.TicksPerSecond, ticks[1] - ticks[0]);
    }

    /// <summary>
    /// 01:30 comes two times in Denver on 2026-11-01, and the zone alone says only the second. The offset of the file is
    /// stored, so each export of the session has the times of the file.
    /// </summary>
    [Theory]
    [InlineData("2026-11-01T01:30:00.0000000-06:00", -360)]
    [InlineData("2026-11-01T01:30:00.0000000-07:00", -420)]
    [InlineData("2026-07-01T12:00:00.0000000-06:00", -360)]
    [InlineData("2026-11-01T01:00:00.0000000-07:00", -420, "2026-11-01T01:59:59.0000000-06:00,bad")] // not imported, before the change
    public async Task An_import_keeps_the_instant_of_the_file_for_the_next_export(string time, int minutes, string badRow = "")
    {
        var denver = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");
        var path = Path.Combine(_root, "autumn.csv");
        File.WriteAllLines(path, ["Time,AI0 (V)", badRow, $"{time},1"]);

        var result = await new SdCardSessionImporter(Contexts(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log)
        {
            LocalZone = denver,
        }.ImportFromFileAsync(path);

        using (var context = Contexts().CreateDbContext())
        {
            Assert.Equal(minutes, context.Sessions.Single(s => s.ID == result.Session.ID).UtcOffsetMinutes);
        }

        var again = Path.Combine(_root, "autumn-again.csv");
        Assert.True(new OptimizedLoggingSessionExporter(Contexts()) { LocalZone = TimeZoneInfo.Utc }.ExportLoggingSession(
            new LoggingSession { ID = result.Session.ID }, again, false, null!, CancellationToken.None, 0, 1));
        Assert.StartsWith(time, File.ReadLines(again).Last(), StringComparison.Ordinal);
    }

    /// <summary>A file with no UTC offset says nothing to store. One with times from its start is placed at the time it was saved.</summary>
    [Fact]
    public async Task An_import_stores_no_offset_that_it_does_not_know()
    {
        var path = Path.Combine(_root, "no-offset.csv");
        File.WriteAllLines(path, ["Time,AI0 (V)", "2026-07-01T12:00:00.0000000,1"]);
        var unknown = await Importer().ImportFromFileAsync(path);
        File.WriteAllLines(path, ["Relative Time (s),AI0 (V)", "0.000,1", "1.000,2"]);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc));
        var relative = await Importer().ImportFromFileAsync(path);

        using var context = Contexts().CreateDbContext();
        Assert.Null(context.Sessions.Single(s => s.ID == unknown.Session.ID).UtcOffsetMinutes);
        var stored = context.Sessions.Single(s => s.ID == relative.Session.ID);
        Assert.Equal(new DateTime(2026, 7, 1, 12, 0, 0), stored.SessionStart.AddMinutes(-stored.UtcOffsetMinutes!.Value));
    }

    /// <summary>
    /// A file that DAQiFi Live saved (rows and name from its own code). The SD card parser skipped every row of it.
    /// Live puts the start of the recording only in the name of the file.
    /// </summary>
    [Theory]
    [InlineData("daqifi-2026-12-24-16-21-34-0700-100Hz-fw3.10.0-missing0.csv", true)]
    [InlineData("daqifi-simulated-2026-12-25-00-21-34+0100-100Hz-fw3.10.0-missing0 (1).csv", true)]
    [InlineData("pump.csv", false)]
    public async Task A_file_of_Live_imports_with_its_names_and_its_start(string name, bool hasStart)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path,
            "time_s,\"AI0 Pump, left (V)\",AI3 (V),DIO0 Door\r\n0.000000,0.0000,4.8828,0\r\n0.010000,0.0012,,1\r\n");
        File.SetLastWriteTimeUtc(path, new DateTime(2027, 1, 2, 8, 0, 0, DateTimeKind.Utc));

        var result = await Importer().ImportFromFileAsync(path);

        Assert.True(result.SessionPersisted);
        Assert.Equal((0, 5L), (result.RowsSkipped, (long)result.SamplesImported));
        Assert.Equal(!hasStart, result.OutcomeGuidance?.Contains(SdCardSessionImporter.RelativeTimeStart, StringComparison.Ordinal) ?? false);
        var start = hasStart ? new DateTime(2026, 12, 24, 23, 21, 34) : File.GetLastWriteTime(path); // Importer() works in UTC
        Assert.Equal(start, result.Session.SessionStart);
        Assert.Equal([start.Ticks, start.Ticks + TenMs], StoredTicks(result.Session.ID).Distinct());

        var again = File.ReadLines(Export(result.Session.ID, "again.csv", Time.Relative, 1)).First();
        Assert.Equal("Relative Time (s),\"Pump, left [AI0] (V)\",AI3 (V),Door [DIO0] (0/1)", again.Replace(';', ','));
    }

    /// <summary>Each row of the file is read, but the recording itself lacks samples, and Live says so only in the name.</summary>
    [Theory]
    [InlineData("-missing2-damaged1.csv", "missing samples: 2, damaged parts: 1")]
    [InlineData("-missing0-damaged1-incomplete12 (1).csv", "damaged parts: 1, incomplete samples: 12")]
    [InlineData("-missing0.csv", null)]
    public async Task A_file_of_Live_says_what_its_recording_lacks(string end, string? losses)
    {
        var path = Path.Combine(_root, $"daqifi-2026-12-24-16-21-34-0700-100Hz-fw3.10.0{end}");
        File.WriteAllText(path, "time_s,AI0 (V)\r\n0.000000,1.0000\r\n0.030000,1.0000\r\n");

        var result = await Importer().ImportFromFileAsync(path);

        Assert.Equal(0, result.RowsSkipped);
        Assert.Equal(losses is null ? "" : SdCardImportGuidance.RecordingHasGaps(losses), result.OutcomeGuidance);
    }

    private List<long> StoredTicks(int sessionId)
    {
        using var context = Contexts().CreateDbContext();
        return [.. context.SamplesOf(sessionId).OrderBy(s => s.TimestampTicks).Select(s => s.TimestampTicks)];
    }

    /// <summary>
    /// Review of PR #1141: <c>Temp [AI0]</c> and <c>Temp [AI1]</c> both became "Temp", one channel. Each
    /// gets its input, as the app names a repeated channel, and both readings export again.
    /// </summary>
    [Fact]
    public async Task Two_columns_with_one_name_stay_two_channels()
    {
        var path = Path.Combine(_root, "repeated.csv");
        File.WriteAllLines(path, ["Time,Temp [AI0] (V),Temp [AI1] (V)", "2026-12-17T09:30:00.0000000+00:00,1,2"]);

        var result = await Importer().ImportFromFileAsync(path);

        Assert.Equal(2, result.ChannelCount);
        var again = Cells(Export(result.Session.ID, "repeated-again.csv", Time.Absolute, 1));
        Assert.Equal(["Time", "Temp (AI0) (V)", "Temp (AI1) (V)"], again[0]);
        Assert.Equal(["1", "2"], again[1][1..]);
    }

    [Fact]
    public void Repeated_names_without_an_input_get_their_column_number()
    {
        var file = CsvExportFile.FromHeader("Time,X (V),X (V),X [AI2] (V)");

        Assert.NotNull(file);
        Assert.Equal(["X", "X (2)", "X (AI2)"], file.Columns.Select(c => c.Name));
    }

    /// <summary>A row that was edited into something the export never writes is left out and counted.</summary>
    [Fact]
    public async Task An_edited_row_is_left_out_and_counted()
    {
        var path = Path.Combine(_root, "edited.csv");
        File.WriteAllLines(path,
        [
            "Time,AI0 (V),AI1 (V)",
            "2026-12-17T09:30:00.0000000+00:00,1,2",
            "2026-12-17T09:30:00.0100000+00:00,abc,2",
            "2026-12-17T09:30:00.0200000+00:00,1",
            "not a time,1,2",
            "2026-12-17T09:30:00.0300000+00:00,3,",
        ]);

        var result = await Importer().ImportFromFileAsync(path);

        Assert.True(result.SessionPersisted);
        Assert.Equal(3, result.RowsSkipped);
        Assert.Equal(3, result.SamplesImported);
        Assert.Equal("Partial Import", SdCardImportReport.DescribeImport("edited.csv", result).Title);

        // The report goes away. The mark stays, also after a restart, and no log on a card counts as imported for it.
        using var context = Contexts().CreateDbContext();
        Assert.All([result.Session, context.Sessions.Single(s => s.ID == result.Session.ID)], session =>
        {
            Assert.True(session.IsPartialImport);
            Assert.Contains("edited.csv", session.PartialImportTooltip, StringComparison.Ordinal);
            Assert.Contains("partial import", session.AccessibilitySummary, StringComparison.Ordinal);
            Assert.Contains("original file", session.ImportNote, StringComparison.Ordinal);
            Assert.Null(session.SourceLogBytes);
        });
    }

    /// <summary>The system can end the app in the middle of an import. What is stored by then must not read as volts.</summary>
    [Fact]
    public async Task Raw_counts_are_marked_with_the_first_samples()
    {
        var path = Path.Combine(_root, "raw.csv");
        File.WriteAllLines(path,
            ["Time,AI0 (raw counts)", .. Enumerable.Range(0, SdCardSessionImporter.BatchSize * 2).Select(i => $"{Start.AddMilliseconds(i * 10):O}+00:00,{i}")]);
        var marks = new List<bool>();

        await Importer().ImportFromFileAsync(path, new AfterEachBatch(() =>
        {
            using var context = Contexts().CreateDbContext();
            marks.Add(context.Sessions.Single().AnalogValuesAreRawCounts);
        }));

        Assert.Equal([true, true], marks);
    }

    private sealed class AfterEachBatch(Action look) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => look();
    }

    /// <summary>One device whose channels have " · " in their names is still one device.</summary>
    [Theory]
    [InlineData("Tank A · Temp", "Tank B · Temp")]
    [InlineData("Tank A · Temp", "Tank A\u00A0·\u00A0Temp")]
    [InlineData("Tank A · Temp", "Tank A \u2060· Temp")]
    [InlineData("Tank A \u2060· Temp", "Temp")]
    [InlineData("Tank A · · Temp", "Tank B · · Temp")]
    public async Task An_export_of_one_device_with_a_dot_in_each_channel_name_imports_as_one_device(params string[] names)
    {
        const string serial = "9090539562006014104";
        using (var context = Contexts().CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession { ID = SourceId, Name = "Source", SessionStart = Start });
            context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
            {
                LoggingSessionID = SourceId,
                DeviceSerialNo = serial,
                DeviceName = "Nq1",
                SamplingFrequencyHz = 100,
                Channels = SessionDeviceMetadata.SerializeChannels(
                    names.Select((name, i) => new RecordedChannel(name, $"AI{i}", false))),
            });
            for (var r = 0; r < 5; r++)
            {
                foreach (var name in names) { context.Samples.Add(Sample(serial, name, ChannelType.Analog, r * TenMs, r)); }
            }

            context.SaveChanges();
        }

        var result = await Importer().ImportFromFileAsync(Export(SourceId, "dots.csv", Time.Absolute, 1));

        using var stored = Contexts().CreateDbContext();
        var imported = stored.SamplesOf(result.Session.ID)
            .Select(s => new { s.DeviceName, s.DeviceSerialNo, s.ChannelName }).Distinct().ToList();
        Assert.Equal(names.Order(StringComparer.Ordinal), imported.Select(s => s.ChannelName).Order(StringComparer.Ordinal));
        Assert.Single(imported.Select(s => (s.DeviceName, s.DeviceSerialNo)).Distinct());
    }

    /// <summary>An import has the names, the inputs and the units of the recording that was exported.</summary>
    [Fact]
    public async Task An_export_with_units_of_scaled_channels_imports_with_them()
    {
        const string serial = "9090539562006014104";
        RecordedChannel[] channels =
            [new("Oven", "AI0", true, "°C"), new("AI1", "AI1", true, "bar"), new("Tank (old)", "AI2", true), new("AI3", "AI3", false)];
        using (var context = Contexts().CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession { ID = SourceId, Name = "Source", SessionStart = Start });
            context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
            {
                LoggingSessionID = SourceId, DeviceSerialNo = serial, DeviceName = "Nq1", SamplingFrequencyHz = 100,
                Channels = SessionDeviceMetadata.SerializeChannels(channels),
            });
            for (var r = 0; r < 3; r++)
            {
                foreach (var channel in channels) { context.Samples.Add(Sample(serial, channel.Name, ChannelType.Analog, r * TenMs, r)); }
            }

            context.SaveChanges();
        }

        var result = await Importer().ImportFromFileAsync(Export(SourceId, "units.csv", Time.Absolute, 1));

        using var stored = Contexts().CreateDbContext();
        var imported = stored.SessionDeviceMetadata.Single(m => m.LoggingSessionID == result.Session.ID).ReadChannels();
        Assert.Equal(channels.OrderBy(c => c.Input), imported.OrderBy(c => c.Input));
    }

    /// <summary>A header with no data rows makes no session, and says so without "rows could not be read".</summary>
    [Fact]
    public async Task An_export_with_no_rows_makes_no_session()
    {
        var path = Path.Combine(_root, "empty.csv");
        File.WriteAllText(path, "Time,AI0 (V)\n");

        var result = await Importer().ImportFromFileAsync(path);

        Assert.False(result.SessionPersisted);
        Assert.Contains("contained no samples", result.OutcomeGuidance);
        using var context = Contexts().CreateDbContext();
        Assert.Empty(context.Sessions);
        Assert.Empty(context.SessionDeviceMetadata);
    }

    [Theory]
    [InlineData("Time,AI0 (V),DIO0 (0/1)", false, ',', "AI0|AI0|Analog|V", "DIO0|DIO0|Digital|0/1")]
    [InlineData("Relative Time (s);Light sensor [AI5] (V);Temp [AI3]", true, ';', "Light sensor|AI5|Analog|V", "Temp|AI3|Analog|")]
    [InlineData("Time,Temp (AI3) (V),AI1 (raw counts)", false, ',', "Temp (AI3)|AI3|Analog|V", "AI1|AI1|Analog|raw counts")]
    [InlineData("Time,'=x (V),\"a,b \"\"c\"\" (V)\"", false, ',', "=x||Analog|V", "a,b \"c\"||Analog|V")]
    [InlineData("time_s,AI0 (V),AI1 Oven (left) (V),DIO0,DIO1 Door", true, ',', "AI0|AI0|Analog|V", "Oven (left)|AI1|Analog|V", "DIO0|DIO0|Digital|0/1", "Door|DIO1|Digital|0/1")]
    [InlineData("time_s simulated,AI0 simulated (V),AI1 Oven simulated (V)", true, ',', "AI0 simulated|AI0|Analog|V", "Oven simulated|AI1|Analog|V")]
    [InlineData("time_s,AI0 Temp (V),AI1 Temp (V)", true, ',', "Temp (AI0)|AI0|Analog|V", "Temp (AI1)|AI1|Analog|V")]
    [InlineData("Time,A · B (V),A · C (V)", false, ',', "A · B||Analog|V", "A · C||Analog|V")]
    [InlineData("Time,A\u00A0·\u00A0B (V),C (V)", false, ',', "A\u00A0·\u00A0B||Analog|V", "C||Analog|V")]
    public void The_header_gives_each_column(string header, bool relative, char delimiter, params string[] columns)
    {
        var file = CsvExportFile.FromHeader(header);

        Assert.NotNull(file);
        Assert.Equal(relative, file.RelativeTime);
        Assert.Equal(delimiter, file.Delimiter);
        Assert.Equal(columns, file.Columns.Select(c => $"{c.Name}|{c.Input}|{c.Type}|{c.Unit}"));
        Assert.All(file.Columns, c => Assert.Null(c.Device));
    }

    [Fact]
    public void A_header_of_two_devices_gives_the_device_of_each_column()
    {
        var file = CsvExportFile.FromHeader("Time,Nyquist 1 E898 · AI0 (V),Nyquist 1 F00D · AI0 (V)");

        Assert.NotNull(file);
        Assert.Equal(["Nyquist 1 E898", "Nyquist 1 F00D"], file.Columns.Select(c => c.Device));
        Assert.All(file.Columns, c => Assert.Equal("AI0", c.Name));
    }

    /// <summary>A firmware SD card CSV and anything else stay with the SD card parser.</summary>
    [Theory]
    [InlineData("# Device: Nyquist 1")]
    [InlineData("ain0_ts,ain0_val,ain1_ts,ain1_val")]
    [InlineData("Time")]
    [InlineData("Time\tAI0 (V)")]
    [InlineData("Timestamp,AI0 (V)")]
    [InlineData("Time,\"AI0 (V)")]
    [InlineData("time_s")]
    [InlineData("time_s,voltage")]
    [InlineData("time_seconds,AI0 (V)")]
    [InlineData("")]
    [InlineData(null)]
    public void Other_files_are_not_exports(string? header) => Assert.Null(CsvExportFile.FromHeader(header));

    [Fact]
    public void A_binary_file_with_no_line_break_is_not_read_whole()
    {
        var path = Path.Combine(_root, "log.bin");
        File.WriteAllBytes(path, [.. "Time,"u8.ToArray(), .. Enumerable.Repeat((byte)'x', CsvExportFile.MaxHeaderLength * 2)]);

        Assert.Null(CsvExportFile.TryOpen(path));
    }

    [Fact]
    public void The_byte_order_mark_of_an_export_is_not_part_of_the_header()
    {
        var path = Path.Combine(_root, "bom.csv");
        File.WriteAllText(path, "Time,AI0 (V)\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        Assert.NotNull(CsvExportFile.TryOpen(path));
    }

    #region Fixtures

    private SdCardSessionImporter Importer(bool inChunks = false) =>
        new(Contexts(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log, newRecordingsInChunks: () => inChunks)
        {
            LocalZone = TimeZoneInfo.Utc,
        };

    /// <summary>
    /// One device: AI0, AI5 renamed "Light sensor", AI3 renamed "Temp" with a scale expression on,
    /// and DIO0. When <paramref name="sparse"/>, Temp has no reading at every third row and DIO0 none
    /// at every second row, so those rows have empty cells.
    /// </summary>
    private int SeedSource(int rows, long period, bool sparse)
    {
        (string Name, string Input, ChannelType Type, bool Scaled)[] channels =
        [
            ("AI0", "AI0", ChannelType.Analog, false),
            ("Light sensor", "AI5", ChannelType.Analog, false),
            ("Temp", "AI3", ChannelType.Analog, true),
            ("DIO0", "DIO0", ChannelType.Digital, false),
        ];

        using var context = Contexts().CreateDbContext();
        context.Sessions.Add(new LoggingSession { ID = SourceId, Name = "Source", SessionStart = Start });
        context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
        {
            LoggingSessionID = SourceId,
            DeviceSerialNo = "9090539562006014104",
            DeviceName = "Nq1",
            SamplingFrequencyHz = 100,
            Channels = SessionDeviceMetadata.SerializeChannels(
                channels.Select(c => new RecordedChannel(c.Name, c.Input, c.Scaled))),
        });

        for (var r = 0; r < rows; r++)
        {
            foreach (var (name, _, type, _) in channels)
            {
                if (sparse && ((name == "Temp" && r % 3 == 1) || (name == "DIO0" && r % 2 == 1)))
                {
                    continue;
                }

                // Values with many digits, so a value that is not written with every digit fails.
                var value = type == ChannelType.Digital ? r % 2 : Math.Sin(r * 0.7 + name.Length) * 3.3;
                context.Samples.Add(Sample("9090539562006014104", name, type, r * period, value));
            }
        }

        context.SaveChanges();
        return SourceId;
    }

    private static DataSample Sample(string serial, string name, ChannelType type, long offset, double value) => new()
    {
        LoggingSessionID = SourceId,
        DeviceName = "Nq1",
        DeviceSerialNo = serial,
        ChannelName = name,
        Type = type,
        Color = "#FF0288D1",
        TimestampTicks = Start.Ticks + offset,
        Value = value,
    };

    private string Export(int sessionId, string name, Time time, int average)
    {
        var exporter = new OptimizedLoggingSessionExporter(Contexts()) { LocalZone = TimeZoneInfo.Utc };
        var session = new LoggingSession { ID = sessionId };
        var path = Path.Combine(_root, name);
        var written = average == 1
            ? exporter.ExportLoggingSession(session, path, time == Time.Relative, null!, CancellationToken.None, 0, 1)
            : exporter.ExportAverageSamples(session, path, average, time == Time.Relative, null!, CancellationToken.None, 0, 1);
        Assert.True(written);
        return path;
    }

    /// <summary>The cells of each line. The delimiter follows the time heading.</summary>
    private static List<string[]> Cells(string path)
    {
        var lines = File.ReadAllLines(path);
        var delimiter = lines[0][(lines[0].StartsWith(CsvExportFile.RelativeTimeHeader, StringComparison.Ordinal)
            ? CsvExportFile.RelativeTimeHeader : CsvExportFile.AbsoluteTimeHeader).Length];
        return [.. lines.Select(l => l.Split(delimiter))];
    }

    /// <summary>
    /// The time column the import must export: the file's own times, a repeated time moved one tick
    /// after the row before it. A relative time counts from the first row.
    /// </summary>
    private static List<string> ExpectedTimes(List<string[]> cells, Time time)
    {
        var rows = cells.Skip(1).Select(r => r[0]).ToList();
        if (time == Time.Relative)
        {
            var first = decimal.Parse(rows[0], CultureInfo.InvariantCulture);
            return [.. rows.Select(t => (decimal.Parse(t, CultureInfo.InvariantCulture) - first).ToString("F7", CultureInfo.InvariantCulture))];
        }

        var expected = new List<string>();
        long? last = null;
        foreach (var t in rows)
        {
            var ticks = DateTimeOffset.Parse(t, CultureInfo.InvariantCulture).UtcTicks;
            if (ticks <= last)
            {
                ticks = last.Value + 1;
            }

            last = ticks;
            expected.Add(new DateTimeOffset(ticks, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture));
        }

        return expected;
    }

    /// <summary>The values of each channel (device and name) of a session, in time order.</summary>
    private Dictionary<string, List<double>> Readings(int sessionId)
    {
        using var context = Contexts().CreateDbContext();
        var samples = context.SamplesOf(sessionId)
            .OrderBy(s => s.TimestampTicks).ThenBy(s => s.ID)
            .ToList();
        var bySerial = samples.Select(s => s.DeviceSerialNo).Distinct().Order(StringComparer.Ordinal).ToList();
        return samples
            .GroupBy(s => $"{bySerial.IndexOf(s.DeviceSerialNo)}:{s.ChannelName}")
            .ToDictionary(g => g.Key, g => g.Select(s => s.Value).ToList());
    }

    #endregion
}
