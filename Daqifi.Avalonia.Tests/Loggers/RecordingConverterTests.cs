using System.Globalization;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// <see cref="RecordingConverter"/>: after it, each sample of the recording is there one time, in the same order, wherever
/// it stopped. <see cref="OldRecordings"/>: all of them, one after the other, when the app does not need the database.
/// </summary>
public sealed class RecordingConverterTests : IDisposable
{
    private static readonly long Start = new DateTime(2026, 12, 23, 9, 0, 0).Ticks;

    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-convert-").FullName;
    private readonly string _path;
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly RecordingAppLogger _logger = new();

    public RecordingConverterTests()
    {
        _path = Path.Combine(_directory, "test.db");
        _contexts = TestDatabase.Contexts(_path);
        DatabaseMigrator.ApplyMigrations(_contexts, _path);
        DatabaseMigrator.EnableWriteAheadLog(_path);
    }

    public void Dispose()
    {
        OldRecordings.Stop(_path);
        DeletedSamplePurge.Stop(_path);
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* best effort: a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    /// <summary>Two devices with one time, a colour that changes, a clock that goes back, values that are easy to change.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(300)]
    public async Task A_converted_recording_has_the_same_samples(int id)
    {
        Store(id, 150_000);
        Store(id + 1, 1000);
        var before = ReadRows(id);

        Assert.Equal(ConversionResult.Converted, Convert(id));
        await PurgeEnds();

        AssertCompact(id, before);
        Assert.Equal(1000, ReadRows(id + 1).Count);
        Assert.Equal(ConversionResult.AlreadyCompact, Convert(id));
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM {DeletedSamplePurge.PendingTable}"));
        Assert.Empty(_logger.Warnings);

        var manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"));
        Assert.Equal([(id, 150_000L), (id + 1, 1000L)], manager.LoadPersistedLoggingSessions().Select(s => (s.ID, s.SampleCount!.Value)));
    }

    /// <summary>The user exports, and reads the plot, while the rows go away under it.</summary>
    [Fact]
    public async Task An_export_that_started_before_the_end_of_the_conversion_is_complete()
    {
        Store(1, 150_000);
        // Sorted: the stores can give two devices' samples of one time in another order.
        var whole = await Export().Order(StringComparer.Ordinal).ToListAsync();
        Assert.Equal(ConversionResult.Converted, Convert(1));
        await PurgeEnds();
        Assert.Equal(whole, await Export().Order(StringComparer.Ordinal).ToListAsync());

        Store(2, 150_000);
        var rows = Export(2).GetAsyncEnumerator();
        for (var i = 0; i < 10; i++) { Assert.True(await rows.MoveNextAsync()); }
        Assert.Equal(ConversionResult.Converted, Convert(2));

        // Not the end of the purge: it can wait for the export.
        for (var i = 0; i < 600 && ReadRows(2).Count > 1; i++) { await Task.Delay(100); }
        Assert.Single(ReadRows(2)); // the marker
        var read = 10;
        while (await rows.MoveNextAsync()) { read++; }
        await rows.DisposeAsync();
        Assert.Equal(150_000, read);
    }

    [Theory]
    [InlineData("UPDATE Sessions SET SampleCount = NULL", nameof(ConversionResult.NotFinished))]
    [InlineData("UPDATE Sessions SET Status = 1", nameof(ConversionResult.NotFinished))]
    [InlineData("UPDATE Sessions SET SampleCount = 1999", nameof(ConversionResult.NotPossible))]
    [InlineData("UPDATE Samples SET TimestampTicks = -1 WHERE ID = 7", nameof(ConversionResult.NotPossible))]
    [InlineData("PRAGMA journal_mode = DELETE", nameof(ConversionResult.NotPossible))]
    public void A_recording_that_cannot_be_converted_does_not_change(string sql, string expected)
    {
        Store(1, 2000);
        Execute(sql);
        var before = ReadRows(1);
        Assert.Equal(Enum.Parse<ConversionResult>(expected), Convert(1));
        AssertNotChanged(before);
    }

    /// <summary>The copy has the correct number of samples, and one of its channels or chunks is wrong.</summary>
    [Theory]
    [InlineData($"AFTER INSERT ON {SampleChunkStore.ChannelTable} WHEN NEW.ChannelName = 'AI1' BEGIN UPDATE {SampleChunkStore.ChannelTable} SET ChannelName = 'AI0' WHERE ID = NEW.ID")]
    [InlineData($"AFTER INSERT ON {SampleChunkStore.ChunkTable} WHEN NEW.Stream = 1 BEGIN UPDATE {SampleChunkStore.ChunkTable} SET Data = (SELECT Data FROM {SampleChunkStore.ChunkTable} WHERE Stream = 0) WHERE ID = NEW.ID")]
    public void A_copy_that_is_not_the_same_is_not_used(string fault)
    {
        Store(1, 2000);
        var before = ReadRows(1);
        LeaveACopy(); // makes the tables
        Execute($"CREATE TRIGGER t {fault}; END");
        Assert.Equal(ConversionResult.NotPossible, Convert(1));
        AssertNotChanged(before);
        Assert.Contains("its copy was not the same", Assert.Single(_logger.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void Without_space_for_a_copy_nothing_starts()
    {
        Store(1, 2000);
        var before = ReadRows(1);
        var converter = new RecordingConverter(_contexts, _logger) { FreeSpace = _ => 2000 * RecordingConverter.BytesNeededPerSample - 1 };
        Assert.Equal(ConversionResult.NotEnoughSpace, converter.Convert(1, default));
        AssertNotChanged(before);
        Assert.Equal(ConversionResult.NotFinished, Convert(99));
    }

    [Fact]
    public void A_stop_before_the_end_changes_nothing()
    {
        Store(1, 150_000);
        var before = ReadRows(1);
        using var stop = new CancellationTokenSource();
        var converter = new RecordingConverter(_contexts, _logger) { BeforeSwitch = stop.Cancel };
        Assert.ThrowsAny<OperationCanceledException>(() => converter.Convert(1, stop.Token));
        AssertNotChanged(before);
    }

    /// <summary>
    /// What another window can do between the comparison and the last transaction: change the copy (a conversion of its
    /// own), delete the recording, or delete it and give its ID to a new one.
    /// </summary>
    [Theory]
    [InlineData("a sample of the copy is lost")]
    [InlineData("another copy")]
    [InlineData("deleted")]
    [InlineData("replaced")]
    public void A_change_by_another_window_stops_the_conversion(string change)
    {
        Store(1, 2000);
        var expected = ReadRows(1);
        var converter = new RecordingConverter(_contexts, _logger)
        {
            BeforeSwitch = () =>
            {
                switch (change)
                {
                    case "a sample of the copy is lost":
                        Execute($"DELETE FROM {SampleChunkStore.ChunkTable} WHERE ID = (SELECT MAX(ID) FROM {SampleChunkStore.ChunkTable})");
                        break;
                    case "another copy":
                        Execute($"UPDATE {SampleChunkStore.ChunkTable} SET ID = ID + 100");
                        break;
                    default:
                        Execute("DELETE FROM Samples; DELETE FROM Sessions");
                        expected = [];
                        if (change == "replaced")
                        {
                            Store(1, 2000, first: 5);
                            expected = ReadRows(1);
                        }

                        break;
                }
            },
        };
        Assert.Equal(ConversionResult.NotFinished, converter.Convert(1, default));
        AssertNotChanged(expected);
    }

    /// <summary>
    /// The conversion ends at the worst moment of an export: before the first command with the text. The channel lists do not
    /// name each channel (#1003), or name one with no samples. The file must have the column of each channel.
    /// </summary>
    [Theory]
    [InlineData("AI0", "SELECT RecordingId FROM Sessions")] // the columns are from the lists, and the samples from the chunks
    [InlineData("AI0", "SELECT DISTINCT")] // the columns of the second try
    [InlineData("AI0 AI1 AI5", "SELECT DISTINCT")]
    [InlineData("AI0 AI1 AI5", "SELECT EXISTS (SELECT 1 FROM sqlite_master")]
    public async Task An_export_during_a_conversion_has_each_channel(string listed, string before)
    {
        Store(1, 8000, oneDevice: true);
        LoggingSession session;
        await using (var context = _contexts.CreateDbContext())
        {
            context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
            {
                LoggingSessionID = 1, DeviceSerialNo = "S1", DeviceName = "Nyquist", SamplingFrequencyHz = 1000,
                Channels = SessionDeviceMetadata.SerializeChannels([.. listed.Split(' ').Select(name => new RecordedChannel(name, name, false))]),
            });
            await context.SaveChangesAsync();
            session = await context.Sessions.AsNoTracking().SingleAsync();
        }

        var whole = Csv(_contexts);
        Assert.Contains("AI1", whole.Split('\n')[0], StringComparison.Ordinal);
        var during = new Before(TestDatabase.Options(_path), before, () =>
        {
            Assert.Equal(ConversionResult.Converted, Convert(1));
            for (var i = 0; i < 600 && ReadRows(1).Count > 1; i++) { Thread.Sleep(100); }
            Assert.Single(ReadRows(1)); // the marker
        });

        Assert.Equal(whole, Csv(during));
        Assert.True(during.IsDone);
        await PurgeEnds();
        Assert.Equal(whole, Csv(_contexts));

        string Csv(IDbContextFactory<LoggingContext> contexts)
        {
            var file = Path.Combine(_directory, $"{Guid.NewGuid():N}.csv");
            Assert.True(new OptimizedLoggingSessionExporter(contexts).ExportLoggingSession(session, file, true, null!, CancellationToken.None, 0, 1));
            return File.ReadAllText(file);
        }
    }

    /// <summary>
    /// SQLite writes all bytes of a row again when its size changes, and a number in it can change the size. The start of a
    /// recording waits for the switch, so it must not write the samples again.
    /// </summary>
    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(0, 4)]
    [InlineData(1, 4)]
    [InlineData(2, 2)]
    [InlineData(127, 2)]
    [InlineData(128, 2)]
    [InlineData(300, 2)]
    public void The_switch_does_not_write_the_samples_again(int id, int devices)
    {
        Store(id, 300_000);
        // The others have nearly all samples.
        if (devices > 2) { Execute($"UPDATE Samples SET DeviceSerialNo = 'S' || (3 + ID % {devices - 2}) WHERE ID > 10000"); }
        using var reader = Open();
        var log = -1L;
        var converter = new RecordingConverter(_contexts, _logger)
        {
            BeforeSwitch = () =>
            {
                Execute("CREATE TRIGGER KeepRows BEFORE DELETE ON Samples BEGIN SELECT RAISE(ABORT, 'the purge waits'); END");
                Execute("PRAGMA wal_checkpoint(TRUNCATE)");
                // While this one reads, no other connection can remove the log.
                SampleChunkStore.Command(reader, "BEGIN; SELECT ID FROM Sessions").ExecuteScalar();
                log = new FileInfo(_path + "-wal").Length;
            },
        };

        var before = ReadRows(id);
        Assert.Equal(ConversionResult.Converted, converter.Convert(id, default));

        Assert.Equal(before, ReadChunks(id));
        Assert.Equal(devices, Scalar("SELECT COUNT(DISTINCT Stream) FROM SampleChunks"));
        var bytes = Scalar("SELECT SUM(LENGTH(Data)) FROM SampleChunks");
        Assert.Equal(0, log);
        Assert.InRange(new FileInfo(_path + "-wal").Length, 1, bytes / 4);
    }

    /// <summary>A copy of an earlier recording can get the ID of a deleted one after <see cref="OldRecordings"/> read the IDs.</summary>
    [Fact]
    public void An_imported_earlier_recording_stays_in_rows()
    {
        Store(1, 100);
        Execute("UPDATE Sessions SET PreviousFirstSampleId = 5");
        var before = ReadRows(1);

        Assert.Equal(ConversionResult.NotFinished, Convert(1));
        AssertNotChanged(before);
    }

    /// <summary>A write in a damaged database can damage more of it. The damage is in another place than the recording.</summary>
    [Fact]
    public async Task Nothing_is_converted_in_a_damaged_database()
    {
        Store(1, 20_000);
        Store(2, 20_000);
        Assert.Equal(ConversionResult.Converted, Convert(2));
        await PurgeEnds();
        Execute("PRAGMA wal_checkpoint(TRUNCATE)");
        var root = Scalar("SELECT rootpage FROM sqlite_master WHERE name = 'IX_SampleChunks_Session'");
        await using (var file = File.OpenWrite(_path))
        {
            file.Seek((root - 1) * 4096, SeekOrigin.Begin);
            file.Write(new byte[4096]);
        }

        var before = ReadRows(1);
        Assert.Equal(0, await OldRecordings.Start(_contexts, _logger, () => false, TimeSpan.Zero).WaitAsync(TimeSpan.FromMinutes(1)));

        Assert.Contains(_logger.Warnings, line => line.Contains("is damaged", StringComparison.Ordinal));
        Assert.Equal(before, ReadRows(1));
    }

    /// <summary>The look for damage reads the whole file, so it gives way to the app, and to the end of the app.</summary>
    [Fact]
    public void The_look_for_damage_stops_when_the_app_needs_the_database()
    {
        Store(1, 100_000);
        using var cancel = new CancellationTokenSource();
        Assert.Null(OldRecordings.IsSound(_contexts, () => true, cancel.Token));
        Assert.True(OldRecordings.IsSound(_contexts, () => false, cancel.Token));
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => OldRecordings.IsSound(_contexts, () => false, cancel.Token));
    }

    /// <summary>
    /// Review of PR #1499: another window converts the recording after this one found it in rows. The rows are still there, and a second
    /// copy of them must not be added to the chunks.
    /// </summary>
    [Fact]
    public async Task Two_windows_that_convert_one_recording_give_each_sample_one_time()
    {
        Store(1, 2000);
        var before = ReadRows(1);
        Execute("CREATE TRIGGER KeepRows BEFORE DELETE ON Samples BEGIN SELECT RAISE(ABORT, 'the purge waits'); END");
        var converter = new RecordingConverter(_contexts, _logger)
        {
            FreeSpace = _ =>
            {
                Assert.Equal(ConversionResult.Converted, Convert(1));
                return long.MaxValue;
            },
        };

        Assert.Equal(ConversionResult.NotFinished, converter.Convert(1, default));
        Assert.Equal(before, ReadChunks(1));
        await PurgeEnds();
        Assert.Equal(2001, ReadRows(1).Count); // with the marker: the purge did not come before the second conversion

        Execute("DROP TRIGGER KeepRows");
        await PurgeEnds();
        AssertCompact(1, before);
    }

    /// <summary>
    /// The user deletes the recording while its rows still wait for the purge, and also while a conversion that a
    /// crash stopped has left a copy.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_delete_removes_everything(bool isConverted)
    {
        Store(1, 2000);
        if (isConverted)
        {
            Assert.Equal(ConversionResult.Converted, Convert(1));
        }
        else
        {
            LeaveACopy();
        }

        var repository = new SessionDataRepository(_contexts, _logger);
        LoggingSession session;
        await using (var context = _contexts.CreateDbContext()) { session = await context.Sessions.AsNoTracking().SingleAsync(); }
        repository.DeleteSession(session);
        await repository.WhenDeletedSamplesRemoved();
        Assert.Empty(ReadRows(1));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Sessions"));
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM {SampleChunkStore.ChunkTable}"));
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM {SampleChunkStore.ChannelTable}"));
    }

    /// <summary>The copy that a crash leaves is not a recording: it is not in the list, and the recording is read from its rows.</summary>
    [Fact]
    public async Task A_copy_that_a_crash_left_is_not_seen_and_goes_with_the_next_try()
    {
        Store(1, 2000);
        var before = ReadRows(1);
        LeaveACopy();
        using (var context = _contexts.CreateDbContext())
        {
            Assert.Empty(SampleChunkStore.ReadSessionIds(context));
            Assert.Equal(2000, SampleChunkStore.CountSamples(context, 1));
        }

        var manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"));
        Assert.Equal(1, Assert.Single(manager.LoadPersistedLoggingSessions()).ID);
        Assert.Equal(before, ReadRows(1));

        Assert.Equal(ConversionResult.Converted, Convert(1));
        await PurgeEnds();
        AssertCompact(1, before);
    }

    /// <summary>
    /// The app needs the database in the middle of the copy or of the comparison. The recording does not change, and
    /// the next call uses the chunks that are there.
    /// </summary>
    [Theory]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(4, 4)] // the comparison: 65,536 rows three times, and the last 3,392
    public async Task A_pause_keeps_the_copy_and_the_next_call_goes_on(int pauseAt, int chunksKept)
    {
        Store(1, 200_000, oneDevice: true);
        var before = ReadRows(1);
        var asked = 0;
        var converter = new RecordingConverter(_contexts, _logger);
        Assert.Equal(ConversionResult.Paused, converter.Convert(1, default, () => ++asked == pauseAt));
        Assert.Equal(before, ReadRows(1));
        Assert.Empty(ReadChunks(1));
        var kept = ChunkIds();
        Assert.Equal(chunksKept, kept.Count);

        Assert.Equal(ConversionResult.Converted, converter.Convert(1, default, () => false));
        Assert.Equal(kept, ChunkIds().Take(chunksKept));
        await PurgeEnds();
        AssertCompact(1, before);
    }

    /// <summary>A copy that is not of this recording, or not a start of it, is not used, and the recording is converted.</summary>
    [Theory]
    [InlineData("another value")]
    [InlineData("another order")]
    [InlineData("more rows")]
    [InlineData("damaged")]
    public async Task A_copy_from_before_that_is_not_the_same_starts_again(string copy)
    {
        Store(1, 2000);
        var before = ReadRows(1);
        LeaveACopy(copy switch
        {
            "another value" => [Sample(1, 0), Sample(1, 6)],
            "another order" => [Sample(1, 5), Sample(1, 0)],
            "more rows" => [.. Enumerable.Range(0, 2001).Select(n => Sample(1, n))],
            _ => [Sample(1, 0)],
        });
        if (copy == "damaged") { Execute($"UPDATE {SampleChunkStore.ChunkTable} SET Data = X'00'"); }

        Assert.Equal(ConversionResult.Converted, Convert(1));
        await PurgeEnds();
        AssertCompact(1, before);
    }

    [Fact]
    public void Without_space_the_copy_from_before_goes_too()
    {
        Store(1, 2000);
        var before = ReadRows(1);
        LeaveACopy();
        var converter = new RecordingConverter(_contexts, _logger) { FreeSpace = _ => 1998 * RecordingConverter.BytesNeededPerSample - 1 };
        Assert.Equal(ConversionResult.NotEnoughSpace, converter.Convert(1, default));
        AssertNotChanged(before);
    }

    [Fact]
    public async Task All_old_recordings_are_converted_when_the_app_does_not_need_the_database()
    {
        Store(1, 100_000);
        Store(2, 3000);
        Store(3, 2000);
        Store(4, 1000);
        Store(5, 500);
        Execute("UPDATE Sessions SET Status = 1 WHERE ID = 4"); // an import that runs
        Execute("UPDATE Sessions SET PreviousFirstSampleId = 7 WHERE ID = 5"); // a copy that PreviousSessionImport knows by its rows
        Assert.Equal(ConversionResult.Converted, Convert(3));
        await PurgeEnds();
        var before = new[] { 1, 2, 4, 5 }.ToDictionary(id => id, ReadRows);
        var isBusy = true;
        var all = OldRecordings.Start(_contexts, _logger, () => Volatile.Read(ref isBusy), TimeSpan.Zero);
        Assert.Same(all, OldRecordings.Start(_contexts, _logger, () => false, TimeSpan.Zero));
        await Task.Delay(200);
        Assert.Equal(3000, ReadRows(2).Count);
        Assert.Empty(ReadChunks(2));

        Volatile.Write(ref isBusy, false);
        Assert.Equal(2, await all.WaitAsync(TimeSpan.FromMinutes(1)));
        AssertCompact(1, before[1]);
        AssertCompact(2, before[2]);
        Assert.Equal(before[4], ReadRows(4));
        Assert.Equal(before[5], ReadRows(5));
        Assert.Equal(["Recording 3", "Recording 2", "Recording 1"], _logger.Informations
            .Where(line => line.Contains("is in the compact format now")).Select(line => line[line.IndexOf("Recording", StringComparison.Ordinal)..][..11]));
    }

    /// <summary>
    /// The one-time rewrite of the start of the app (#1039) holds the write lock, for minutes in a large database. Each
    /// recording would fail, and the conversion would wait for the next start.
    /// </summary>
    [Fact]
    public async Task The_conversion_starts_after_the_rewrite_that_gives_the_space_back()
    {
        Store(1, 2000);
        var before = ReadRows(1);
        Assert.Equal(0, Scalar("PRAGMA auto_vacuum"));
        using var rewrites = new ManualResetEventSlim();
        using var mayEnd = new ManualResetEventSlim();
        var rewrite = DeletedSamplePurge.Request(_contexts, _logger, new DeletedSamplePurge.IdleStore(new SessionStoreGate(), () =>
        {
            rewrites.Set();
            Assert.True(mayEnd.Wait(TimeSpan.FromMinutes(1)));
            return false;
        }));
        Assert.True(rewrites.Wait(TimeSpan.FromMinutes(1)));

        var asked = new TaskCompletionSource();
        var all = OldRecordings.Start(_contexts, _logger, () => { asked.TrySetResult(); return false; }, TimeSpan.Zero);
        var first = await Task.WhenAny(asked.Task, Task.Delay(500));
        mayEnd.Set();
        Assert.NotSame(asked.Task, first);

        await rewrite.WaitAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await all.WaitAsync(TimeSpan.FromMinutes(1)));
        Assert.Equal(2, Scalar("PRAGMA auto_vacuum"));
        AssertCompact(1, before);
        Assert.Empty(_logger.Warnings);
    }

    /// <summary>A recording that fails at each start must not keep the others from the conversion.</summary>
    [Theory]
    [InlineData(1, 2)]
    [InlineData(3, 0)] // a problem of the database: do not try them all
    public async Task A_recording_that_fails_does_not_stop_the_others(int bad, int expected)
    {
        for (var id = 1; id <= 5; id++) { Store(id, 1000 + id); }
        var before = Enumerable.Range(1, 5).ToDictionary(id => id, ReadRows);
        Assert.Equal(ConversionResult.Converted, Convert(4)); // it makes the tables
        Assert.Equal(ConversionResult.Converted, Convert(5));
        await PurgeEnds();
        Execute($"CREATE TRIGGER Fault BEFORE INSERT ON {SampleChunkStore.ChunkTable} WHEN NEW.LoggingSessionID BETWEEN {SampleChunkStore.CopyId(bad)} AND -1 " +
                "BEGIN SELECT RAISE(ABORT, 'a fault'); END");
        Assert.Equal(expected, await OldRecordings.Start(_contexts, _logger, () => false, TimeSpan.Zero).WaitAsync(TimeSpan.FromMinutes(1)));
        for (var id = 1; id <= bad; id++) { Assert.Equal(before[id], ReadRows(id)); }
        for (var id = bad + 1; id <= 5; id++) { AssertCompact(id, before[id]); }
    }

    /// <summary>DELETE ALL calls it before it moves the file.</summary>
    [Fact]
    public async Task A_stop_waits_until_the_conversion_has_ended()
    {
        Store(1, 200_000);
        var before = ReadRows(1);
        var started = new TaskCompletionSource();
        var all = OldRecordings.Start(_contexts, _logger, () => { started.TrySetResult(); return false; }, TimeSpan.Zero);
        await started.Task.WaitAsync(TimeSpan.FromMinutes(1));
        OldRecordings.Stop(_path);
        Assert.True(all.IsCompleted);
        Assert.Equal(0, await all);
        AssertNotChanged(before);
        OldRecordings.Stop(_path); // with nothing to stop
    }

    /// <summary>The user turned the conversion off after a part of a copy was made.</summary>
    [Fact]
    public async Task A_copy_that_nothing_goes_on_with_is_removed()
    {
        Store(1, 2000);
        Store(2, 2000);
        Assert.Equal(ConversionResult.Converted, Convert(2));
        await PurgeEnds();
        var before = ReadRows(1);
        var compact = ReadChunks(2);
        LeaveACopy();
        OldRecordings.RemoveCopies(_contexts, _logger);
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM {SampleChunkStore.ChunkTable} WHERE LoggingSessionID < 0"));
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM {SampleChunkStore.ChannelTable} WHERE LoggingSessionID < 0"));
        Assert.Equal(before, ReadRows(1));
        AssertCompact(2, compact);
    }

    /// <summary>
    /// The process ends at a random moment of the copy, the comparison, the last transaction or the purge. The
    /// recording is always complete, and the next process finishes the work.
    /// </summary>
    [Fact]
    public async Task The_end_of_the_process_costs_no_sample()
    {
        const int Kills = 5;
        for (var id = 1; id <= Kills; id++) { Store(id, 200_000, first: id * 10); }
        var before = Enumerable.Range(1, Kills).ToDictionary(id => id, ReadRows);
        var random = new Random();
        for (var id = 1; id <= Kills; id++)
        {
            ChildProcess.RunAndKill(
                [ChildProcess.ConvertRecording, _path, id.ToString(CultureInfo.InvariantCulture)], _directory, TimeSpan.FromMilliseconds(random.Next(2500)));
            var chunks = ReadChunks(id);
            Assert.Equal(before[id], chunks.Count > 0 ? chunks : ReadRows(id));
        }

        for (var id = 1; id <= Kills; id++)
        {
            Assert.Contains(Convert(id), new[] { ConversionResult.Converted, ConversionResult.AlreadyCompact });
        }

        await PurgeEnds();
        foreach (var (id, samples) in before) { AssertCompact(id, samples); }
        Assert.Equal("ok", ScalarText("PRAGMA integrity_check"));
    }

    /// <summary>The probe of the test above: a start of the app that converts, and then waits for the kill.</summary>
    internal static void ConvertInAProcessOfItsOwn(string path, int id)
    {
        var contexts = TestDatabase.Contexts(path);
        Console.WriteLine("started");
        DeletedSamplePurge.Request(contexts, new RecordingAppLogger());
        new RecordingConverter(contexts, new RecordingAppLogger()).Convert(id, default);
        Thread.Sleep(Timeout.Infinite);
    }

    /// <summary>Runs the action one time, before the first command that has the text.</summary>
    private sealed class Before(DbContextOptions<LoggingContext> options, string text, Action action) : IDbContextFactory<LoggingContext>
    {
        public bool IsDone { get; private set; }

        public LoggingContext CreateDbContext()
        {
            var context = new LoggingContext(options);
            context.Database.OpenConnection();
            SQLitePCL.raw.sqlite3_trace(((SqliteConnection)context.Database.GetDbConnection()).Handle, (_, sql) =>
            {
                if (IsDone || !sql.Contains(text, StringComparison.Ordinal)) { return; }
                IsDone = true;
                action();
            }, null);
            return context;
        }
    }

    private ConversionResult Convert(int id) => new RecordingConverter(_contexts, _logger).Convert(id, default);

    private Task PurgeEnds() => DeletedSamplePurge.Request(_contexts, _logger).WaitAsync(TimeSpan.FromMinutes(1));

    private void LeaveACopy() => LeaveACopy([Sample(1, 0), Sample(1, 1)]);

    private void LeaveACopy(List<DataSample> samples)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        SampleChunkStore.Append(connection, 1, samples, SampleChunkStore.CopyId(1));
        transaction.Commit();
    }

    private List<long> ChunkIds()
    {
        using var connection = Open();
        using var command = SampleChunkStore.Command(connection, $"SELECT ID FROM {SampleChunkStore.ChunkTable} ORDER BY ID");
        using var reader = command.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read()) { ids.Add(reader.GetInt64(0)); }
        return ids;
    }

    private void Store(int id, int samples, int first = 0, bool oneDevice = false)
    {
        using var context = _contexts.CreateDbContext();
        using var transaction = context.Database.BeginTransaction();
        context.Sessions.Add(new LoggingSession(id, $"Recording {id}") { SampleCount = samples });
        context.SaveChanges();
        context.InsertSamples([.. Enumerable.Range(first, samples).Select(n => Sample(id, n, oneDevice))]);
        transaction.Commit();
    }

    private static DataSample Sample(int id, int n, bool oneDevice = false) => new()
    {
        LoggingSessionID = id, TimestampTicks = Start + n / 4 * 10_000 - (n > 100_000 ? 50_000_000 : 0), ChannelName = $"AI{n % 2}",
        Value = (n % 1000) switch { 3 => -0.0, 5 => double.PositiveInfinity, 7 => double.Epsilon, _ => Math.Sin(n) * 5 },
        DeviceSerialNo = oneDevice || n / 2 % 2 == 0 ? "S1" : "S2", DeviceName = "", Type = ChannelType.Analog, Color = n < 1200 ? "#FFFF0000" : "#FF00FF00",
    };

    private IAsyncEnumerable<string> Export(int id = 1)
    {
        using var context = _contexts.CreateDbContext();
        var source = new LoggingSessionSampleSource(context.Sessions.AsNoTracking().Single(s => s.ID == id), _contexts);
        _ = source.Channels;
        return source.StreamSamplesAsync(default).Select(row => row.ToString()!);
    }

    private void AssertCompact(int id, List<(string, string, string, long, long)> expected)
    {
        Assert.Equal([SampleChunkStore.MarkerChannel], ReadRows(id).Select(row => row.Item2));
        Assert.Equal(expected, ReadChunks(id));
    }

    private void AssertNotChanged(List<(string, string, string, long, long)> expected)
    {
        Assert.Equal(expected, ReadRows(1));
        using var context = _contexts.CreateDbContext();
        context.Database.OpenConnection();
        if (!SampleChunkStore.Exists(context.Database.GetDbConnection())) { return; }
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM {SampleChunkStore.ChunkTable}"));
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM {SampleChunkStore.ChannelTable}"));
    }

    // In the order of the samples of one channel. The stores can give two devices' samples of one time in another order.
    private static List<(string, string, string, long, long)> ByChannel(IEnumerable<(string Serial, string Name, string Color, long, long)> samples) =>
        [.. samples.OrderBy(s => (s.Serial, s.Name, s.Color))];

    private List<(string, string, string, long, long)> ReadRows(int id)
    {
        using var connection = Open();
        using var command = SampleChunkStore.Command(
            connection, "SELECT DeviceSerialNo, ChannelName, Color, TimestampTicks, Value FROM Samples WHERE LoggingSessionID = @id ORDER BY TimestampTicks, ID", ("@id", id));
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string, string, long, long)>();
        while (reader.Read())
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), BitConverter.DoubleToInt64Bits(reader.GetDouble(4))));
        }

        return ByChannel(rows);
    }

    private List<(string, string, string, long, long)> ReadChunks(int id)
    {
        using var connection = Open();
        using var session = ChunkedSession.TryOpen(connection, id);
        var rows = new List<(string, string, string, long, long)>();
        for (var reader = session?.ReadRows(); reader?.Read() == true;)
        {
            var label = session!.Channels[reader.Channel].Label;
            rows.Add((label.DeviceSerialNo, label.ChannelName, label.Color, reader.Ticks, BitConverter.DoubleToInt64Bits(reader.Value)));
        }

        return ByChannel(rows);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(TestDatabase.ConnectionString(_path));
        connection.Open();
        return connection;
    }

    private long Scalar(string sql)
    {
        using var connection = Open();
        using var command = SampleChunkStore.Command(connection, sql);
        return command.ExecuteScalar() as long? ?? 0;
    }

    private string? ScalarText(string sql)
    {
        using var connection = Open();
        using var command = SampleChunkStore.Command(connection, sql);
        return command.ExecuteScalar() as string;
    }

    private void Execute(string sql)
    {
        using var connection = Open();
        using var command = SampleChunkStore.Command(connection, sql);
        command.ExecuteNonQuery();
    }
}
