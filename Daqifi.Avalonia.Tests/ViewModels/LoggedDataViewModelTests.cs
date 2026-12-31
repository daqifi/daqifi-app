using System.ComponentModel;
using Avalonia.Controls;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Logged Data in the desktop shell: what the pane hears when the list changes, and what the shell
/// does for <see cref="LoggingSessionListViewModel"/>. The search itself is in
/// <see cref="SessionSearchViewModelTests"/>, the delete in <see cref="DeleteSessionFailureTests"/>.
/// </summary>
/// <remarks>
/// The sessions go into the shared list of <see cref="LoggingManager.Instance"/> for one test only.
/// Their IDs start at <see cref="FirstId"/>, which no other test uses.
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class LoggedDataViewModelTests : IDisposable
{
    private const int FirstId = 94_000;

    private readonly TestUiThread _ui = new() { IsThisThread = true };
    private readonly RecordingDialogs _dialogs = new();
    private readonly MessageBoxes _messages = new();
    private readonly DaqifiViewModel _shell;

    public LoggedDataViewModelTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _shell = new DaqifiViewModel(_dialogs) { MessageBox = _messages };
        _shell.LoggedData.UiThread = _ui;
    }

    private ILoggingSessionListHost Host => _shell.LoggedData;

    public void Dispose()
    {
        foreach (var session in _shell.LoggedData.LoggingSessions.Where(s => s.ID is >= FirstId and < FirstId + 100).ToList())
        {
            _shell.LoggedData.LoggingSessions.Remove(session);
        }

        _shell.Dispose();
    }

    /// <summary>
    /// A new session joins the search that is open. The pane hears the list before the matches, and
    /// EXPORT ALL and DELETE ALL ask again if they can run.
    /// </summary>
    [Fact]
    public void AChangeOfTheList_IsAnnounced_AndTheOpenSearchFollowsIt()
    {
        List(1, "Kiln ramp");
        _shell.LoggedData.SessionSearchText = "follow";
        Assert.Empty(_shell.LoggedData.VisibleLoggingSessions);
        var announced = Announcements();
        var exportAsks = 0;
        _shell.LoggedData.ExportAllLoggingSessionCommand.CanExecuteChanged += (_, _) => exportAsks++;

        var added = List(2, "Follows the list");
        Host.NotifyLoggingSessionsChanged();

        Assert.Equal([added], _shell.LoggedData.VisibleLoggingSessions);
        Assert.Equal(
            [
                nameof(_shell.LoggedData.LoggingSessions), nameof(_shell.LoggedData.HasLoggingSessions),
                nameof(_shell.LoggedData.VisibleLoggingSessions), nameof(_shell.LoggedData.HasNoSessionSearchMatches),
                nameof(_shell.LoggedData.SessionSearchNoMatchText),
            ],
            announced);
        Assert.Equal(1, exportAsks);
        Assert.True(_shell.LoggedData.ExportAllLoggingSessionCommand.CanExecute(null));
    }

    /// <summary>The save of a session changes the list on another thread. The pane hears it on the UI thread.</summary>
    [Fact]
    public async Task AChangeOnAnotherThread_IsAnnouncedOnTheUiThread()
    {
        var onUiThread = new List<bool>();
        _shell.LoggedData.PropertyChanged += (_, _) => onUiThread.Add(_ui.IsCurrent);

        await Task.Run(Host.NotifyLoggingSessionsChanged);
        _ui.RunPosted();

        Assert.NotEmpty(onUiThread);
        Assert.DoesNotContain(false, onUiThread);
    }

    /// <summary>DELETE ALL deletes the sessions that a search hides too, so its question says so.</summary>
    [Fact]
    public void TheQuestionOfDeleteAll_CountsTheSessionsThatTheSearchHides()
    {
        List(1, "Kiln ramp");
        List(2, "Delete all 77");
        List(3, "Kiln soak");
        Host.NotifyLoggingSessionsChanged();
        var total = _shell.LoggedData.LoggingSessions.Count;
        Assert.Equal(0, Host.SessionsHiddenBySearch);

        _shell.LoggedData.SessionSearchText = "delete all 77";
        Assert.Equal(total - 1, Host.SessionsHiddenBySearch);

        _shell.LoggedData.DeleteAllLoggingSessionCommand.Execute(null);

        Assert.Contains($"all {total} logging sessions? The search hides {total - 1} of them", _shell.ConfirmOverlay.Message, StringComparison.Ordinal);
        _shell.ConfirmOverlay.Cancel();
    }

    [Theory]
    [InlineData(1, 0, "Are you sure you want to delete the 1 logging session? This cannot be undone.")]
    [InlineData(1, 1, "Are you sure you want to delete the 1 logging session? The search hides it now, and it is deleted too. This cannot be undone.")]
    [InlineData(4, 0, "Are you sure you want to delete all 4 logging sessions? This cannot be undone.")]
    [InlineData(4, 1, "Are you sure you want to delete all 4 logging sessions? The search hides 1 of them now, and it is deleted too. This cannot be undone.")]
    [InlineData(4, 4, "Are you sure you want to delete all 4 logging sessions? The search hides all of them now, and they are deleted too. This cannot be undone.")]
    public void TheQuestionOfDeleteAll_HasTheNumbers(int total, int hidden, string question) =>
        Assert.Equal(question, LoggingSessionListViewModel.DeleteAllQuestion(total, hidden));

    /// <summary>
    /// The name changes at each key in the drawer. The session stays in the search, and selected,
    /// until the drawer closes.
    /// </summary>
    [Fact]
    public void ARenameInTheDrawer_LeavesTheSearchWhenTheDrawerCloses()
    {
        var session = List(1, "Rename me 94");
        _shell.LoggedData.SessionSearchText = "rename me 94";
        _shell.LoggedData.OpenLoggingSessionSettingsCommand.Execute(session);
        Assert.True(_shell.LoggedData.IsLoggingSessionSettingsOpen);
        Assert.Same(session, _shell.LoggedData.SelectedLoggingSession);

        session.Name = "Oven soak";
        Assert.Equal([session], _shell.LoggedData.VisibleLoggingSessions);

        _shell.LoggedData.CloseLoggedSessionSettingsCommand.Execute(null);
        Assert.Empty(_shell.LoggedData.VisibleLoggingSessions);
    }

    /// <summary>
    /// The pane is busy, with the name of the session, from the selection to the end of the load,
    /// also when the load fails.
    /// </summary>
    [Fact]
    public async Task ALoad_SelectsTheSession_AndIsBusyUntilItEnds()
    {
        var session = List(1, "Pump test");
        var busy = new List<string>();
        _shell.LoggedData.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(_shell.LoggedData.SelectedLoggingSession) or nameof(_shell.LoggedData.IsLoggedDataBusy) or nameof(_shell.LoggedData.LoggedDataBusyReason))
            {
                busy.Add($"{e.PropertyName}: {_shell.LoggedData.IsLoggedDataBusy}, '{_shell.LoggedData.LoggedDataBusyReason}'");
            }
        };

        // No plot in this shell, so the load fails.
        await _shell.LoggedData.DisplayLoggingSessionCommand.ExecuteAsync(session);

        Assert.Same(session, _shell.LoggedData.SelectedLoggingSession);
        Assert.Equal(
            [
                "SelectedLoggingSession: False, ''",
                "IsLoggedDataBusy: True, ''", "LoggedDataBusyReason: True, 'Loading Pump test'",
                "IsLoggedDataBusy: False, 'Loading Pump test'", "LoggedDataBusyReason: False, ''",
            ],
            busy);
    }

    /// <summary>DELETE on a row asks first. The highlight stays on the recording in the plot (#1738).</summary>
    [Fact]
    public void ADeleteThatIsCancelled_LeavesTheHighlightOnTheRecordingInThePlot()
    {
        var other = List(1, "Pump test");
        var plotted = List(2, "Kiln ramp");
        _shell.LoggedData.SelectedLoggingSession = plotted;

        _shell.LoggedData.DeleteLoggingSessionCommand.Execute(other);
        Assert.Contains("Pump test", _shell.ConfirmOverlay.Message, StringComparison.Ordinal);
        _shell.ConfirmOverlay.Cancel();

        Assert.Same(plotted, _shell.LoggedData.SelectedLoggingSession);
    }

    /// <summary>
    /// EXPORT on a row, and EXPORT ALL, open the dialog with the right sessions. The highlight stays
    /// on the recording in the plot (#1738).
    /// </summary>
    [Fact]
    public async Task EachExport_OpensTheDialogForItsSessions()
    {
        var first = List(1, "Pump test");
        var plotted = List(2, "Kiln ramp");
        _shell.LoggedData.SelectedLoggingSession = plotted;

        await _shell.LoggedData.ExportLoggingSessionCommand.ExecuteAsync(first);
        Assert.Same(plotted, _shell.LoggedData.SelectedLoggingSession);
        Assert.Equal([first.ID], Assert.Single(_dialogs.Shown).SessionIds);

        _dialogs.Shown.Clear();
        await _shell.LoggedData.ExportAllLoggingSessionCommand.ExecuteAsync(null);
        Assert.Equal(_shell.LoggedData.LoggingSessions.Select(s => s.ID), Assert.Single(_dialogs.Shown).SessionIds);

        _dialogs.Shown.Clear();
        await _shell.LoggedData.ExportLoggingSessionCommand.ExecuteAsync(null);
        Assert.Empty(_dialogs.Shown);
    }

    /// <summary>
    /// Another window stored a new recording at the ID of the session to delete. Nothing is deleted,
    /// and the list shows the recording that is stored (#680 review).
    /// </summary>
    [Fact]
    public void ADeleteOfAReplacedRecording_ShowsTheStoredOne()
    {
        using var database = new OtherDatabase();
        using var plot = new DatabaseLogger(database.Contexts);
        _shell.DbLogger = plot;
        var listed = List(1, "Deleted in the other window");
        database.Store(new LoggingSession(listed.ID, "Stored by the other window"));

        Assert.Throws<SessionReplacedException>(() => Host.DeleteSessionFromDatabase(listed));

        // The delete is not on the UI thread, so the list changes later.
        Assert.Contains(listed, _shell.LoggedData.LoggingSessions);
        _ui.RunPosted();
        Assert.Equal("Stored by the other window", Assert.Single(_shell.LoggedData.LoggingSessions, s => s.ID == listed.ID).Name);
        _shell.DbLogger = null!;
    }

    /// <summary>The plot found that the recording is not stored any more: the row goes, and the user hears why.</summary>
    [Fact]
    public void APlottedRecordingThatIsGone_LeavesTheList_AndTheUserHearsWhy()
    {
        using var database = new OtherDatabase();
        var listed = List(1, "Deleted in the other window");

        _shell.LoggedData.OnPlottedRecordingGone(listed.ID);
        Assert.Contains(listed, _shell.LoggedData.LoggingSessions);

        _ui.RunPosted();
        Assert.DoesNotContain(_shell.LoggedData.LoggingSessions, s => s.ID == listed.ID);
        Assert.Equal("Session Changed", Assert.Single(_messages.Titles));
    }

    /// <summary>A complete import replaced the session in the plot (#1209): the plot and the drawer let go of it, and of no other.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReplacedRecording_LeavesThePlotAndTheDrawer(bool isShown)
    {
        using var database = new OtherDatabase();
        using var plot = new DatabaseLogger(database.Contexts);
        _shell.DbLogger = plot;
        var shown = List(1, "SD Import - log_20261218_073052");
        shown.RecordingId = Guid.NewGuid();
        plot.CurrentSession = shown;
        _shell.LoggedData.SelectedLoggingSession = shown;
        _shell.LoggedData.IsLoggingSessionSettingsOpen = true;

        _shell.LoggedData.OnRecordingReplaced(isShown ? shown : new LoggingSession(FirstId + 2, "Other") { RecordingId = Guid.NewGuid() });

        Assert.Equal(isShown, plot.CurrentSession is null);
        Assert.Equal(!isShown, _shell.LoggedData.IsLoggingSessionSettingsOpen);
        _shell.DbLogger = null!;
    }

    private LoggingSession List(int number, string name)
    {
        var session = new LoggingSession(FirstId + number, name) { SessionStart = new DateTime(2026, 12, 20, 9, number, 0, DateTimeKind.Local) };
        _shell.LoggedData.LoggingSessions.Add(session);
        return session;
    }

    private List<string?> Announcements()
    {
        var announced = new List<string?>();
        _shell.LoggedData.PropertyChanged += (_, e) => announced.Add(e.PropertyName);
        return announced;
    }

    /// <summary>A database for the logging manager, until the test ends.</summary>
    private sealed class OtherDatabase : IDisposable
    {
        private readonly string _directory =
            Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "logged-data-" + Guid.NewGuid().ToString("N"));

        private readonly object? _real = StartOffUiThreadTests.AppDatabaseField.GetValue(LoggingManager.Instance);

        public OtherDatabase()
        {
            Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, "DAQiFiDatabase.db");
            Contexts = TestDatabase.Contexts(path);
            DatabaseMigrator.ApplyMigrations(Contexts, path);
            StartOffUiThreadTests.AppDatabaseField.SetValue(LoggingManager.Instance, Contexts);
        }

        public Microsoft.EntityFrameworkCore.IDbContextFactory<LoggingContext> Contexts { get; }

        public void Store(LoggingSession session)
        {
            using var context = Contexts.CreateDbContext();
            context.Sessions.Add(session);
            context.SaveChanges();
        }

        public void Dispose()
        {
            StartOffUiThreadTests.AppDatabaseField.SetValue(LoggingManager.Instance, _real);
            try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    private sealed class RecordingDialogs : IDialogService
    {
        public List<ExportDialogViewModel> Shown { get; } = [];

        public void Register(Control view) { }

        public void Unregister(Control view) { }

        public Task<bool?> ShowDialogAsync<T>(object ownerViewModel, object viewModel) where T : Window
        {
            Assert.IsType<DaqifiViewModel>(ownerViewModel);
            Shown.Add(Assert.IsType<ExportDialogViewModel>(viewModel));
            return Task.FromResult<bool?>(true);
        }
    }

    private sealed class MessageBoxes : IMessageBoxService
    {
        public List<string> Titles { get; } = [];

        public Task<MessageBoxResult> ShowAsync(
            string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            Titles.Add(caption);
            return Task.FromResult(MessageBoxResult.OK);
        }
    }
}
