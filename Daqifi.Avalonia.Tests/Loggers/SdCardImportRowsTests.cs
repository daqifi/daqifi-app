using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Every row that an import stores, and what the database says of those rows at the time that each
/// batch commits. The other import tests look at one rule each; a change that keeps every rule can
/// still move, repeat or lose a row between them.
/// </summary>
public abstract class SdCardImportRowsTests : IDisposable
{
    private readonly bool _compact;

    private static readonly DateTime Start = new(2026, 12, 22, 10, 15, 0);

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-rows-" + Guid.NewGuid().ToString("N"));

    protected SdCardImportRowsTests(bool compact)
    {
        _compact = compact;
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>The format of each recording since 4.2.0.</summary>
    public sealed class InChunks() : SdCardImportRowsTests(compact: true);

    /// <summary>The format before it. Both must hold the same samples.</summary>
    public sealed class InRows() : SdCardImportRowsTests(compact: false);

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    /// <summary>
    /// A log that has one of everything: a NaN, a reading of the other unit, an entry with no analog
    /// value, an entry that names its own channels, a value more than the first entry has, a reading
    /// that its scale gives no result for, a scale that the app refuses, names and colours of the
    /// recording, and digital channels that only the second pass can find.
    /// </summary>
    [Fact]
    public async Task A_mixed_log_stores_these_rows()
    {
        SdCardLogEntry[] entries =
        [
            Entry(0, [7, 2], 0b001),
            Entry(1, [double.NaN, 3], 0b000),
            Entry(2, [100, 200], 0b100, raw: true),
            Entry(3, [], 0b010),
            Entry(4, [28, 4], 0b001, channels: [5, 0]),
            Entry(5, [12, 5, 9], 0b000),
            Entry(6, [4, 6], 0b100),
        ];

        var result = await Import(Read(entries), new SdCardSessionImporter.ImportChannelHints(
            // sqrt(x - 3) has no result below 3, and the app refuses the expression of AI1.
            Scales: new Dictionary<int, string> { [0] = "Sqrt(x - 3)", [1] = "x * * 2", [5] = "x * 10" },
            Names: new Dictionary<string, string> { ["AI0"] = "Motor temp", ["DIO2"] = "Door" },
            Colors: new Dictionary<string, string> { ["AI0"] = "#FF112233", ["AI1"] = "not a colour", ["DIO2"] = "#FF445566" }));

        Assert.Equal(
            """
            SD Import - log_20261222_101500 (channel numbers unknown), Complete, 22 samples, counts False, start 2026-12-22T10:15:00.0000000
            777, Nq1, 0 Hz, {"Version":2,"Channels":[{"Name":"Motor temp","Input":"AI0","Scaled":true},{"Name":"AI1","Input":"AI1","Scaled":false},{"Name":"AI5","Input":"AI5","Scaled":true},{"Name":"AI2","Input":"AI2","Scaled":false},{"Name":"DI0","Input":"DI0","Scaled":false},{"Name":"Door","Input":"DIO2","Scaled":false}]}
            0 AI1 Analog 2 #ff1e88e5 777 Nq1
            0 DI0 Digital 1 #ff00e676 777 Nq1
            0 Door Digital 0 #FF445566 777 Nq1
            0 Motor temp Analog 2 #FF112233 777 Nq1
            10 AI1 Analog 3 #ff1e88e5 777 Nq1
            10 DI0 Digital 0 #ff00e676 777 Nq1
            10 Door Digital 0 #FF445566 777 Nq1
            20 DI0 Digital 0 #ff00e676 777 Nq1
            20 Door Digital 1 #FF445566 777 Nq1
            40 AI5 Analog 280 #ffe040fb 777 Nq1
            40 DI0 Digital 1 #ff00e676 777 Nq1
            40 Door Digital 0 #FF445566 777 Nq1
            40 Motor temp Analog 1 #FF112233 777 Nq1
            50 AI1 Analog 5 #ff1e88e5 777 Nq1
            50 AI2 Analog 9 #ff43a047 777 Nq1
            50 DI0 Digital 0 #ff00e676 777 Nq1
            50 Door Digital 0 #FF445566 777 Nq1
            50 Motor temp Analog 3 #FF112233 777 Nq1
            60 AI1 Analog 6 #ff1e88e5 777 Nq1
            60 DI0 Digital 0 #ff00e676 777 Nq1
            60 Door Digital 1 #FF445566 777 Nq1
            60 Motor temp Analog 1 #FF112233 777 Nq1
            """.ReplaceLineEndings("\n"),
            Stored(result.Session.ID));
    }

    /// <summary>
    /// Logs of many batches, by the hash of all that they store and of what the database said each time
    /// that a batch committed. A failure prints the end of that text.
    /// </summary>
    [Theory]
    [MemberData(nameof(Large))]
    public async Task A_log_of_many_batches_stores_the_same_rows(string log, string end, string hash)
    {
        var text = await LargeImport(log, end);

        var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
        Assert.True(hash == actual, $"{actual}, {text.Length} characters:\n{text[..Math.Min(1500, text.Length)]}\n...\n{text[^Math.Min(1500, text.Length)..]}");
    }

    public static TheoryData<string, string, string> Large => new()
    {
        { "volts", "complete", "8E93CE50FFDAB43D" },
        { "volts", "cancelled", "5EDD193257B1FD00" },
        { "volts", "bad file", "CDE52B7383D4C8C6" },
        { "volts", "refused batch", "A8C643F1ADD37A05" },
        { "volts", "cancelled, 2nd pass", "9DB62A3CF309D10F" },
        { "volts", "bad file, 2nd pass", "62EBB4AF01C3974A" },
        { "volts", "refused batch, 2nd pass", "C8DF57E99A39AA9B" },
        { "raw", "complete", "BAEFECEB099887FF" },
        { "raw, two units", "complete", "560A1F97D8754844" },
        { "raw, recorded digital", "refused batch", "CCD33883703CD77E" },
        { "two units", "complete", "475B43FF1D3FD746" },
        { "digital only", "complete", "09DA53DA33B3182F" },
        { "digital only", "refused batch, 2nd pass", "7943CF24533D2722" },
        { "recorded digital", "complete", "BBCEA90135F5D7C9" },
        { "recorded digital", "bad file", "0285787B4960D6E1" },
    };

    private async Task<string> LargeImport(string log, string end)
    {
        const int count = 1500;
        var text = new StringBuilder();
        using var cts = new CancellationTokenSource();
        var pass = 0;

        async IAsyncEnumerable<SdCardLogEntry> Entries([EnumeratorCancellation] CancellationToken ct = default)
        {
            pass++;
            for (var i = 0; i < count; i++)
            {
                if (end != "complete" && pass == (end.EndsWith("2nd pass", StringComparison.Ordinal) ? 3 : 2) && i == 1200)
                {
                    if (end.StartsWith("cancelled", StringComparison.Ordinal))
                    {
                        await cts.CancelAsync(); // and the import goes on, until something looks at the token
                    }
                    else if (end.StartsWith("bad file", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("The log ends part way through a message.");
                    }
                    else
                    {
                        using var refuse = TestDatabase.Contexts(DatabasePath).CreateDbContext();
                        refuse.RefuseSamples();
                    }
                }

                // AI1 is there from the start and has no scale; AI2 is there from entry 700 and has one.
                var raw = log.Contains("raw", StringComparison.Ordinal) != (log.Contains("two units", StringComparison.Ordinal) && i % 50 == 49);
                int[] channels = i < 700 ? [1] : [1, 2];
                yield return new SdCardLogEntry
                {
                    Timestamp = Start.AddMilliseconds(i),
                    AnalogValues = log.Contains("digital only", StringComparison.Ordinal) || i % 40 == 39
                        ? [] : [.. channels.Select(c => i % 90 == 89 ? double.NaN : c * 1000 + i * 0.25)],
                    AnalogChannelNumbers = channels,
                    DigitalData = (uint)(i / 100 % 4),
                    HasDigitalData = true,
                    AnalogTimestamps = null,
                    SourceAnalogValueUnit = raw ? SdCardAnalogValueUnit.RawAdcCodes : SdCardAnalogValueUnit.Volts,
                };
            }

            await Task.CompletedTask;
        }

        // The import reports each batch after its commit, so this sees all that the commit wrote.
        void Committed(ImportProgress progress)
        {
            using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
            var session = context.Sessions.AsNoTracking().Single();
            text.Append(CultureInfo.InvariantCulture,
                    $"{progress.SamplesProcessed} reported, {context.AllSamples().Count} stored, {session.Status}, counts {session.AnalogValuesAreRawCounts}, list ")
                .Append(context.SessionDeviceMetadata.AsNoTracking().SingleOrDefault()?.Channels ?? "none").Append('\n');
        }

        var hints = new SdCardSessionImporter.ImportChannelHints(
            Digital: log.Contains("recorded digital", StringComparison.Ordinal) ? [0, 3] : null,
            Scales: new Dictionary<int, string> { [2] = "x * 2 + 1" });
        try
        {
            var result = await Import(Entries(), hints, new Progress(Committed), cts.Token);
            text.Append(CultureInfo.InvariantCulture,
                $"result {result.SamplesImported} {result.ChannelCount} {result.ReadingsDropped} {result.ReadingsNotScaled} {result.SessionPersisted}\n");
        }
        catch (Exception ex)
        {
            text.Append(ex.GetType().Name).Append('\n');
        }

        using var stored = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return text.Append(stored.Sessions.Any() ? Stored(stored.Sessions.Single().ID) : $"no session, {stored.AllSamples().Count} samples").ToString();
    }

    /// <summary>The session row, its device rows, and its samples by time and then by channel: the formats keep them in another order.</summary>
    private string Stored(int sessionId)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        var text = new StringBuilder();
        var session = context.Sessions.AsNoTracking().Single(s => s.ID == sessionId);
        text.Append(CultureInfo.InvariantCulture,
            $"{session.Name}, {session.Status}, {session.SampleCount} samples, counts {session.AnalogValuesAreRawCounts}, start {session.SessionStart:O}");
        foreach (var row in context.SessionDeviceMetadata.AsNoTracking().Where(m => m.LoggingSessionID == sessionId))
        {
            text.Append(CultureInfo.InvariantCulture, $"\n{row.DeviceSerialNo}, {row.DeviceName}, {row.SamplingFrequencyHz} Hz, {row.Channels}");
        }

        foreach (var sample in context.SamplesOf(sessionId).OrderBy(s => s.TimestampTicks).ThenBy(s => s.ChannelName, StringComparer.Ordinal))
        {
            text.Append(CultureInfo.InvariantCulture,
                $"\n{(sample.TimestampTicks - Start.Ticks) / TimeSpan.TicksPerMillisecond} {sample.ChannelName} {sample.Type} {sample.Value:R} {sample.Color} {sample.DeviceSerialNo} {sample.DeviceName}");
        }

        return text.ToString();
    }

    private Task<SdCardImportResult> Import(
        IAsyncEnumerable<SdCardLogEntry> entries, SdCardSessionImporter.ImportChannelHints hints,
        IProgress<ImportProgress>? progress = null, CancellationToken ct = default) =>
        new SdCardSessionImporter(
                TestDatabase.Contexts(DatabasePath), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, new RecordingAppLogger(),
                new SdCardLogChannelStore(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME)), newRecordingsInChunks: () => _compact)
            .ImportSessionAsync(
                new SdCardLogSession("log_20261222_101500.bin", Start, Config, entries), progress, ct, hints);

    private static SdCardDeviceConfiguration Config => new()
    {
        AnalogPortCount = 8,
        DigitalPortCount = 3,
        TimestampFrequencyHz = 0,
        DeviceSerialNumber = "777",
        DevicePartNumber = "Nq1",
        FirmwareVersion = null,
        CalibrationValues = null,
    };

    private static SdCardLogEntry Entry(int index, double[] values, uint digital, bool raw = false, int[]? channels = null) => new()
    {
        Timestamp = Start.AddMilliseconds(index * 10),
        AnalogValues = values,
        AnalogChannelNumbers = channels,
        DigitalData = digital,
        HasDigitalData = true,
        AnalogTimestamps = null,
        SourceAnalogValueUnit = raw ? SdCardAnalogValueUnit.RawAdcCodes : SdCardAnalogValueUnit.Volts,
    };

    private static async IAsyncEnumerable<SdCardLogEntry> Read(IEnumerable<SdCardLogEntry> entries)
    {
        foreach (var entry in entries) { yield return entry; }
        await Task.CompletedTask;
    }

    /// <summary>Unlike <see cref="Progress{T}"/>, calls the test on the thread of the import.</summary>
    private sealed class Progress(Action<ImportProgress> report) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => report(value);
    }
}
