using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Review of PR #894 (issue #888): when the database writer still holds samples after the save's
/// wait, the save reports the count as not confirmed and writes no count. A partial count would
/// stay for ever, because the backfill repairs only a null count. Once the late rows are
/// committed, the save tries again. When the app ended before, the next start counts all of them.
/// </summary>
/// <remarks>
/// A real <see cref="LoggingManager"/>, a real <see cref="DatabaseLogger"/> and a migrated SQLite
/// file. The writer's context factory fails while the test says so, which holds its batch for a
/// retry, as a locked data directory does. The manager's own factory always works.
/// </remarks>
public sealed class SessionSaveConfirmationTests : IDisposable
{
    private const string Serial = "SERIAL-SAVE-888";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "save-888-" + Guid.NewGuid().ToString("N"));

    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly SwitchableContexts _writerContexts;
    private readonly LoggingManager _manager;
    private readonly DatabaseLogger _writer;
    private readonly SessionStoreGate _store = new();
    private readonly TestChannel _channel = new("AI0", Serial);

    public SessionSaveConfirmationTests()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        _contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(_contexts, path);
        _writerContexts = new SwitchableContexts(path);
        _manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"))
        {
            CurrentMode = LoggingMode.Stream,
            SessionSaveWait = TimeSpan.FromMilliseconds(500),
            LateSaveInterval = Timeout.InfiniteTimeSpan,
            SessionStore = _store,
        };
        _writer = new DatabaseLogger(_writerContexts);
        _manager.AddLogger(_writer);
        _manager.Subscribe(_channel);
    }

    public void Dispose()
    {
        _writerContexts.Fail = false;
        _manager.Active = false;
        _writer.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>One whole frame: the sample, then the device message that ends the frame (#1037).</summary>
    private void Sample(double value)
    {
        _channel.Publish(new DataSample
        {
            Value = value,
            TimestampTicks = DateTime.UtcNow.Ticks,
            DeviceName = "Nq1",
            ChannelName = _channel.Name,
            DeviceSerialNo = Serial,
            Color = "#FF0000",
            Type = ChannelType.Analog,
        });
        _manager.HandleDeviceMessage(_channel, new DeviceMessage { DeviceName = "Nq1", DeviceSerialNo = Serial });
    }

    private long? StoredCount(int sessionId)
    {
        using var context = _contexts.CreateDbContext();
        return context.Sessions.Single(s => s.ID == sessionId).SampleCount;
    }

    [Fact]
    public async Task A_commit_that_completes_after_the_wait_leaves_the_count_unset_until_the_next_start()
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        var session = _manager.Session;

        // A second window that starts now must not count this recording as 0: nothing repairs that.
        var thisWindow = TestDatabase.RegisterAsAnotherWindow(Path.Combine(_directory, "DAQiFiDatabase.db"));
        NewWindow().LoadPersistedLoggingSessions();
        Assert.Null(StoredCount(session.ID));

        _writerContexts.Fail = true;
        Sample(1);
        Sample(2);
        Sample(3);

        _manager.Active = false; // STOP while the writer cannot commit

        var saved = await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Null(saved);
        Assert.True(_writer.HasUnsavedSamples, "The writer was expected to still hold the samples.");
        Assert.Null(StoredCount(session.ID));
        Assert.Null(session.SampleCount);

        // The delayed commit: the writer can write again and drains its held batch.
        _writerContexts.Fail = false;
        _writer.WaitForIdle(TimeSpan.FromSeconds(10));
        Assert.False(_writer.HasUnsavedSamples, "The writer did not commit after it recovered.");
        Assert.Null(StoredCount(session.ID));

        // A list read leaves a recording of this process (#1181): the save of the recording counts it. Here
        // that save does not try again, as when the app ends too early.
        _manager.GetLoggingSessionsSnapshot();
        Assert.Null(StoredCount(session.ID));

        // Nor does a second window, while this one runs.
        NewWindow().LoadPersistedLoggingSessions();
        Assert.Null(StoredCount(session.ID));

        // This process ends. The next load is the next start: a new process, so a new manager.
        thisWindow.Dispose();
        NewWindow().LoadPersistedLoggingSessions();

        Assert.Equal(3, StoredCount(session.ID));
    }

    /// <summary>
    /// #1676: a phone recorded until its storage was full, and the recording had no sample count until the next start
    /// of the app. The count comes as soon as the writer can store the last samples.
    /// </summary>
    [Fact]
    public async Task The_count_comes_when_the_writer_can_store_the_last_samples()
    {
        _manager.LateSaveInterval = TimeSpan.FromMilliseconds(50);
        _manager.Active = true;
        var session = _manager.Session;
        _writerContexts.Fail = true;
        Sample(1);
        Sample(2);
        _manager.Active = false; // STOP while the writer cannot commit
        Assert.Null(await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(20)));
        await Task.Delay(300); // some tries while it still cannot
        Assert.Null(session.SampleCount);

        _writerContexts.Fail = false; // the user made room

        await Eventually.True(() => session.SampleCount == 2, "The recording got no count.");
        Assert.Equal(2, StoredCount(session.ID));
    }

    /// <summary>#1676: the samples are stored, and then there is no room for the count.</summary>
    [Fact]
    public async Task The_count_comes_when_only_its_own_write_failed()
    {
        _manager.LateSaveInterval = TimeSpan.FromMilliseconds(50);
        _manager.Active = true;
        var session = _manager.Session;
        Sample(1);
        Assert.True(_writer.WaitForIdle(TimeSpan.FromSeconds(60)), "The writer did not finish.");
        Execute("CREATE TRIGGER Full BEFORE UPDATE OF SampleCount ON Sessions BEGIN SELECT RAISE(ABORT, 'full'); END");
        _manager.Active = false; // STOP
        Assert.Null(await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(20)));

        Execute("DROP TRIGGER Full");

        await Eventually.True(() => session.SampleCount == 1, "The recording got no count.");
        Assert.Equal(1, StoredCount(session.ID));
    }

    /// <summary>
    /// DELETE ALL moves the database file, so a late try must not write while the purge has the store. Between the
    /// tries nothing stops the purge. When the purge failed, the recording is still there and gets its count.
    /// </summary>
    [Fact]
    public async Task A_late_count_waits_for_DELETE_ALL_and_does_not_block_it()
    {
        _manager.LateSaveInterval = TimeSpan.FromMilliseconds(50);
        _manager.Active = true;
        var session = _manager.Session;
        Sample(1);
        Assert.True(_writer.WaitForIdle(TimeSpan.FromSeconds(60)), "The writer did not finish.");
        Execute("CREATE TRIGGER Full BEFORE UPDATE OF SampleCount ON Sessions BEGIN SELECT RAISE(ABORT, 'full'); END");
        _manager.Active = false; // STOP
        Assert.Null(await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(20)));

        IDisposable? purge = null;
        await Eventually.True(() => (purge = _store.TryBeginPurge()) is not null, "The late tries blocked DELETE ALL.");
        Execute("DROP TRIGGER Full");
        await Task.Delay(500); // some tries
        Assert.Null(StoredCount(session.ID));
        Assert.False(_manager.IsSavingSession);

        purge!.Dispose();

        await Eventually.True(() => session.SampleCount == 1, "The recording got no count.");
        Assert.Equal(1, StoredCount(session.ID));
        await Eventually.True(() => !_store.IsImportRunning, "The late try kept its claim.");
    }

    private void Execute(string sql)
    {
        using var context = _contexts.CreateDbContext();
        context.Database.ExecuteSqlRaw(sql);
    }

    /// <summary>
    /// The stream has ended, so its request to keep the computer awake has too. The wait for the save
    /// holds one of its own, also when the writer cannot commit in time.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_wait_for_the_save_keeps_the_computer_awake(bool fails)
    {
        var keepAwake = new RecordingKeepAwake();
        _writer.KeepAwake = keepAwake;
        _writer.SuspendConsumer();
        if (!fails) { _manager.SessionSaveWait = TimeSpan.FromSeconds(30); }
        _manager.IsPreview = false;
        _manager.Active = true;
        Sample(1);

        _manager.Active = false; // STOP
        Assert.True(SpinWait.SpinUntil(() => keepAwake.Acquired == 1, TimeSpan.FromSeconds(10)), "The save made no request.");
        if (!fails)
        {
            Assert.Equal(1, keepAwake.Held);
            _writer.ResumeConsumer();
        }

        var saved = await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(fails ? null : 1L, saved);
        Assert.Equal(0, keepAwake.Held);
        if (fails) { _writer.ResumeConsumer(); }
    }

    /// <summary>
    /// The save runs on the pool, and the session is bound to the list.
    /// </summary>
    [Fact]
    public async Task The_save_sets_the_count_on_the_ui_thread()
    {
        _manager.SessionSaveWait = TimeSpan.FromSeconds(60); // a busy computer can take longer than 500 ms
        var ui = new TestUiThread();
        _manager.UiThread = ui;
        _manager.IsPreview = false;
        _manager.Active = true;
        var session = _manager.Session;
        var setOnUiThread = new List<bool>();
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LoggingSession.SampleCount)) { setOnUiThread.Add(ui.IsCurrent); }
        };
        Sample(1);
        _manager.Active = false;

        Assert.Equal(1, await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Equal([true], setOnUiThread);
    }

    /// <summary>Another start of the app on the same database.</summary>
    private LoggingManager NewWindow() =>
        new(_contexts, Path.Combine(_directory, "profiles.xml")) { CurrentMode = LoggingMode.Stream };

    /// <summary>
    /// A second window starts while this one records and has no sample yet. The start-up of the second
    /// window removes empty rows, but not this one: this window still writes into it. Before, the
    /// second window's own recording got the ID, and the samples of this window went into it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_second_window_that_starts_leaves_the_row_of_a_run_with_no_samples_yet(bool rowOnlyPrepared)
    {
        _manager.SessionSaveWait = TimeSpan.FromSeconds(60); // a busy computer can take longer than 500 ms
        using var thisWindow = TestDatabase.RegisterAsAnotherWindow(Path.Combine(_directory, "DAQiFiDatabase.db"));
        if (rowOnlyPrepared) { _manager.PrepareApplicationSession(); }
        else { _manager.Active = true; }

        var second = NewWindow();
        second.LoadPersistedLoggingSessions();
        second.Active = true;

        _manager.Active = true; // takes the prepared row; no change when the run is on already
        var session = _manager.Session;
        Sample(1);
        Sample(2);
        Assert.True(_writer.WaitForIdle(TimeSpan.FromSeconds(60)), "The writer did not finish.");
        _manager.Active = false;

        using (var context = _contexts.CreateDbContext())
        {
            Assert.Empty(context.SamplesOf(second.Session.ID));
            Assert.Equal(session.RecordingId, context.Sessions.Single(s => s.ID == session.ID).RecordingId);
        }
        Assert.Equal(2, await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Equal(2, StoredCount(session.ID));
        second.Active = false;
    }

    /// <summary>
    /// A second window lists the recording that this one still makes, and the user deletes it there.
    /// Before, the row and its ID went, and the next recording of the second window got the ID and the
    /// later samples of this window. The delete is refused until this window has saved the recording.
    /// </summary>
    [Fact]
    public async Task A_second_window_cannot_delete_a_recording_that_this_one_still_makes()
    {
        _manager.SessionSaveWait = TimeSpan.FromSeconds(60); // a busy computer can take longer than 500 ms
        _manager.Active = true;
        var session = _manager.Session;
        Sample(1);
        Assert.True(_writer.WaitForIdle(TimeSpan.FromSeconds(60)), "The writer did not finish.");

        using var thisWindow = TestDatabase.RegisterAsAnotherWindow(Path.Combine(_directory, "DAQiFiDatabase.db"));
        var repository = new SessionDataRepository(_contexts, new RecordingAppLogger());
        var listed = Assert.Single(NewWindow().LoadPersistedLoggingSessions());
        var refusal = Record.Exception(() => repository.DeleteSession(listed));

        await DeletedSamplePurge.Request(_contexts, new RecordingAppLogger());
        var second = NewWindow();
        second.Active = true;
        Sample(2);
        Assert.True(_writer.WaitForIdle(TimeSpan.FromSeconds(60)), "The writer did not finish.");

        using (var context = _contexts.CreateDbContext())
        {
            Assert.Empty(context.SamplesOf(second.Session.ID));
            Assert.Equal(2, context.SamplesOf(session.ID).Count);
        }
        Assert.IsType<SessionNotFinishedException>(refusal);
        second.Active = false;

        // Saved, so it can go, also while the first window stays open.
        _manager.Active = false;
        Assert.Equal(2, await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(60)));
        repository.DeleteSession(listed);
        Assert.Empty(NewWindow().LoadPersistedLoggingSessions());
    }

    /// <summary>
    /// The list can still have an entry of a recording that another window deleted. The plot reads by
    /// ID, so when a new recording gets that ID, the old entry would show its samples under the old
    /// name. The new recording takes the place of the entry.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_recording_takes_the_place_of_an_old_entry_with_its_ID(bool imported)
    {
        _manager.Active = true;
        var recording = _manager.Session;
        var other = new LoggingSession(recording.ID + 1, "Other");
        _manager.LoggingSessions.Add(new LoggingSession(recording.ID, "Deleted in another window"));
        _manager.LoggingSessions.Add(other);
        Sample(1);

        if (imported) { _manager.AddImportedSession(recording); }
        _manager.Active = false;
        await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal([other, recording], _manager.LoggingSessions);
    }

    /// <summary>
    /// #1315: a database that could not switch to WAL stays in the "delete" journal mode, where a
    /// commit must wait for each reader. The save's commit did not wait: it failed at once with
    /// "database is locked", and the session kept no count until the next start.
    /// </summary>
    [Fact]
    public async Task A_reader_in_a_database_that_is_not_in_WAL_mode_delays_the_count_and_does_not_lose_it()
    {
        _manager.SessionSaveWait = TimeSpan.FromSeconds(60);
        _manager.IsPreview = false;
        _manager.Active = true;
        var session = _manager.Session;
        Sample(1);
        Sample(2);
        Assert.True(_writer.WaitForIdle(TimeSpan.FromSeconds(60)), "The writer did not finish.");

        // An open read, as an export or the Logged Data pane holds it.
        await using var reader = _contexts.CreateDbContext();
        var connection = reader.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("delete", await command.ExecuteScalarAsync());
        command.CommandText = $"BEGIN; SELECT SUM(Rows) FROM {SampleChunkStore.ChunkTable};";
        Assert.Equal(2L, await command.ExecuteScalarAsync());

        _manager.Active = false; // STOP
        await Task.Delay(1500); // the save has counted, and its commit waits for the reader
        Assert.False(_manager.LastSessionSave.IsCompleted, "The save did not wait for the reader.");

        command.CommandText = "ROLLBACK;";
        await command.ExecuteNonQueryAsync();

        Assert.Equal(2, await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Equal(2, StoredCount(session.ID));
        Assert.Equal(2, session.SampleCount);
    }

    /// <summary>
    /// Review of PR #1344: another writer deletes the recording while its save waits, and its ID can
    /// go to a new recording. The save is then not confirmed, and the new recording keeps no count
    /// of the old one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_recording_deleted_while_its_save_waits_is_not_confirmed(bool idUsedAgain)
    {
        _manager.SessionSaveWait = TimeSpan.FromSeconds(60);
        _manager.IsPreview = false;
        _manager.Active = true;
        var session = _manager.Session;
        Sample(1);
        Sample(2);
        Assert.True(_writer.WaitForIdle(TimeSpan.FromSeconds(60)), "The writer did not finish.");

        await using var other = _contexts.CreateDbContext();
        await using var transaction = await other.Database.BeginTransactionAsync();
        SampleChunkStore.Delete(other.Database.GetDbConnection(), session.ID);
        await other.Samples.Where(s => s.LoggingSessionID == session.ID).ExecuteDeleteAsync();
        await other.Sessions.Where(s => s.ID == session.ID).ExecuteDeleteAsync();
        if (idUsedAgain)
        {
            other.Sessions.Add(new LoggingSession(session.ID, "The next recording"));
            await other.SaveChangesAsync();
        }

        _manager.Active = false; // STOP
        await Task.Delay(1500); // the save has counted, and its update waits for the other writer
        Assert.False(_manager.LastSessionSave.IsCompleted, "The save did not wait for the other writer.");
        await transaction.CommitAsync();

        Assert.Null(await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Null(session.SampleCount);
        await using var context = _contexts.CreateDbContext();
        var stored = await context.Sessions.Where(s => s.ID == session.ID).ToListAsync();
        Assert.Equal(idUsedAgain ? 1 : 0, stored.Count);
        Assert.All(stored, s => Assert.Null(s.SampleCount));
    }

    /// <summary>
    /// The user deletes a stopped recording while the writer still holds its samples for a retry. The
    /// next recording must store its own sample, and nothing of the deleted one.
    /// </summary>
    /// <param name="deleted">False is the control: the same failure and recovery with no delete.</param>
    /// <param name="idUsedAgain">True: the next recording gets the ID of the deleted one. False: a
    /// later recording is stored already, so the ID is not given again.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_recording_deleted_while_the_writer_holds_its_samples_does_not_harm_the_next_one(
        bool deleted, bool idUsedAgain)
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        var session = _manager.Session;
        _writerContexts.Fail = true;
        Sample(1);
        Sample(2);
        Sample(3);
        _manager.Active = false; // STOP while the writer cannot commit
        Assert.Null(await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(_writer.HasUnsavedSamples, "The writer was expected to still hold the samples.");

        if (!idUsedAgain)
        {
            await using var context = _contexts.CreateDbContext();
            context.Sessions.Add(new LoggingSession(session.ID + 1, "Imported"));
            await context.SaveChangesAsync();
        }

        if (deleted)
        {
            var logger = new RecordingAppLogger();
            new SessionDataRepository(_contexts, logger).DeleteSession(session);
            await DeletedSamplePurge.Request(_contexts, logger).WaitAsync(TimeSpan.FromSeconds(20));
        }

        _manager.Active = true;
        var next = _manager.Session;
        _writerContexts.Fail = false; // the writer can write again
        Sample(10);
        _writer.WaitForIdle(TimeSpan.FromSeconds(10));

        Assert.Equal([10.0], StoredValues(next.ID));
        Assert.False(_writer.HasUnsavedSamples, "The writer still holds samples that it cannot store.");
    }

    /// <summary>
    /// Review of PR #1505: the delete, its purge and an import that gets the ID all come between the start of the writer's retry and
    /// its transaction. The import must not get the samples of the deleted recording.
    /// </summary>
    [Fact]
    public async Task An_import_that_gets_the_id_of_a_deleted_recording_gets_no_sample_of_it()
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        var session = _manager.Session;
        _writerContexts.Fail = true;
        Sample(1);
        Sample(2);
        _manager.Active = false; // STOP while the writer cannot commit
        Assert.Null(await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(20)));

        LoggingSession? import = null;
        _writerContexts.Opened = () =>
        {
            _writerContexts.Opened = null;
            var logger = new RecordingAppLogger();
            new SessionDataRepository(_contexts, logger).DeleteSession(session);
            DeletedSamplePurge.Request(_contexts, logger).Wait(TimeSpan.FromSeconds(20));
            import = new ImportedSessionStore(_contexts, logger).Create("Import", DateTime.Now);
        };
        _writerContexts.Fail = false;

        Assert.True(_writer.WaitForIdle(TimeSpan.FromSeconds(20)));
        Assert.Equal(session.ID, import!.ID);
        Assert.Empty(StoredValues(import.ID));
    }

    /// <summary>A delete that did nothing drops no sample: the writer stores them when it can.</summary>
    [Fact]
    public async Task A_refused_delete_costs_no_sample()
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        var session = _manager.Session;
        _writerContexts.Fail = true;
        Sample(1);
        Sample(2);
        _manager.Active = false; // STOP while the writer cannot commit
        Assert.Null(await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Throws<SessionReplacedException>(() =>
            new SessionDataRepository(_contexts, new RecordingAppLogger()).DeleteSession(new LoggingSession(session.ID, "Not this one")));

        _writerContexts.Fail = false;
        Assert.True(_writer.WaitForIdle(TimeSpan.FromSeconds(10)));
        Assert.Equal([1.0, 2.0], StoredValues(session.ID));
    }

    /// <summary>
    /// The user starts the next recording while the save of the last one still waits for the writer.
    /// The samples of the last recording are all stored in that time, so its save must confirm them.
    /// </summary>
    /// <param name="nextRecording">False is the control: the same stop with no next recording.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_recording_that_starts_during_the_save_of_the_last_one_does_not_stop_its_count(bool nextRecording)
    {
        _manager.SessionSaveWait = TimeSpan.FromSeconds(5);
        _manager.IsPreview = false;
        _manager.Active = true;
        var session = _manager.Session;
        _writer.SuspendConsumer(); // a slow writer: the samples are not stored at the stop
        Sample(1);
        Sample(2);
        Sample(3);
        _manager.Active = false; // STOP
        var save = _manager.LastSessionSave;

        using var stop = new CancellationTokenSource();
        var samples = Task.CompletedTask;
        if (nextRecording)
        {
            _manager.Active = true;
            samples = Task.Factory.StartNew(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    Sample(10);
                    Thread.Sleep(1);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        long? saved;
        List<double> storedDuringTheSave = [];
        try
        {
            _writer.ResumeConsumer();
            for (var i = 0; i < 40 && storedDuringTheSave.Count < 3; i++) // 2 s of the 5 s wait
            {
                await Task.Delay(50);
                storedDuringTheSave = StoredValues(session.ID);
            }
            saved = await save.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            await stop.CancelAsync();
            await samples.WaitAsync(TimeSpan.FromSeconds(20));
        }

        Assert.Equal([1.0, 2.0, 3.0], storedDuringTheSave);
        Assert.Equal(3, saved);
        Assert.Equal(3, StoredCount(session.ID));
    }

    private List<double> StoredValues(int sessionId)
    {
        using var context = _contexts.CreateDbContext();
        return context.SamplesOf(sessionId).Select(s => s.Value).OrderBy(v => v).ToList();
    }

    /// <summary>The suite's SQLite factory with a switch that makes each create fail.</summary>
    private sealed class SwitchableContexts(string databasePath) : IDbContextFactory<LoggingContext>
    {
        private volatile bool _fail;

        public bool Fail
        {
            get => _fail;
            set => _fail = value;
        }

        /// <summary>Runs when the writer has opened its connection, before its transaction.</summary>
        public Action? Opened { get; set; }

        public LoggingContext CreateDbContext()
        {
            if (_fail) { throw new IOException("The process cannot access the file because it is being used by another process."); }
            var context = new LoggingContext(TestDatabase.Options(databasePath));
            context.Database.GetDbConnection().StateChange += (_, change) =>
            {
                if (change.CurrentState == System.Data.ConnectionState.Open) { Opened?.Invoke(); }
            };
            return context;
        }
    }

    private sealed class TestChannel : AbstractChannel
    {
        private string _name;

        public TestChannel(string name, string serial)
        {
            _name = name;
            DeviceSerialNo = serial;
        }

        public void Publish(DataSample sample) => NotifyChannelUpdated(this, sample);

        public override string Name
        {
            get => _name;
            set => _name = value;
        }

        public override ChannelDirection Direction { get; set; } = ChannelDirection.Input;
        public override int Index => 0;
        public override string PhysicalName => Daqifi.Avalonia.Tests.Channels.TestChannelNames.Physical(Type, Index);
        public override ChannelType Type => ChannelType.Analog;
        public override bool IsActive => true;
        public override bool IsDigital => false;
        public override bool IsAnalog => true;
    }
}
