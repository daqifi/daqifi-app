using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Exporter.Workbook;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.View;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.ViewModels;

/// <summary>What <see cref="LoggedDataViewModel"/> needs from the shell. The shell also owns its dialogs.</summary>
internal interface ILoggedDataHost
{
    /// <summary>The plot of Logged Data, and the writer of the samples. Null until the shell has its window.</summary>
    DatabaseLogger DbLogger { get; }

    /// <summary>The question over the pane.</summary>
    ConfirmOverlayViewModel ConfirmOverlay { get; }

    /// <summary>Closes the drawers of the main window.</summary>
    void CloseFlyouts();

    /// <summary>Shows a message box.</summary>
    Task ShowMessageAsync(string title, string message);

    /// <summary>Shows the result of an import, with a button that opens the session it made, if any.</summary>
    Task ShowImportOutcomeAsync(SdCardOutcome outcome);
}

/// <summary>
/// The sessions on this computer, as the Logged Data pane binds them: the list, its search, the
/// busy state, and what the user does with a session. What a load, an export or a delete does is in
/// <see cref="LoggingSessionListViewModel"/>.
/// </summary>
// Moved from DaqifiViewModel.
public sealed partial class LoggedDataViewModel : ObservableObject, ILoggingSessionListHost
{
    private readonly ILoggedDataHost _host;
    private readonly LoggingRun _run;
    private readonly LoggingDevices _devices;
    private readonly SessionStoreGate _sessionStore;
    private readonly IDialogService _dialogService;
    private readonly IAppLogger _appLogger;
    private readonly LoggingSessionListViewModel _list;

    internal LoggedDataViewModel(
        ILoggedDataHost host,
        LoggingRun run,
        LoggingDevices devices,
        SessionStoreGate sessionStore,
        Func<IDbContextFactory<LoggingContext>> contexts,
        IDialogService dialogService,
        IAppLogger appLogger)
    {
        _host = host;
        _run = run;
        _devices = devices;
        _sessionStore = sessionStore;
        _dialogService = dialogService;
        _appLogger = appLogger;
        _list = new LoggingSessionListViewModel(this, contexts, App.DatabasePath, appLogger);
        FileImport = new SdCardLogFileImport(
            sessionStore,
            (reason, percent) =>
            {
                LoggedDataBusyReason = reason ?? string.Empty;
                LoggedDataBusyPercent = percent;
                IsLoggedDataBusy = reason is not null;
            },
            appLogger);
    }

    /// <summary>The UI thread. A test can replace it.</summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    private LoggingSession _selectedLoggingSession;

    /// <summary>The session the Logged Data pane's flyouts show and rename.</summary>
    /// <remarks>
    /// Written by reference. A deleted session's ID is reused, so an ID comparison would keep the
    /// deleted object selected (#519). <see cref="LoggingSession"/> no longer compares IDs (#680);
    /// the explicit comparer keeps this setter right if it ever does again.
    /// </remarks>
    public LoggingSession SelectedLoggingSession
    {
        get => _selectedLoggingSession;
        set => SetProperty(ref _selectedLoggingSession, value, ReferenceEqualityComparer.Instance);
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportSdCardLogFileCommand))]
    private bool _isLoggedDataBusy;

    [ObservableProperty]
    private string _loggedDataBusyReason;

    [ObservableProperty]
    private bool _isLoggingSessionSettingsOpen;

    private readonly ObservableCollection<LoggingSession> _fallbackLoggingSessions = [];

    public ObservableCollection<LoggingSession> LoggingSessions => DaqifiViewModel.TryGetLoggingManager()?.LoggingSessions ?? _fallbackLoggingSessions;
    public bool HasLoggingSessions => LoggingSessions.Count > 0;

    /// <summary>
    /// The Logged Data empty state. A recording joins <see cref="LoggingSessions"/> only when it
    /// stops, so while one runs the state says so instead of asking for REC (#1265).
    /// </summary>
    public string NoSessionsTitle => _run.IsRecording ? "RECORDING IN PROGRESS" : "NO SESSIONS";

    /// <summary>The line under <see cref="NoSessionsTitle"/>. A recording on the device's SD card
    /// never joins the list by itself: the user imports it.</summary>
    public string NoSessionsText =>
        !_run.IsRecording ? "Turn on REC in Live Graph to record a session, or import an SD card log or a CSV export."
        : _run.IsOn && !_devices.IsLogToDeviceMode ? RecordingShowsHereText
        : RecordingOnSdCardText;

    /// <summary>The two recording lines, which the phone's empty state shows too.</summary>
    internal const string RecordingShowsHereText = "The session shows here when you stop the recording.";
    internal const string RecordingOnSdCardText =
        "The device records to its SD card. After you stop the recording, import it from DAQiFi SD CARD.";

    /// <summary>The text in the search box above the Logged Data session list.</summary>
    public string SessionSearchText
    {
        get => _sessionSearchText;
        set
        {
            if (SetProperty(ref _sessionSearchText, value ?? string.Empty))
            {
                RefreshSessionSearch();
            }
        }
    }
    private string _sessionSearchText = string.Empty;

    /// <summary>The sessions that match <see cref="SessionSearchText"/>, or null while the box is
    /// blank. Kept, not computed on each read, so one keystroke filters the list once.</summary>
    private IReadOnlyList<LoggingSession>? _sessionSearchMatches;

    /// <summary>
    /// <see cref="LoggingSessions"/> newest first, as the phone lists them (#1225). One live
    /// collection that <see cref="RefreshSessionSearch"/> keeps in step one session at a time, so a
    /// new recording goes in at the top while the selection and the scroll position stay.
    /// </summary>
    private readonly ObservableCollection<LoggingSession> _newestFirstSessions = [];

    /// <summary>
    /// What the session list shows: all the sessions newest first while the search box is blank,
    /// always the same live collection; otherwise the sessions that match
    /// (<see cref="LoggingSessionListViewModel.FilterSessions"/>), in the same order.
    /// </summary>
    public IEnumerable<LoggingSession> VisibleLoggingSessions =>
        (IEnumerable<LoggingSession>?)_sessionSearchMatches ?? _newestFirstSessions;

    /// <summary>True when there are sessions but none matches the search, so the list shows
    /// <see cref="SessionSearchNoMatchText"/> instead of an empty space.</summary>
    public bool HasNoSessionSearchMatches => _sessionSearchMatches is { Count: 0 } && HasLoggingSessions;

    public string SessionSearchNoMatchText => $"No sessions match '{SessionSearchText.Trim()}'";

    [RelayCommand]
    private void ClearSessionSearch() => SessionSearchText = string.Empty;

    /// <summary>
    /// A rename in the session drawer changes <see cref="LoggingSession.Name"/> in place, which no
    /// collection change reports, so the search is run again when the drawer closes (#732 review).
    /// Not on each keystroke: the session the user is renaming must stay in the list, and selected,
    /// until the edit is finished.
    /// </summary>
    partial void OnIsLoggingSessionSettingsOpenChanged(bool value)
    {
        if (!value && _sessionSearchMatches is not null)
        {
            RefreshSessionSearch();
        }
    }

    internal void RefreshSessionSearch()
    {
        LoggingSessionListViewModel.ShowNewestFirst(_newestFirstSessions, LoggingSessions);
        _sessionSearchMatches = string.IsNullOrWhiteSpace(SessionSearchText)
            ? null
            : LoggingSessionListViewModel.FilterSessions(_newestFirstSessions, SessionSearchText);
        OnPropertyChanged(nameof(VisibleLoggingSessions));
        OnPropertyChanged(nameof(HasNoSessionSearchMatches));
        OnPropertyChanged(nameof(SessionSearchNoMatchText));
    }

    [RelayCommand]
    private void CloseLoggedSessionSettings()
    {
        IsLoggingSessionSettingsOpen = false;
    }

    [RelayCommand]
    private void OpenLoggingSessionSettings(LoggingSession? session)
    {
        if (session == null)
        {
            return;
        }

        _host.CloseFlyouts();
        SelectedLoggingSession = session;
        IsLoggingSessionSettingsOpen = true;
    }

    // Thin command bindings: the logged-data session-list logic lives in _list
    // (issue #592). XAML still binds DisplayLoggingSessionCommand / ExportLoggingSessionCommand /
    // ExportAllLoggingSessionCommand on this view model, so DataContext bindings are unchanged.
    [RelayCommand]
    private Task DisplayLoggingSession(LoggingSession? session) => _list.DisplaySessionAsync(session);

    /// <summary>The compare button of a row: shows that session pale under the open one, and a second click ends it.</summary>
    /// <remarks>On while it reads: a second click must be able to end it, and a disabled button loses the keyboard focus.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CompareLoggingSession(LoggingSession? session) => _host.DbLogger.Comparison.CompareCommand.ExecuteAsync(session);

    internal Task WhenLoggedDataIdleAsync()
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(IsLoggedDataBusy) && !IsLoggedDataBusy)
            {
                PropertyChanged -= OnChanged;
                idle.TrySetResult();
            }
        }

        PropertyChanged += OnChanged;
        if (!IsLoggedDataBusy)
        {
            PropertyChanged -= OnChanged;
            idle.TrySetResult();
        }

        return idle.Task;
    }

    [RelayCommand]
    private Task ExportLoggingSession(LoggingSession? session) => _list.ExportSessionAsync(session);

    /// <summary>
    /// Opens the session in Excel, or in the program that this computer has for a workbook. A second click opens the
    /// same file again. The export dialog shows the progress, and stays only when there is something to say.
    /// </summary>
    [RelayCommand]
    private async Task OpenInSpreadsheet(LoggingSession? session)
    {
        if (session == null) { return; }

        SelectedLoggingSession = session;
        if (_openedWorkbooks.Find(session) is { } file && await ExternalLaunch.OpenFileAsync(file)) { return; }

        var export = new ExportDialogViewModel(session.ID, openInSpreadsheet: true);
        await _dialogService.ShowDialogAsync<ExportDialog>(_host, export);
        if (export.OpenedWorkbook is { } opened) { _openedWorkbooks.Remember(session, opened); }
    }

    private readonly OpenedWorkbooks _openedWorkbooks = new();

    [RelayCommand(CanExecute = nameof(HasLoggingSessions))]
    private Task ExportAllLoggingSession() => _list.ExportAllSessionsAsync();

    [RelayCommand]
    private Task DeleteLoggingSession(LoggingSession? session) => _list.DeleteSessionAsync(session);

    /// <summary>Deletes a session that the person said yes to in another question: the one about an AI assistant.</summary>
    internal Task DeleteConfirmedAsync(LoggingSession session) => _list.DeleteSessionAsync(session, isConfirmed: true);

    [RelayCommand(CanExecute = nameof(HasLoggingSessions))]
    private Task DeleteAllLoggingSession() => _list.DeleteAllSessionsAsync();

    private bool CanImportSdCardLogFile => !IsLoggedDataBusy;

    [RelayCommand(CanExecute = nameof(CanImportSdCardLogFile))]
    private async Task ImportSdCardLogFile()
    {
        try
        {
            // Win32 OpenFileDialog → StorageProvider picker owned by the app main window
            // (hal: file_pickers).
            if (DaqifiViewModel.GetMainWindow() is not { } main)
            {
                return;
            }

            var files = await main.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select an SD Card Log or a CSV Export to Import",
                AllowMultiple = false,
                // Built from Core's own SupportedExtensions, so a format Core gains is offered
                // here without an edit — and one it drops stops being offered. A .csv is either
                // a firmware log or an export of this app; the importer tells them apart (#1125).
                FileTypeFilter = SdCardLogFormatInfo.BuildFilePickerFileTypes()
            });

            var selectedPath = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (selectedPath == null) return;

            await ImportLogFileAsync(selectedPath);
        }
        catch (Exception ex)
        {
            // The picker failed: the import handles its own faults.
            _appLogger.Error(ex, "Error importing SD card log file");
            await _host.ShowMessageAsync("Import Failed",
                "Failed to import the selected file. Please verify the file is a valid SD card log file and try again.");
        }
    }

    /// <summary>Imports the file that the user picked, and tells the user the result.</summary>
    internal async Task ImportLogFileAsync(string path)
    {
        using var cancellation = new CancellationTokenSource();
        _importCancellation = cancellation;
        CanCancelImport = true;
        SdCardOutcome? outcome;
        try { outcome = await FileImport.ImportAsync(path, cancellation.Token); }
        finally
        {
            _importCancellation = null;
            CanCancelImport = false;
        }

        if (outcome != null) { await _host.ShowImportOutcomeAsync(outcome); }
    }

    private CancellationTokenSource? _importCancellation;

    /// <summary>The busy pane shows the import of a file, and its Cancel can stop it.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelImportCommand))]
    private bool _canCancelImport;

    /// <summary>How much of the busy work is done, or null when that is not known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoggedDataBusyBarMoving))]
    private int? _loggedDataBusyPercent;

    /// <summary>The busy bar moves from side to side: there is no percentage to show.</summary>
    public bool IsLoggedDataBusyBarMoving => LoggedDataBusyPercent is null;

    /// <summary>Stops the import of a file. What it stored is removed, and the file itself is not changed.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelImport))]
    private void CancelImport()
    {
        if (_importCancellation is not { } cancellation) { return; }

        CanCancelImport = false;
        LoggedDataBusyPercent = null;
        LoggedDataBusyReason = "Cancelling...";
        _ = cancellation.CancelAsync(); // its callbacks run on the pool
    }

    /// <summary>The import of a file from the disk.</summary>
    internal SdCardLogFileImport FileImport { get; }

    /// <summary>
    /// Announces the list, the search and the two commands for all sessions. The list changes on other
    /// threads too: the save of a session and a delete are in the background.
    /// </summary>
    public void NotifyLoggingSessionsChanged() => UiThread.RunOrPost(() =>
    {
        OnPropertyChanged(nameof(LoggingSessions));
        OnPropertyChanged(nameof(HasLoggingSessions));
        _host.DbLogger?.Comparison.StopComparingWithout(LoggingSessions);
        // A session added or deleted while the user searches joins or leaves the matches.
        RefreshSessionSearch();
        DeleteAllLoggingSessionCommand.NotifyCanExecuteChanged();
        ExportAllLoggingSessionCommand.NotifyCanExecuteChanged();
    });

    #region ILoggingSessionListHost implementation

    // The list view model reaches the view model's bound logged-data state (SelectedLoggingSession,
    // IsLoggedDataBusy, LoggedDataBusyReason, LoggingSessions) through their existing public members,
    // which already satisfy the ILoggingSessionListHost setters/getters implicitly. Only the members
    // below need an explicit bridge because they map onto DbLogger, desktop singletons, or WPF the
    // list view model intentionally never touches directly.

    /// <summary>True while logging is active. Sourced from <see cref="LoggingManager"/>.</summary>
    // IsRecording, not Active (#845): a preview writes no row, so DELETE ALL cannot race it. And
    // IsStartingRun: a recording start saves its session row before IsRecording reads true (review
    // of #914). The session-store claim of the start is what keeps the purge out; this only makes
    // DELETE ALL say why.
    bool ILoggingSessionListHost.IsLoggingActive => LoggingManager.Instance.IsRecording || _run.IsStartingRun;

    /// <summary>True while a stopped session is still being saved. Sourced from <see cref="LoggingManager"/>.</summary>
    bool ILoggingSessionListHost.IsSavingSession => LoggingManager.Instance.IsSavingSession;

    int ILoggingSessionListHost.SessionsHiddenBySearch => LoggingSessions.Count - VisibleLoggingSessions.Count();

    SessionStoreGate ILoggingSessionListHost.SessionStore => _sessionStore;

    /// <summary>The session the plot shows (#998). Null until a load finishes, and after a clear.</summary>
    LoggingSession? ILoggingSessionListHost.DisplayedSession => _host.DbLogger?.CurrentSession;

    void ILoggingSessionListHost.DisplaySessionOnPlot(LoggingSession session) => _host.DbLogger.DisplayLoggingSession(session);

    void ILoggingSessionListHost.DeleteSessionFromDatabase(LoggingSession session)
    {
        try
        {
            _host.DbLogger.DeleteLoggingSession(session);
        }
        catch (SessionReplacedException)
        {
            // Another writer deleted this recording, or stored a new one at its ID, while the
            // confirmation was open (#680 review). Nothing was deleted. Show what is stored at that ID
            // now; the list view model tells the user. Posted, because this runs off the UI thread.
            var id = session.ID;
            UiThread.Post(() => LoggingManager.Instance.ApplyPersistedSessionChanges([id], [id]));
            throw;
        }
    }

    /// <summary>
    /// A complete import removed <paramref name="gone"/>, an incomplete one of the same log (#1209), so it
    /// leaves the plot and the settings drawer too. The import tells the user.
    /// </summary>
    internal void OnRecordingReplaced(LoggingSession gone)
    {
        if (gone.RecordingId is null)
        {
            return;
        }

        if (_host.DbLogger?.CurrentSession?.RecordingId == gone.RecordingId)
        {
            _host.DbLogger.ClearPlot();
        }

        if (SelectedLoggingSession?.RecordingId == gone.RecordingId)
        {
            IsLoggingSessionSettingsOpen = false;
        }
    }

    /// <summary>
    /// The plot found that another window deleted the recording to show. The list shows what is stored
    /// at that ID now, and one sentence says why the plot is empty.
    /// </summary>
    internal void OnPlottedRecordingGone(int sessionId) => UiThread.Post(async () =>
    {
        try
        {
            LoggingManager.Instance.ApplyPersistedSessionChanges([sessionId], [sessionId]);
            await _host.ShowMessageAsync("Session Changed",
                "This session was changed or deleted in another DAQiFi window. The list now shows what is stored.");
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Failed to show that a session is not stored any more");
        }
    });

    void ILoggingSessionListHost.ClearPlot() => _host.DbLogger.ClearPlot();

    void ILoggingSessionListHost.SuspendConsumer() => _host.DbLogger.SuspendConsumer();

    void ILoggingSessionListHost.ResumeConsumer() => _host.DbLogger.ResumeConsumer();

    void ILoggingSessionListHost.ClearBuffer() => _host.DbLogger.ClearBuffer();

    void ILoggingSessionListHost.DiscardPendingBatch() => _host.DbLogger.DiscardPendingBatch();

    /// <summary>
    /// Builds and presents the single-session export dialog. Kept on the host because the dialog view
    /// model resolves services from the desktop container and presentation is a WPF concern.
    /// </summary>
    async Task ILoggingSessionListHost.ShowExportDialogForSessionAsync(int sessionId)
    {
        var exportDialogViewModel = new ExportDialogViewModel(sessionId);

        // UI-test hook: when DAQIFI_TEST_EXPORT_PATH is set, export straight to that directory
        // with no SaveFileDialog (mirrors DAQIFI_TEST_MODE / AppDataPaths). Unset in production,
        // where the interactive dialog below is used unchanged.
        if (Common.AppDataPaths.TestExportPath != null)
        {
            await exportDialogViewModel.ExportToDirectoryAsync(Common.AppDataPaths.TestExportPath);
            return;
        }

        await _dialogService.ShowDialogAsync<ExportDialog>(_host, exportDialogViewModel);
    }

    /// <summary>Builds and presents the "export all" dialog for the supplied sessions.</summary>
    async Task ILoggingSessionListHost.ShowExportDialogForSessionsAsync(IReadOnlyList<LoggingSession> sessions)
    {
        var exportDialogViewModel = new ExportDialogViewModel(sessions);

        // UI-test hook: see ShowExportDialogForSessionAsync above. Same seam, so "Export All" is
        // equally dialog-free and deterministic under automation when the env var is set.
        if (Common.AppDataPaths.TestExportPath != null)
        {
            await exportDialogViewModel.ExportToDirectoryAsync(Common.AppDataPaths.TestExportPath);
            return;
        }

        await _dialogService.ShowDialogAsync<ExportDialog>(_host, exportDialogViewModel);
    }

    /// <summary>Routes the list view model's confirmations through the in-pane confirm overlay.</summary>
    Task<bool> ILoggingSessionListHost.ShowConfirmAsync(string title, string message, string affirmativeLabel, bool isDestructive)
        => _host.ConfirmOverlay.ShowAsync(title, message, affirmativeLabel, isDestructive);

    /// <summary>Routes the list view model's informational messages through the MahApps message dialog.</summary>
    Task ILoggingSessionListHost.ShowMessageAsync(string title, string message)
        => _host.ShowMessageAsync(title, message);

    #endregion

    /// <summary>The run changed what <see cref="NoSessionsTitle"/> and <see cref="NoSessionsText"/> say.</summary>
    internal void RefreshNoSessionsText()
    {
        OnPropertyChanged(nameof(NoSessionsTitle));
        OnPropertyChanged(nameof(NoSessionsText));
    }

    /// <summary>A search that hides the session would leave it on the plot with no row selected.</summary>
    internal void ClearSearchThatHides(LoggingSession session)
    {
        if (_sessionSearchMatches is { } matches && !matches.Contains(session))
        {
            ClearSessionSearch();
        }
    }

    /// <inheritdoc cref="LoggingSessionListViewModel.AttachCollection"/>
    internal void AttachCollection(ObservableCollection<LoggingSession> sessions) => _list.AttachCollection(sessions);

    /// <inheritdoc cref="LoggingSessionListViewModel.DetachCollection"/>
    internal void DetachCollection() => _list.DetachCollection();
}
