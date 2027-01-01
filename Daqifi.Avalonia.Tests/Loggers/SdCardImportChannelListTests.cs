using System.Data.Common;
using System.Runtime.CompilerServices;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SQLitePCL;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #1158: an SD import wrote no channel list for its session. For a session larger than the
/// first batch, Logged Data then found the channels with a DISTINCT read of every later row, about
/// 2 s for a 10-minute 16-channel log. A recorded session writes its list when it starts. An import
/// now writes the list of the channels it wrote rows for.
/// </summary>
public sealed class SdCardImportChannelListTests : IDisposable
{
    private const int Entries = 30_000;
    private const int AnalogChannels = 4;
    private const string FileName = "log_20261217_120000.bin";
    private static readonly DateTime Start = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-import-list-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public SdCardImportChannelListTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// The import lists the channels it wrote, under the device of its samples, in the form that
    /// Logged Data trusts. The list does not change the CSV header or the unit: each channel's input
    /// is its name, and no channel is scaled.
    /// </summary>
    [Fact]
    public async Task An_import_lists_the_channels_it_wrote()
    {
        var session = await Import(entries: 20, digital: i => i == 3 ? 0b100u : 0u);

        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        var row = Assert.Single(context.SessionDeviceMetadata.AsNoTracking().Where(m => m.LoggingSessionID == session.ID));
        Assert.Equal("777", row.DeviceSerialNo);
        Assert.Equal("Nq1", row.DeviceName);
        // One entry per millisecond: the rate from the timestamps (#1214).
        Assert.Equal(1000, row.SamplingFrequencyHz);
        Assert.True(row.ListsEveryDevice());
        Assert.Equal(
            ["AI0", "AI1", "AI2", "AI3", "DI2"],
            row.ReadChannels().Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.All(row.ReadChannels(), c =>
        {
            Assert.Equal(c.Name, c.Input);
            Assert.False(c.Scaled);
        });

        var stored = context.Samples.AsNoTracking().Where(s => s.LoggingSessionID == session.ID)
            .Select(s => s.ChannelName).Distinct().AsEnumerable().Order(StringComparer.Ordinal);
        Assert.Equal(stored, row.ReadChannels().Select(c => c.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The list is what lets Logged Data open an import larger than the first batch without a read
    /// of every row after it. The test counts SQLite VM instructions, so it does not depend on the
    /// speed of the machine: the same session opens once with the list the import wrote, and once
    /// with the list removed, as an import before #1158 had it. Without the list the open must cost
    /// at least half of one pass over the session more.
    /// </summary>
    [Fact]
    public async Task An_imported_session_larger_than_the_batch_opens_without_a_read_of_every_row()
    {
        var session = await Import(Entries, digital: _ => 0u);
        Assert.True(session.SampleCount > SessionDataRepository.INITIAL_LOAD_POINTS, $"premise: {session.SampleCount} rows");

        var withList = Open(session);
        using (var context = TestDatabase.Contexts(DatabasePath).CreateDbContext())
        {
            context.SessionDeviceMetadata.Where(m => m.LoggingSessionID == session.ID).ExecuteDelete();
        }

        var withoutList = Open(session);
        var counter = new CountingContexts(DatabasePath);
        using (var context = counter.CreateDbContext())
        {
            Assert.Equal(session.SampleCount, context.Samples.LongCount(s => s.LoggingSessionID == session.ID && s.TimestampTicks >= 0));
        }

        Assert.True(
            withoutList - withList > counter.Instructions / 2,
            $"open with the import's list: {withList} instructions; without it: {withoutList}; " +
            $"one pass over the session: {counter.Instructions}");
    }

    /// <summary>
    /// An import that stops keeps its committed rows, and its list holds only the channels of those
    /// rows (review of #1164). Here every analog row is committed, the import fails in the digital pass,
    /// and the database refuses the only DI2 row, which was still in the buffer. A listed channel with no row makes
    /// Logged Data search the whole session for it on each open. (A cancel by the user keeps no
    /// session at all since #1252, so a fault stops this import.)
    /// </summary>
    [Fact]
    public async Task A_stopped_import_lists_only_the_channels_of_its_committed_rows()
    {
        var completedPasses = 0;
        var log = Log(Entries, i => i == 3 ? 0b100u : 0u, onEntry: (i, last) =>
        {
            if (last)
            {
                completedPasses++;
            }
            else if (i == 1 && completedPasses > 0)
            {
                using var refuse = TestDatabase.Contexts(DatabasePath).CreateDbContext();
                refuse.Database.ExecuteSqlRaw(
                    "CREATE TRIGGER refuse_all BEFORE INSERT ON Samples BEGIN SELECT RAISE(ABORT, 'refused by the test'); END;");
                throw new IOException("The link failed."); // the second entry of the digital pass
            }
        });

        await Assert.ThrowsAsync<IOException>(() => Importer().ImportSessionAsync(
            new SdCardLogSession(FileName, Start, Config(), log), null, CancellationToken.None));

        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        var session = context.Sessions.AsNoTracking().Single();
        Assert.Equal(SessionStatus.ImportFailed, session.Status);
        var stored = context.Samples.AsNoTracking().Where(s => s.LoggingSessionID == session.ID)
            .Select(s => s.ChannelName).Distinct().AsEnumerable().Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["AI0", "AI1", "AI2", "AI3"], stored); // premise: DI2 was never committed
        var row = Assert.Single(context.SessionDeviceMetadata.AsNoTracking().Where(m => m.LoggingSessionID == session.ID));
        Assert.Equal(stored, row.ReadChannels().Select(c => c.Name).Order(StringComparer.Ordinal));
    }

    private async Task<LoggingSession> Import(int entries, Func<int, uint> digital)
    {
        var result = await Importer().ImportSessionAsync(
            new SdCardLogSession(FileName, Start, Config(), Log(entries, digital)), null, CancellationToken.None);

        Assert.True(result.SessionPersisted, result.OutcomeGuidance);
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return context.Sessions.AsNoTracking().Single(s => s.ID == result.Session.ID);
    }

    private SdCardSessionImporter Importer() => new(
        TestDatabase.Contexts(DatabasePath), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, new RecordingAppLogger(),
        new SdCardLogChannelStore(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME)));

    private static SdCardDeviceConfiguration Config() => new()
    {
        AnalogPortCount = AnalogChannels,
        DigitalPortCount = 16,
        TimestampFrequencyHz = 0,
        DeviceSerialNumber = "777",
        DevicePartNumber = "Nq1",
        FirmwareVersion = null,
        CalibrationValues = null,
    };

    /// <summary>
    /// One entry per millisecond: <see cref="AnalogChannels"/> values in volts, named AI0 and up.
    /// <paramref name="onEntry"/> sees each entry index before it is read, and is told when a pass
    /// over the log reached its end.
    /// </summary>
    private static async IAsyncEnumerable<SdCardLogEntry> Log(
        int count, Func<int, uint> digital, Action<int, bool>? onEntry = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        int[] channels = [.. Enumerable.Range(0, AnalogChannels)];
        for (var i = 0; i < count; i++)
        {
            onEntry?.Invoke(i, false);
            ct.ThrowIfCancellationRequested();
            yield return new SdCardLogEntry
            {
                Timestamp = Start.AddMilliseconds(i),
                AnalogValues = [.. channels.Select(k => (i % 100) * 0.01 + k)],
                AnalogChannelNumbers = channels,
                DigitalData = digital(i),
                HasDigitalData = true,
                AnalogTimestamps = null,
                SourceAnalogValueUnit = SdCardAnalogValueUnit.Volts,
            };
            if (i % 1000 == 0)
            {
                await Task.Yield();
            }
        }

        onEntry?.Invoke(count, true);
    }

    /// <summary>The instructions SQLite runs to open the session in the desktop Logged Data pane.</summary>
    private long Open(LoggingSession session)
    {
        var contexts = new CountingContexts(DatabasePath);
        using var logger = new DatabaseLogger(contexts);
        logger.DisplayLoggingSession(session);
        Assert.Equal(AnalogChannels, logger.PlotModel.Series.Count);
        return contexts.Instructions;
    }

    /// <summary>
    /// The test context factory, with a SQLite progress handler on each connection that counts the
    /// virtual-machine instructions it runs. The handler goes on when the connection opens, so it
    /// also counts the ADO.NET commands the loader runs on the context's connection.
    /// </summary>
    private sealed class CountingContexts(string path) : IDbContextFactory<LoggingContext>
    {
        private const int InstructionsPerCall = 100;
        private readonly Counter _counter = new();

        public long Instructions => Interlocked.Read(ref _counter.Calls) * InstructionsPerCall;

        public LoggingContext CreateDbContext() => new(
            new DbContextOptionsBuilder<LoggingContext>(TestDatabase.Options(path)).AddInterceptors(_counter).Options);

        private sealed class Counter : DbConnectionInterceptor
        {
            public long Calls;

            public override DbConnection ConnectionCreated(ConnectionCreatedEventData eventData, DbConnection result)
            {
                result.StateChange += (_, change) =>
                {
                    if (change.CurrentState == System.Data.ConnectionState.Open)
                    {
                        raw.sqlite3_progress_handler(((SqliteConnection)result).Handle, InstructionsPerCall, Count, null);
                    }
                };
                return result;
            }

            private int Count(object user)
            {
                Interlocked.Increment(ref Calls);
                return 0;
            }
        }
    }
}
