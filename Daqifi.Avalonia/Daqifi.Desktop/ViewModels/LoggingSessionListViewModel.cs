using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// Owns the logged-data pane's session-list actions — displaying a session on the plot, exporting
/// one or all sessions, deleting one or all sessions, and keeping the bound session collection's
/// change notifications wired.
/// <para>
/// Extracted from <c>DaqifiViewModel</c> (issue #592). Every collaborator is constructor-injected
/// (the logging-context factory resolver, the database file path, the application logger) and all
/// plot/database, dialog, and notification side effects are reached through the
/// <see cref="ILoggingSessionListHost"/> seam — so this class has no dependency on WPF or on desktop
/// singletons (<c>LoggingManager.Instance</c>, <c>App.ServiceProvider</c>, <c>App.DatabasePath</c>)
/// and is unit-testable in isolation. The legacy <c>BackgroundWorker</c> the display and delete
/// paths used has been replaced with the file's async/await + busy-flag pattern.
/// </para>
/// </summary>
public class LoggingSessionListViewModel
{
    #region Private Fields
    private readonly ILoggingSessionListHost _host;
    private readonly Func<IDbContextFactory<LoggingContext>> _loggingContextFactoryResolver;
    private readonly string _databasePath;
    private readonly IAppLogger _appLogger;
    private ObservableCollection<LoggingSession>? _observedLoggingSessions;
    #endregion

    #region Constructor
    /// <summary>
    /// Creates the list view model. The composition root (the view model / DI container) is
    /// responsible for resolving the production collaborators so this class never reaches into
    /// singletons.
    /// </summary>
    /// <param name="host">The host view-model surface the list reads state from and pushes effects to.</param>
    /// <param name="loggingContextFactoryResolver">
    /// Resolves the logging-context factory used by the "delete all" storage purge. A resolver
    /// (rather than the factory itself) preserves the host's lazy resolution + clear failure when no
    /// factory is available.
    /// </param>
    /// <param name="databasePath">Absolute path to the SQLite database file (and its -wal/-shm siblings).</param>
    /// <param name="appLogger">Application logger used for diagnostics.</param>
    public LoggingSessionListViewModel(
        ILoggingSessionListHost host,
        Func<IDbContextFactory<LoggingContext>> loggingContextFactoryResolver,
        string databasePath,
        IAppLogger appLogger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _loggingContextFactoryResolver = loggingContextFactoryResolver ?? throw new ArgumentNullException(nameof(loggingContextFactoryResolver));
        _databasePath = databasePath ?? throw new ArgumentNullException(nameof(databasePath));
        _appLogger = appLogger ?? throw new ArgumentNullException(nameof(appLogger));
    }
    #endregion

    #region Display
    /// <summary>
    /// Loads the selected session onto the logged-data plot. A null session clears the plot. The
    /// blocking <c>DbLogger</c> load runs off the UI thread under the busy flag (replacing the legacy
    /// <c>BackgroundWorker</c>); load failures are logged and never propagate.
    /// </summary>
    public async Task DisplaySessionAsync(LoggingSession? session)
    {
        if (session == null)
        {
            _host.ClearPlot();
            return;
        }

        _host.SelectedLoggingSession = session;
        _host.IsLoggedDataBusy = true;
        _host.LoggedDataBusyReason = "Loading " + session.Name;
        try
        {
            await Task.Run(() =>
            {
                try
                {
                    _host.DisplaySessionOnPlot(session);
                }
                catch (Exception ex)
                {
                    _appLogger.Error(ex, $"Failed to display logging session {session.ID}.");
                }
            });
            ClearPlotOfReplacedRecording(); // it can be replaced during the load
        }
        finally
        {
            _host.IsLoggedDataBusy = false;
            _host.LoggedDataBusyReason = string.Empty;
        }
    }
    #endregion

    #region Search
    /// <summary>
    /// The sessions the list shows for the text in its search box: each session whose name or start
    /// date (<see cref="LoggingSession.SessionStartDisplay"/>, the text the row shows) contains the
    /// text, ignoring case, in list order. Blank text matches every session. Pure, so the view model
    /// can call it on each keystroke and the tests can call it with no view.
    /// </summary>
    public static IReadOnlyList<LoggingSession> FilterSessions(IEnumerable<LoggingSession> sessions, string? searchText)
    {
        var text = searchText?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return sessions.ToList();
        }

        return sessions
            .Where(s => s.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)
                        || s.SessionStartDisplay.Contains(text, StringComparison.CurrentCultureIgnoreCase))
            .ToList();
    }
    #endregion

    #region Order
    /// <summary>
    /// The order of both session lists, the desktop one and the phone one: newest first, so the
    /// recording just made is the top row (#836, #1225). The latest
    /// <see cref="LoggingSession.SessionStart"/> is first, and of two with the same start the one
    /// stored last. An SD-card import keeps the start of its log, so a log recorded three days ago
    /// goes under the recordings made since then, not at the top.
    /// </summary>
    public static readonly IComparer<LoggingSession> NewestFirst = Comparer<LoggingSession>.Create((a, b) =>
    {
        var byStart = b.SessionStart.CompareTo(a.SessionStart);
        return byStart != 0 ? byStart : b.ID.CompareTo(a.ID);
    });

    /// <summary>The sessions in <see cref="NewestFirst"/> order.</summary>
    public static IEnumerable<LoggingSession> SortNewestFirst(IEnumerable<LoggingSession> sessions) =>
        sessions.Order(NewestFirst);

    /// <summary>
    /// Makes <paramref name="shown"/> hold <paramref name="sessions"/> in <see cref="NewestFirst"/>
    /// order. It removes and inserts only the sessions that changed. A reset would make the ListBox
    /// lose its selection and scroll to the top, so it clears only when no session is left. A listed
    /// session keeps its start, so a session that stays also stays in its place.
    /// </summary>
    public static void ShowNewestFirst(ObservableCollection<LoggingSession> shown, IEnumerable<LoggingSession> sessions)
    {
        // By reference, as LoggingSession has no Equals of its own (#680).
        var notShown = new HashSet<LoggingSession>(sessions, ReferenceEqualityComparer.Instance);
        if (notShown.Count == 0)
        {
            if (shown.Count > 0)
            {
                shown.Clear();
            }
            return;
        }

        for (var i = shown.Count - 1; i >= 0; i--)
        {
            if (!notShown.Remove(shown[i]))
            {
                shown.RemoveAt(i);
            }
        }

        var index = 0;
        foreach (var session in SortNewestFirst(notShown))
        {
            while (index < shown.Count && NewestFirst.Compare(shown[index], session) <= 0)
            {
                index++;
            }
            shown.Insert(index++, session);
        }
    }
    #endregion

    #region Export
    /// <summary>Exports a single session via the export dialog.</summary>
    public async Task ExportSessionAsync(LoggingSession? session)
    {
        if (session == null)
        {
            _appLogger.Error("Error exporting logging session");
            return;
        }

        // Not selected (#1738): the list would highlight this row, while the plot shows another recording.
        await _host.ShowExportDialogForSessionAsync(session.ID);
    }

    /// <summary>Exports every session via the export dialog.</summary>
    public async Task ExportAllSessionsAsync()
    {
        if (_host.LoggingSessions.Count == 0)
        {
            _appLogger.Error("Error exporting all logging sessions");
            return;
        }

        await _host.ShowExportDialogForSessionsAsync(_host.LoggingSessions.ToList());
    }
    #endregion

    #region Delete
    /// <summary>
    /// Deletes a single session after confirmation. The blocking <c>DbLogger</c> delete runs off the
    /// UI thread under the busy flag (replacing the legacy <c>BackgroundWorker</c>); the session is
    /// removed from the bound collection only when the database delete succeeds. The delete removes the
    /// session row and leaves the samples to a background purge, so the busy flag is up for
    /// milliseconds, not for the many seconds a large session's samples take (#1138).
    /// </summary>
    /// <remarks>
    /// A delete that fails keeps the row and tells the user — the same rule
    /// <see cref="DeleteAllSessionsAsync"/> states for the purge (#183), applied to the single
    /// session (#434). Keeping the row is right: the delete rethrows (#592), so the session's data
    /// is still on disk and the list is right to go on showing it. Saying nothing is not: the user
    /// confirmed a destructive action, watched the spinner clear, and cannot tell a refused delete
    /// from a stale list, so the only reasonable next move is to click Delete again.
    /// </remarks>
    public async Task DeleteSessionAsync(LoggingSession? session, bool isConfirmed = false)
    {
        const string failureTitle = "Delete Failed";
        const string failureMessage = "The logging session could not be deleted. " + AppLogSaver.Hint;
        const string replacedTitle = "Session Changed";
        const string replacedMessage = "This session was changed or deleted outside this list, so nothing was deleted. "
                                       + "The list now shows what is stored.";

        const string notFinishedTitle = "Recording Not Finished";
        const string notFinishedMessage = "Another DAQiFi window is open and may still be recording this session, so "
                                          + "nothing was deleted. Stop the recording there, or close that window, "
                                          + "and try again.";

        // Held over the busy flag's finally so the dialog is shown after the pane stops saying it is
        // deleting, rather than behind a spinner that never clears — as DeleteAllSessionsAsync does.
        (string Title, string Message)? dialog = null;

        // Hoisted out of the inner scope so the outer catch can tell "nothing was deleted" from
        // "the delete went through and something after it threw".
        var deleteSucceeded = false;

        try
        {
            if (session == null)
            {
                _appLogger.Error("Error deleting logging session: Invalid object provided.");
                return;
            }

            // Not selected, as for the export (#1738).
            var confirmed = isConfirmed || await _host.ShowConfirmAsync(
                "Delete Confirmation",
                $"Are you sure you want to delete {session.Name}?",
                affirmativeLabel: "DELETE",
                isDestructive: true);
            if (!confirmed)
            {
                return;
            }

            _host.IsLoggedDataBusy = true;
            // The name the list shows (#1138). The ID is an internal key from 0 that the user never
            // sees, so "Deleting Logging Session #0" named nothing on screen.
            _host.LoggedDataBusyReason = $"Deleting {session.Name}...";
            try
            {
                // Remove the bound row only when the database delete reports success — the gating is
                // preserved verbatim from the pre-extraction DaqifiViewModel. The production host
                // routes DeleteSessionFromDatabase to DatabaseLogger.DeleteLoggingSession, which since
                // the SessionDataRepository extraction (#592) rethrows on failure instead of swallowing
                // it — so this is now a live failure path: a failed delete throws, deleteSucceeded stays
                // false, and the row is kept rather than silently dropped while its data still exists.
                try
                {
                    await Task.Run(() => _host.DeleteSessionFromDatabase(session));
                    deleteSucceeded = true;
                }
                catch (SessionReplacedException replaced)
                {
                    // Another writer deleted this recording, or stored a new one at its ID, while the
                    // confirmation was open (#680 review). The repository deleted nothing, and the
                    // host shows what is stored at that ID now. Expected, so not an Error.
                    _appLogger.Warning(replaced, $"Session {session.ID} changed before its delete, so nothing was deleted.");
                    dialog = (replacedTitle, replacedMessage);

                    // What the plot shows is not stored any more, so a zoom would read other samples.
                    if (_host.DisplayedSession is { } shown && shown.ID == session.ID && shown.RecordingId == session.RecordingId)
                    {
                        _host.ClearPlot();
                    }
                }
                catch (SessionNotFinishedException notFinished)
                {
                    _appLogger.Warning(notFinished, $"Session {session.ID} may still be recorded in another window, so it was not deleted.");
                    dialog = (notFinishedTitle, notFinishedMessage);
                }
                catch (Exception dbEx)
                {
                    _appLogger.Error(dbEx, $"Failed to delete session {session.ID} from database.");
                    dialog = (failureTitle, failureMessage);
                }

                if (deleteSucceeded)
                {
                    // By ID, not by the object the row gave (#680 review): the list can get a fresh
                    // object for the same recording while the confirmation is open (the import of
                    // earlier sessions replaces the object of a copy it adds to). The delete removed
                    // every stored row with this ID, so no listed row with it shows stored data.
                    foreach (var listed in _host.LoggingSessions.Where(s => s.ID == session.ID).ToList())
                    {
                        _host.LoggingSessions.Remove(listed);
                    }
                    _host.NotifyLoggingSessionsChanged();

                    // The deleted session leaves the screen too, not only the list (#998). If the
                    // plot shows it, the plot, its header and its statistics go back to the empty
                    // state. The drawer closes, because it can show this one.
                    if (_host.DisplayedSession?.ID == session.ID)
                    {
                        _host.ClearPlot();
                    }
                    _host.IsLoggingSessionSettingsOpen = false;

                    // In the background, after the samples are gone (#1039).
                    _ = DeletedSamplePurge.Request(_loggingContextFactoryResolver(), _appLogger,
                        new DeletedSamplePurge.IdleStore(_host.SessionStore, () => WhyLoggingBlocksDeleteAll() is not null));
                }
            }
            finally
            {
                _host.IsLoggedDataBusy = false;
                _host.LoggedDataBusyReason = string.Empty;
            }
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Error initiating logging session deletion");

            // Anything that throws before the delete — the confirmation dialog itself — looks identical to the user: a destructive action confirmed and a
            // row still on screen. The one case this must NOT claim is a delete that DID go through
            // and then threw while updating the list, where the data really is gone and "could not
            // be deleted" would be the opposite lie.
            if (!deleteSucceeded)
            {
                dialog = (failureTitle, failureMessage);
            }
        }

        if (dialog is { } toShow)
        {
            try
            {
                await _host.ShowMessageAsync(toShow.Title, toShow.Message);
            }
            catch (Exception ex)
            {
                // Outside the guard above, so its own failure would otherwise escape this method and
                // reach the command that invoked it — which is the shape of the crash in #183.
                _appLogger.Error(ex, "Failed to show the delete result dialog");
            }
        }
    }

    /// <summary>
    /// The question before DELETE ALL. It has the number, and it says so when a search hides some of the
    /// sessions: else a user who sees only the matches takes "all" for the ones in the list.
    /// </summary>
    internal static string DeleteAllQuestion(int total, int hidden)
    {
        var what = total == 1 ? "the 1 logging session" : $"all {total} logging sessions";
        var also = hidden == 0 ? ""
            : total == 1 ? " The search hides it now, and it is deleted too."
            : hidden == total ? " The search hides all of them now, and they are deleted too."
            : hidden == 1 ? " The search hides 1 of them now, and it is deleted too."
            : $" The search hides {hidden} of them now, and they are deleted too.";
        return $"Are you sure you want to delete {what}?{also} This cannot be undone.";
    }

    /// <summary>
    /// Deletes every session. Refuses to run while logging or an import is active (asked before and
    /// after the confirmation), confirms the destructive action, then purges the database storage
    /// off the UI thread under the busy flag.
    /// </summary>
    /// <remarks>
    /// A purge that fails now keeps the session list and tells the user, instead of clearing the
    /// pane or leaving a log line as the only trace (#183). The two are the same decision: the
    /// storage purge either replaced the database or left it untouched, so the list is right to go
    /// on showing exactly what is still on disk.
    /// <para>
    /// There is a third outcome between those two, and it also gets said out loud: the empty
    /// database is in place (so the list is right to clear) but the old file could not be deleted,
    /// which means the destructive thing the user asked for has not actually happened yet.
    /// </para>
    /// </remarks>
    public async Task DeleteAllSessionsAsync()
    {
        // Held over the busy flag's finally so the dialog is shown after the pane stops saying it is
        // deleting, rather than behind a spinner that never clears.
        (string Title, string Message)? dialog = null;

        try
        {
            if (_host.LoggingSessions.Count == 0)
            {
                return;
            }

            if (WhyDeleteAllMustWait() is { } wait)
            {
                await _host.ShowMessageAsync("Cannot Delete", wait);
                return;
            }

            var asked = _host.LoggingSessions.ToList();
            var confirmed = await _host.ShowConfirmAsync(
                "Delete Confirmation",
                DeleteAllQuestion(asked.Count, _host.SessionsHiddenBySearch),
                affirmativeLabel: "DELETE ALL",
                isDestructive: true);
            if (!confirmed)
            {
                return;
            }

            // Again after the answer (#682). The confirmation covers only the Logged Data pane, so
            // logging (from Live Graph) or the import of earlier sessions (from the notifications)
            // can start, or stop and begin its save, while it is open.
            if (WhyLoggingBlocksDeleteAll() is { } logging)
            {
                await _host.ShowMessageAsync("Cannot Delete", logging);
                return;
            }

            // A claim, not a check (#682 review): no import holds the store now, and none can claim
            // it until the purge ends, so an import cannot start in the middle of the purge either.
            using var purge = _host.SessionStore.TryBeginPurge();
            if (purge is null)
            {
                await _host.ShowMessageAsync("Cannot Delete", WaitForImport);
                return;
            }

            // An import or a recording can also start AND end while the question is open. Its session is
            // not in the number that the user agreed to, so nothing is deleted. Checked under the claim:
            // no import can add another one after this. The same recording can have a fresh object (#680).
            if (_host.LoggingSessions.Any(s => !asked.Exists(a => ReferenceEquals(a, s) || (s.RecordingId is { } id && a.RecordingId == id))))
            {
                await _host.ShowMessageAsync("Cannot Delete", SessionAddedMeanwhile);
                return;
            }

            _host.IsLoggedDataBusy = true;
            _host.LoggedDataBusyReason = "Deleting All Logging Sessions";

            try
            {
                var contextFactory = _loggingContextFactoryResolver();
                var leftOnDisk = await Task.Run(() => DeleteAllLoggingSessionsFromStorage(contextFactory));

                // Only past the purge. Clearing here on a failed purge is what left the pane showing
                // sessions whose data was already gone — or, worse, hiding sessions that are still
                // there because the purge put them back.
                _host.LoggingSessions.Clear();
                _host.NotifyLoggingSessionsChanged();
                _host.ClearPlot();

                // The empty database is live, so the list above is right to be empty — but the old
                // file is still on disk, and a user deleting their sessions is entitled to know the
                // deletion did not finish.
                if (leftOnDisk != null)
                {
                    _appLogger.Warning(leftOnDisk);
                    dialog = ("Delete Incomplete", leftOnDisk);
                }
            }
            catch (Exception ex)
            {
                if (ex is DatabaseReplacementException { IsInUseElsewhere: true })
                {
                    _appLogger.Warning(ex, "The logging sessions were not deleted: another window uses the data");
                }
                else
                {
                    _appLogger.Error(ex, "Failed to delete all logging sessions");
                }

                // The migrator's own message is already written for a user and says what became of
                // their data, so it is shown verbatim.
                dialog = ("Delete Failed", ex is DatabaseReplacementException replacement
                    ? replacement.Message
                    : "The logging sessions could not be deleted. " + AppLogSaver.Hint);
            }
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Error during deletion of all logging sessions");
        }
        finally
        {
            _host.IsLoggedDataBusy = false;
            _host.LoggedDataBusyReason = string.Empty;
        }

        if (dialog is { } toShow)
        {
            try
            {
                await _host.ShowMessageAsync(toShow.Title, toShow.Message);
            }
            catch (Exception ex)
            {
                // Outside the guard above, so its own failure would otherwise escape this method and
                // reach the command that invoked it — which is the shape of crash #183 is about.
                _appLogger.Error(ex, "Failed to show the delete-all result dialog");
            }
        }
    }

    /// <summary>
    /// Why "delete all" must wait, or null when it can run. The purge replaces the database file, so
    /// it must not run while this process writes to that file: logging, or an import (#682). Before
    /// #682 only logging was refused, so a DELETE ALL during an SD card import made the file being
    /// written fail with "disk I/O error", and the import then refilled the emptied list.
    /// </summary>
    private string? WhyDeleteAllMustWait() =>
        WhyLoggingBlocksDeleteAll() ?? (_host.SessionStore.IsImportRunning ? WaitForImport : null);

    /// <summary>
    /// Logging writes to the database file for a moment after it stops, too: the stopped session's
    /// buffered samples and its sample count are saved in the background (#698). A purge in that
    /// moment can make the save fail, so DELETE ALL waits for it, as an app update does.
    /// </summary>
    private string? WhyLoggingBlocksDeleteAll()
    {
        if (_host.IsLoggingActive)
        {
            return WaitForLogging;
        }

        return _host.IsSavingSession ? WaitForSave : null;
    }

    private const string WaitForLogging = "Please stop logging before deleting all sessions.";
    private const string WaitForSave = "Wait for the stopped session to finish saving before you delete all sessions.";
    private const string WaitForImport = "Wait for the import to finish before you delete all sessions.";
    private const string SessionAddedMeanwhile =
        "A new session came in while the question was open, so nothing was deleted. Look at the list and try again.";

    /// <summary>
    /// Purges the database storage. Runs off the UI thread.
    /// </summary>
    /// <returns>
    /// <c>null</c> when everything went, or a sentence for the user when the empty database is in
    /// place but the old file could not be removed. Throws when nothing was deleted at all.
    /// </returns>
    private string? DeleteAllLoggingSessionsFromStorage(IDbContextFactory<LoggingContext> contextFactory)
    {
        _host.SuspendConsumer();
        var purgeSucceeded = false;
        try
        {
            _host.ClearBuffer();

            // A single delete leaves its samples to a background purge (#1138). Its connection must
            // not be open while the file is moved, and the empty database has nothing for it to do.
            // The conversion comes first: its end can start a purge.
            OldRecordings.Stop(_databasePath);
            DeletedSamplePurge.Stop(_databasePath);

            // Move the old database and every journal sidecar aside, build the empty replacement,
            // and only then delete what was moved. Deleting first — which is what this did, and it
            // missed "-journal" while it was at it — left a table-less database behind whenever
            // anything after the first delete failed, and the next logging toggle died on it (#183).
            // Throws when the database is untouched or was preserved, with a message for the user.
            var leftOnDisk = DatabaseMigrator.ReplaceWithEmptyDatabase(contextFactory, _databasePath);
            purgeSucceeded = true;
            return leftOnDisk;
        }
        finally
        {
            // Discard any batch the consumer retained after a failed commit — but ONLY when the wipe
            // actually succeeded. ClearBuffer empties just the producer buffer; a stranded batch lives
            // in the consumer's local list and would otherwise repopulate the recreated database on
            // resume. If the purge failed (e.g. the file was locked), the database is still intact and
            // the sessions remain, so dropping the batch would silently lose unflushed samples —
            // leaving it lets the consumer commit them to the surviving database instead. Requested
            // before ResumeConsumer so the consumer honors it before its next insert.
            if (purgeSucceeded)
            {
                _host.DiscardPendingBatch();
            }

            _host.ResumeConsumer();
        }
    }

    #endregion

    #region Collection plumbing
    /// <summary>
    /// Subscribes to the supplied session collection's change notifications, replacing any prior
    /// subscription. The host re-supplies the collection whenever the logging manager swaps it out.
    /// </summary>
    public void AttachCollection(ObservableCollection<LoggingSession> loggingSessions)
    {
        if (ReferenceEquals(_observedLoggingSessions, loggingSessions))
        {
            return;
        }

        if (_observedLoggingSessions != null)
        {
            _observedLoggingSessions.CollectionChanged -= OnLoggingSessionsCollectionChanged;
        }

        _observedLoggingSessions = loggingSessions;
        _observedLoggingSessions.CollectionChanged += OnLoggingSessionsCollectionChanged;
    }

    /// <summary>
    /// Unsubscribes from the currently-observed session collection, if any. Called by the host on
    /// teardown so the long-lived <c>LoggingManager.Instance.LoggingSessions</c> collection does not
    /// keep this view model (and, through it, the host) alive (issue #592).
    /// </summary>
    public void DetachCollection()
    {
        if (_observedLoggingSessions == null)
        {
            return;
        }

        _observedLoggingSessions.CollectionChanged -= OnLoggingSessionsCollectionChanged;
        _observedLoggingSessions = null;
    }

    private void OnLoggingSessionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ClearPlotOfReplacedRecording();

        // The host owns the UI-thread marshalling so this class stays dispatcher-free.
        _host.NotifyLoggingSessionsChanged();
    }

    /// <summary>
    /// Clears the plot when the list has another recording at the ID of the one it shows. The plot
    /// reads by ID, so a zoom would draw the samples of the new recording under the old name. A new
    /// object for the same recording leaves the plot as it is.
    /// </summary>
    private void ClearPlotOfReplacedRecording()
    {
        if (_host.DisplayedSession is not { } shown)
        {
            return;
        }

        var listed = _host.LoggingSessions.Where(s => s.ID == shown.ID).ToList();
        if (listed.Count > 0 && listed.All(s => s.RecordingId != shown.RecordingId))
        {
            _host.ClearPlot();
        }
    }
    #endregion
}
