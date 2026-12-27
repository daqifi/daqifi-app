using System.Collections.ObjectModel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #998: in Logged Data, the user opens Session 1, deletes it, and confirms. The row goes, but
/// the header, the plot, the statistics and the plot toolbar still show Session 1, whose data is no
/// longer in the database.
///
/// <para>After a single delete succeeds, the plot clears if it shows the deleted session, and the
/// session drawer closes, because it shows the selected session, which the delete set to the deleted
/// one. A delete that fails or is cancelled deleted nothing, so the screen stays as it was.</para>
/// </summary>
public class DeleteOpenSessionTests
{
    [Fact]
    public async Task DeleteSession_OfTheSessionOnThePlot_ClearsThePlot()
    {
        var open = new LoggingSession(1, "Session 1");
        var other = new LoggingSession(2, "Session 2");
        var host = new Host(open, other) { DisplayedSession = open };

        await NewListViewModel(host).DeleteSessionAsync(open);

        Assert.Same(other, Assert.Single(host.LoggingSessions));
        Assert.Equal(1, host.ClearPlotCount);
        Assert.Null(host.DisplayedSession);
    }

    [Fact]
    public async Task DeleteSession_OfASessionThatIsNotOnThePlot_LeavesThePlot()
    {
        var deleted = new LoggingSession(1, "Session 1");
        var open = new LoggingSession(2, "Session 2");
        var host = new Host(deleted, open) { DisplayedSession = open };

        await NewListViewModel(host).DeleteSessionAsync(deleted);

        Assert.Same(open, Assert.Single(host.LoggingSessions));
        Assert.Equal(0, host.ClearPlotCount);
        Assert.Same(open, host.DisplayedSession);
    }

    /// <summary>The list drops the entry of a recording that is gone and lists the new one with its ID.</summary>
    [Fact]
    public void ARecordingThatReplacesTheOneOnThePlot_ClearsThePlot()
    {
        var open = new LoggingSession(1, "Session 1");
        var host = new Host(open) { DisplayedSession = open };
        NewListViewModel(host).AttachCollection(host.LoggingSessions);

        host.LoggingSessions.Remove(open);
        host.LoggingSessions.Add(new LoggingSession(1, "New"));

        Assert.Equal(1, host.ClearPlotCount);
    }

    /// <summary>The import of earlier sessions replaces the object of a recording it adds samples to.</summary>
    [Fact]
    public void ANewObjectForTheRecordingOnThePlot_LeavesThePlot()
    {
        var open = new LoggingSession(1, "Session 1");
        var host = new Host(open) { DisplayedSession = open };
        NewListViewModel(host).AttachCollection(host.LoggingSessions);

        host.LoggingSessions.Remove(open);
        host.LoggingSessions.Add(new LoggingSession(1, "Session 1") { RecordingId = open.RecordingId });

        Assert.Equal(0, host.ClearPlotCount);
    }

    /// <summary>The load of a session takes time, and the recording can be replaced meanwhile.</summary>
    [Fact]
    public async Task ARecordingReplacedDuringItsLoad_IsNotLeftOnThePlot()
    {
        var open = new LoggingSession(1, "Session 1");
        var host = new Host(open);
        host.WhileLoading = () => host.LoggingSessions[0] = new LoggingSession(1, "New");
        var list = NewListViewModel(host);
        list.AttachCollection(host.LoggingSessions);

        await list.DisplaySessionAsync(open);

        Assert.Null(host.DisplayedSession);
    }

    /// <summary>Another window deleted the recording on the plot, so nothing stored belongs to it.</summary>
    [Fact]
    public async Task DeleteSession_OfARecordingThatIsGoneAlready_ClearsThePlot()
    {
        var session = new LoggingSession(1, "Session 1");
        var host = new Host(session) { DisplayedSession = session, DeleteFailure = new SessionReplacedException(1) };

        await NewListViewModel(host).DeleteSessionAsync(session);

        Assert.Null(host.DisplayedSession);
    }

    [Fact]
    public async Task DeleteSession_FromTheSessionDrawer_ClosesTheDrawer()
    {
        var session = new LoggingSession(1, "Session 1");
        var host = new Host(session) { IsDrawerOpen = true };

        await NewListViewModel(host).DeleteSessionAsync(session);

        Assert.False(host.IsDrawerOpen);
    }

    [Fact]
    public async Task DeleteSession_WhenTheDatabaseDeleteFails_LeavesThePlotAndTheDrawer()
    {
        var session = new LoggingSession(1, "Session 1");
        var host = new Host(session)
        {
            DisplayedSession = session,
            IsDrawerOpen = true,
            DeleteFailure = new IOException("database is locked"),
        };

        await NewListViewModel(host).DeleteSessionAsync(session);

        Assert.Same(session, Assert.Single(host.LoggingSessions));
        Assert.Equal(0, host.ClearPlotCount);
        Assert.Same(session, host.DisplayedSession);
        Assert.True(host.IsDrawerOpen);
    }

    [Fact]
    public async Task DeleteSession_WhenTheUserCancels_LeavesThePlotAndTheDrawer()
    {
        var session = new LoggingSession(1, "Session 1");
        var host = new Host(session) { DisplayedSession = session, IsDrawerOpen = true, ConfirmAnswer = false };

        await NewListViewModel(host).DeleteSessionAsync(session);

        Assert.Same(session, Assert.Single(host.LoggingSessions));
        Assert.Equal(0, host.ClearPlotCount);
        Assert.True(host.IsDrawerOpen);
    }

    /// <summary>The single-session delete never touches the logging context or the database path.</summary>
    private static LoggingSessionListViewModel NewListViewModel(Host host) =>
        new(
            host,
            () => throw new InvalidOperationException("the single-session delete must not resolve the logging context factory"),
            Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "delete-open-session-998", "DAQiFiDatabase.db"),
            new RecordingAppLogger());

    /// <summary>
    /// The host seam, holding what the plot shows and whether the drawer is open. Its
    /// <see cref="ClearPlot"/> empties the plot as <c>DatabaseLogger.ClearPlot</c> does.
    /// </summary>
    private sealed class Host : ILoggingSessionListHost
    {
        internal Host(params LoggingSession[] sessions) =>
            LoggingSessions = new ObservableCollection<LoggingSession>(sessions);

        internal Exception? DeleteFailure { get; init; }

        internal bool ConfirmAnswer { get; init; } = true;

        internal bool IsDrawerOpen { get; set; }

        internal int ClearPlotCount { get; private set; }

        public LoggingSession? DisplayedSession { get; set; }

        public bool IsLoggingSessionSettingsOpen { set => IsDrawerOpen = value; }

        public ObservableCollection<LoggingSession> LoggingSessions { get; }

        public LoggingSession SelectedLoggingSession { set { } }

        public bool IsLoggedDataBusy { set { } }

        public string LoggedDataBusyReason { set { } }

        public bool IsLoggingActive => false;

        public bool IsSavingSession => false;

        public SessionStoreGate SessionStore { get; } = new();

        public void NotifyLoggingSessionsChanged() { }

        internal Action? WhileLoading { get; set; }

        public void DisplaySessionOnPlot(LoggingSession session)
        {
            WhileLoading?.Invoke();
            DisplayedSession = session;
        }

        public void DeleteSessionFromDatabase(LoggingSession session)
        {
            if (DeleteFailure is { } failure)
            {
                throw failure;
            }
        }

        public void ClearPlot()
        {
            ClearPlotCount++;
            DisplayedSession = null;
        }

        public void SuspendConsumer() { }

        public void ResumeConsumer() { }

        public void ClearBuffer() { }

        public void DiscardPendingBatch() { }

        public Task ShowExportDialogForSessionAsync(int sessionId) => Task.CompletedTask;

        public Task ShowExportDialogForSessionsAsync(IReadOnlyList<LoggingSession> sessions) => Task.CompletedTask;

        public Task<bool> ShowConfirmAsync(string title, string message, string affirmativeLabel, bool isDestructive) =>
            Task.FromResult(ConfirmAnswer);

        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
    }
}
