using System.Reflection;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Avalonia.Views.Mobile;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #680 review (P2): the mobile APP LOGS list re-reads itself when a recording is committed
/// (<see cref="LoggedSessionsMobileViewModel.RefreshSessions"/>), and that refresh does not close an
/// open delete confirm. It puts fresh objects for the same recordings in the list. A session is
/// equal only to itself, so removing the object the delete was given removed nothing: SQLite lost the
/// session and the list still showed it, for DELETE and for DELETE ALL.
/// </summary>
/// <remarks>
/// <para>The real view model, the real <see cref="SessionDataRepository"/> and a real SQLite file.
/// The list reads that file, so "the list matches SQLite" is measured, not assumed. The delete
/// commands read <c>LoggingManager.Instance.Active</c>, so the mobile host is started, and the
/// collection runs alone: other collections turn logging on.</para>
/// <para>The third test is the P1 case on this head: another writer replaces the recording while
/// the confirm is open. The replacement must survive, and the list must show it.</para>
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileDeleteAfterRefreshTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly DateTime Start = new(2026, 11, 20, 9, 0, 0, 125, DateTimeKind.Local);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "mobile-delete-" + Guid.NewGuid().ToString("N"));

    private readonly SerialTestUi _ui = new();

    /// <summary>Runs on the thread of a load, after it read the database and before the list shows it.</summary>
    private volatile Action? _afterRead;

    private volatile int _listsShown;

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public MobileDeleteAfterRefreshTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
        Daqifi.Desktop.App.InitializeMobile();
    }

    public void Dispose()
    {
        _ui.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public async Task Delete_WithARefreshWhileTheConfirmIsOpen_LeavesTheListMatchingTheDatabase()
    {
        Store(1, "Session_1", Start, samples: 10);
        Store(2, "Session_2", Start.AddMinutes(1), samples: 10);
        var appLogs = await OpenAsync();
        var target = await _ui.Get(() => appLogs.Sessions.Single(s => s.ID == 1));

        var delete = await _ui.Get(() => appLogs.DeleteSessionCommand.ExecuteAsync(target));
        await RefreshWhileTheConfirmIsOpenAsync(appLogs, target);
        await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null));
        await delete.WaitAsync(Timeout);
        await WaitUntilIdleAsync(appLogs);

        Assert.Equal([2], StoredIds());
        Assert.Equal(StoredIds(), await ListedIdsAsync(appLogs));
        Assert.Equal("Session deleted.", await _ui.Get(() => appLogs.StatusMessage));
    }

    [Fact]
    public async Task DeleteAll_WithARefreshWhileTheConfirmIsOpen_LeavesTheListMatchingTheDatabase()
    {
        Store(1, "Session_1", Start, samples: 10);
        Store(2, "Session_2", Start.AddMinutes(1), samples: 10);
        var appLogs = await OpenAsync();
        var first = await _ui.Get(() => appLogs.Sessions[0]);

        var deleteAll = await _ui.Get(() => appLogs.DeleteAllCommand.ExecuteAsync(null));
        await RefreshWhileTheConfirmIsOpenAsync(appLogs, first);
        await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null));
        await deleteAll.WaitAsync(Timeout);
        await WaitUntilIdleAsync(appLogs);

        Assert.Empty(StoredIds());
        Assert.Empty(await ListedIdsAsync(appLogs));
        Assert.Equal("Deleted 2 sessions.", await _ui.Get(() => appLogs.StatusMessage));
    }

    /// <summary>
    /// The refresh is still reading when the user accepts the confirm, which covers the "Loading"
    /// message. Its list is from before the delete, and it came after the delete, so the deleted row
    /// showed again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_AcceptedWhileARefreshStillReads_LeavesTheListMatchingTheDatabase(bool deleteAll)
    {
        Store(1, "Session_1", Start, samples: 10);
        Store(2, "Session_2", Start.AddMinutes(1), samples: 10);
        var appLogs = await OpenAsync();
        var target = await _ui.Get(() => appLogs.Sessions.Single(s => s.ID == 1));
        var delete = await _ui.Get(() => deleteAll
            ? appLogs.DeleteAllCommand.ExecuteAsync(null)
            : appLogs.DeleteSessionCommand.ExecuteAsync(target));
        await WaitUntilAsync(() => appLogs.ConfirmOverlay.IsOpen, "the confirm never opened");

        using var release = new ManualResetEventSlim();
        var hasRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _afterRead = () => { hasRead.TrySetResult(); release.Wait(Timeout); };
        var listsBefore = _listsShown;
        await _ui.Run(appLogs.RefreshSessions);
        await hasRead.Task.WaitAsync(Timeout);
        await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null));
        await Task.WhenAny(delete, Task.Delay(TimeSpan.FromSeconds(1)));
        release.Set();
        await delete.WaitAsync(Timeout);
        await WaitUntilAsync(() => _listsShown > listsBefore, "the refresh never ended");
        await WaitUntilIdleAsync(appLogs);

        Assert.Equal(deleteAll ? [] : [2], StoredIds());
        Assert.Equal(StoredIds(), await ListedIdsAsync(appLogs));
    }

    /// <summary>
    /// #1008: a delete while logging is refused BEFORE the "can't be undone" confirm. It used to ask
    /// first and refuse only after the user accepted.
    /// </summary>
    [Fact]
    public async Task Delete_WhileLogging_IsRefusedBeforeTheConfirmAndDeletesNothing()
    {
        Store(1, "Session_1", Start, samples: 10);
        var appLogs = await OpenAsync();
        var target = await _ui.Get(() => appLogs.Sessions.Single());
        try
        {
            LoggingManager.Instance.Active = true;

            // A delete that reached the confirm would wait for an answer, and time out here.
            await _ui.Get(() => appLogs.DeleteSessionCommand.ExecuteAsync(target)).Unwrap().WaitAsync(Timeout);
        }
        finally
        {
            LoggingManager.Instance.Active = false;
        }

        Assert.False(await _ui.Get(() => appLogs.ConfirmOverlay.IsOpen));
        Assert.Equal([1], StoredIds());
        Assert.Equal("Stop logging before deleting a session.", await _ui.Get(() => appLogs.StatusMessage));
    }

    /// <summary>
    /// #698 (b): logging has stopped, but the stopped session is still being saved in the background.
    /// DELETE ALL waits for the save, asks nothing and deletes nothing. Driven through the saver's
    /// counter, as <c>UpdateBlockerConditionTests</c> does.
    /// </summary>
    [Fact]
    public async Task DeleteAll_WhileTheStoppedSessionIsBeingSaved_IsRefusedAndDeletesNothing()
    {
        Store(1, "Session_1", Start, samples: 10);
        var appLogs = await OpenAsync();
        var counter = typeof(LoggingManager).GetField("_sessionsBeingSaved", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var before = (int)counter.GetValue(LoggingManager.Instance)!;
        try
        {
            counter.SetValue(LoggingManager.Instance, before + 1);

            await _ui.Get(() => appLogs.DeleteAllCommand.ExecuteAsync(null)).Unwrap().WaitAsync(Timeout);
        }
        finally
        {
            counter.SetValue(LoggingManager.Instance, before);
        }

        Assert.False(await _ui.Get(() => appLogs.ConfirmOverlay.IsOpen));
        Assert.Equal([1], StoredIds());
        Assert.Equal([1], await ListedIdsAsync(appLogs));
        Assert.Equal("Wait for the stopped session to finish saving before deleting all sessions.",
                     await _ui.Get(() => appLogs.StatusMessage));
    }

    /// <summary>
    /// #698 (b), after the answer: logging stops while the confirm is open, so its save starts then.
    /// DELETE ALL looks again when the user accepts, and deletes nothing.
    /// </summary>
    [Fact]
    public async Task DeleteAll_WhenASaveStartsWhileTheConfirmIsOpen_IsRefusedAndDeletesNothing()
    {
        Store(1, "Session_1", Start, samples: 10);
        var appLogs = await OpenAsync();
        var counter = typeof(LoggingManager).GetField("_sessionsBeingSaved", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var before = (int)counter.GetValue(LoggingManager.Instance)!;
        try
        {
            var deleteAll = await _ui.Get(() => appLogs.DeleteAllCommand.ExecuteAsync(null));
            await WaitUntilAsync(() => appLogs.ConfirmOverlay.IsOpen, "the confirm never opened");
            counter.SetValue(LoggingManager.Instance, before + 1);
            await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null));
            await deleteAll.WaitAsync(Timeout);
        }
        finally
        {
            counter.SetValue(LoggingManager.Instance, before);
        }

        Assert.Equal([1], StoredIds());
        Assert.Equal([1], await ListedIdsAsync(appLogs));
        Assert.Equal("Wait for the stopped session to finish saving before deleting all sessions.",
                     await _ui.Get(() => appLogs.StatusMessage));
    }

    /// <summary>
    /// The user can open IN THIS APP while the SD CARD half imports, and the list shows the session
    /// after its first batch. A delete then took the row away, and the next batch failed with a
    /// foreign key error. Both deletes are refused, and the import goes on.
    /// </summary>
    [Theory]
    [InlineData(true, "Wait for the import to finish before deleting all sessions.")]
    [InlineData(false, "Wait for the import to finish before deleting this session.")]
    public async Task Delete_OfTheSessionThatAnImportWrites_IsRefusedAndTheImportGoesOn(bool deleteAll, string refusal)
    {
        var store = new ImportedSessionStore(TestDatabase.Contexts(DatabasePath), new RecordingAppLogger());
        var gate = new SessionStoreGate();
        using var claim = gate.TryBeginImport();
        using var lease = store.HoldLease();
        var imported = store.Create("SD Import - log_1", Start);
        store.CommitBatch(imported, Samples(imported.ID, Start, 10), CancellationToken.None);
        var appLogs = await OpenAsync(gate);
        var row = await _ui.Get(() => appLogs.Sessions.Single());

        var asked = await DeleteAndAcceptAsync(appLogs, deleteAll ? null : row);

        Assert.Null(Record.Exception(() =>
            store.CommitBatch(imported, Samples(imported.ID, Start.AddMinutes(1), 10), CancellationToken.None)));
        Assert.False(asked, "the app asked before it refused");
        Assert.Equal([imported.ID], StoredIds());
        Assert.Equal(refusal, await _ui.Get(() => appLogs.StatusMessage));
    }

    /// <summary>
    /// A delete of one session waits only for the import that writes that session: an import of
    /// another file does not stop it. A row that an app that stopped left as "importing" can go too.
    /// </summary>
    [Theory]
    [InlineData(true, SessionStatus.Complete)]
    [InlineData(false, SessionStatus.Importing)]
    public async Task Delete_OfASessionThatNoImportWrites_StillDeletesIt(bool importRuns, SessionStatus status)
    {
        Store(1, "Session_1", Start, samples: 10);
        Execute($"UPDATE Sessions SET Status = {(int)status};");
        var gate = new SessionStoreGate();
        using var claim = importRuns ? gate.TryBeginImport() : null;
        var appLogs = await OpenAsync(gate);
        var row = await _ui.Get(() => appLogs.Sessions.Single());
        Assert.Equal(status, row.Status);

        Assert.True(await DeleteAndAcceptAsync(appLogs, row));

        Assert.Empty(StoredIds());
        Assert.Equal("Session deleted.", await _ui.Get(() => appLogs.StatusMessage));
    }

    /// <summary>An import that starts while DELETE ALL asks stops it too, as a recording does.</summary>
    [Fact]
    public async Task DeleteAll_WhenAnImportStartsWhileTheConfirmIsOpen_IsRefusedAndDeletesNothing()
    {
        Store(1, "Session_1", Start, samples: 10);
        var gate = new SessionStoreGate();
        var appLogs = await OpenAsync(gate);

        var deleteAll = await _ui.Get(() => appLogs.DeleteAllCommand.ExecuteAsync(null));
        await WaitUntilAsync(() => appLogs.ConfirmOverlay.IsOpen, "the confirm never opened");
        using var claim = gate.TryBeginImport();
        await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null));
        await deleteAll.WaitAsync(Timeout);

        Assert.Equal([1], StoredIds());
        Assert.Equal("Wait for the import to finish before deleting all sessions.",
                     await _ui.Get(() => appLogs.StatusMessage));
    }

    [Fact]
    public async Task Delete_WhenAnotherWriterReplacesTheRecordingWhileTheConfirmIsOpen_KeepsAndListsTheReplacement()
    {
        Store(1, "Session_1", Start, samples: 10);
        Store(2, "Session_2", Start.AddMinutes(1), samples: 10);
        var appLogs = await OpenAsync();
        var target = await _ui.Get(() => appLogs.Sessions.Single(s => s.ID == 1));

        var delete = await _ui.Get(() => appLogs.DeleteSessionCommand.ExecuteAsync(target));
        await WaitUntilAsync(() => appLogs.ConfirmOverlay.IsOpen, "the delete confirm never opened");
        Execute("DELETE FROM Samples WHERE LoggingSessionID = 1; DELETE FROM SessionDeviceMetadata WHERE LoggingSessionID = 1; DELETE FROM Sessions WHERE ID = 1;");
        Store(1, "Replacement", Start.AddMinutes(5), samples: 50);
        await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null));
        await delete.WaitAsync(Timeout);
        await WaitUntilAsync(() => !appLogs.IsBusy && appLogs.Sessions.Any(s => s.Name == "Replacement"),
                             "the list never showed the replacement");

        Assert.Equal("Replacement", Scalar("SELECT Name FROM Sessions WHERE ID = 1"));
        Assert.Equal(50L, Scalar("SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 1"));
        Assert.Equal(StoredIds(), await ListedIdsAsync(appLogs));
        Assert.Equal("That session changed outside this list, so nothing was deleted.",
                     await _ui.Get(() => appLogs.StatusMessage));
    }

    /// <summary>
    /// #998: the viewer covers the list, but the keyboard or switch access can reach a row's delete
    /// behind it. When that deletes the session the viewer shows, the viewer closes. When it deletes
    /// another session, the viewer stays.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task Delete_WithTheViewerOpenOnSession1_ClosesTheViewerOnlyForSession1(int deletedId, bool viewerStaysOpen)
    {
        Store(1, "Session_1", Start, samples: 10);
        Store(2, "Session_2", Start.AddMinutes(1), samples: 10);
        var appLogs = await OpenAsync();
        await ShowInTheViewerAsync(appLogs, sessionId: 1);
        var target = await _ui.Get(() => appLogs.Sessions.Single(s => s.ID == deletedId));

        var delete = await _ui.Get(() => appLogs.DeleteSessionCommand.ExecuteAsync(target));
        await WaitUntilAsync(() => appLogs.ConfirmOverlay.IsOpen, "the delete confirm never opened");
        await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null));
        await delete.WaitAsync(Timeout);
        await WaitUntilIdleAsync(appLogs);

        Assert.DoesNotContain(deletedId, StoredIds());
        Assert.Equal(viewerStaysOpen, await _ui.Get(() => appLogs.IsViewerOpen));
    }

    /// <summary>
    /// Runs the delete of <paramref name="row"/>, or DELETE ALL for null, and accepts the confirm if it opens.
    /// </summary>
    /// <returns>Whether the confirm opened.</returns>
    private async Task<bool> DeleteAndAcceptAsync(LoggedSessionsMobileViewModel appLogs, LoggingSession? row)
    {
        var delete = await _ui.Get(() => row is null
            ? appLogs.DeleteAllCommand.ExecuteAsync(null)
            : appLogs.DeleteSessionCommand.ExecuteAsync(row));
        await WaitUntilAsync(() => delete.IsCompleted || appLogs.ConfirmOverlay.IsOpen, "the delete did not start");
        var asked = !delete.IsCompleted;
        if (asked) { await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null)); }
        await delete.WaitAsync(Timeout);
        return asked;
    }

    /// <summary>
    /// The viewer as <c>ViewSession</c> leaves it before its first await. The load itself is not run:
    /// it ends in <c>Dispatcher.UIThread.InvokeAsync</c>, which this test host never pumps.
    /// </summary>
    private Task ShowInTheViewerAsync(LoggedSessionsMobileViewModel appLogs, int sessionId) => _ui.Run(() =>
    {
        typeof(LoggedSessionsMobileViewModel)
            .GetField("_viewedSessionId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(appLogs, sessionId);
        appLogs.IsViewerOpen = true;
    });

    /// <summary>
    /// The automatic refresh, between opening and accepting the confirm: a recording is committed, so
    /// the list re-reads SQLite and holds fresh objects for the same recordings. Another writer gave
    /// them a name, because a refresh keeps the object of a session that did not change (#1409).
    /// </summary>
    private async Task RefreshWhileTheConfirmIsOpenAsync(LoggedSessionsMobileViewModel appLogs, LoggingSession before)
    {
        await WaitUntilAsync(() => appLogs.ConfirmOverlay.IsOpen, "the confirm never opened");
        Execute("UPDATE Sessions SET Name = Name || ' (2)';");
        await _ui.Run(appLogs.RefreshSessions);
        await WaitUntilAsync(() => !appLogs.IsBusy && appLogs.Sessions.Count > 0
                                   && !appLogs.Sessions.Contains(before),
                             "the refresh never put fresh objects in the list");
        Assert.True(await _ui.Get(() => appLogs.ConfirmOverlay.IsOpen), "Arrangement: the refresh closed the confirm.");
    }

    /// <summary>The real APP LOGS view model over the test's SQLite file, with its first load finished.</summary>
    private async Task<LoggedSessionsMobileViewModel> OpenAsync(SessionStoreGate? gate = null)
    {
        var appLogs = await _ui.Get(() => new LoggedSessionsMobileViewModel(ReadStored, ShowOnUiAsync, sessionStore: gate));
        typeof(LoggedSessionsMobileViewModel)
            .GetField("_repository", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(appLogs, new SessionDataRepository(TestDatabase.Contexts(DatabasePath), new RecordingAppLogger()));
        await WaitUntilAsync(() => appLogs.Loaded && !appLogs.IsBusy && appLogs.Sessions.Count > 0,
                             "the first APP LOGS load never finished");
        return appLogs;
    }

    private Task WaitUntilIdleAsync(LoggedSessionsMobileViewModel appLogs) =>
        WaitUntilAsync(() => !appLogs.IsBusy, "the list never went idle");

    /// <summary>Waits until <paramref name="condition"/>, read on the UI thread, holds.</summary>
    private Task WaitUntilAsync(Func<bool> condition, string failure) =>
        Eventually.True(() => _ui.Get(condition), failure);

    private Task<List<int>> ListedIdsAsync(LoggedSessionsMobileViewModel appLogs) =>
        _ui.Get(() => appLogs.Sessions.Select(s => s.ID).OrderBy(id => id).ToList());

    private IReadOnlyList<LoggingSession> ReadStored()
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        var stored = context.Sessions.AsNoTracking().OrderBy(s => s.ID).ToList();
        _afterRead?.Invoke();
        return stored;
    }

    private async Task ShowOnUiAsync(Action show)
    {
        await _ui.Run(show);
        Interlocked.Increment(ref _listsShown);
    }

    private List<int> StoredIds()
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return context.Sessions.AsNoTracking().OrderBy(s => s.ID).Select(s => s.ID).ToList();
    }

    private void Store(int id, string name, DateTime start, int samples)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        context.Sessions.Add(new LoggingSession(id, name) { SessionStart = start, SampleCount = samples });
        context.Samples.AddRange(Samples(id, start, samples));
        context.SaveChanges();
    }

    private static List<DataSample> Samples(int sessionId, DateTime start, int count) =>
        Enumerable.Range(0, count).Select(i => new DataSample
        {
            LoggingSessionID = sessionId,
            DeviceName = "Nq1",
            DeviceSerialNo = "SERIAL-A",
            ChannelName = "AI0",
            Color = "#FFD32F2F",
            Type = Daqifi.Core.Channel.ChannelType.Analog,
            Value = i,
            TimestampTicks = start.Ticks + i * TimeSpan.TicksPerSecond,
        }).ToList();

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
