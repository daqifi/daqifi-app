using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Research;
using Daqifi.Desktop.Exporter.Workbook;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OxyPlot;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// Mobile "APP LOGS" half of the Storage tab — the phone projection of the desktop
/// Logged Data pane's locally-logged session list (#7). Reads the same
/// <see cref="LoggingManager.Instance"/> session collection the desktop pane binds
/// to (populated on mobile by <c>App.InitializeMobile</c>) and offers the
/// non-destructive **export** action via the reused
/// <see cref="OptimizedLoggingSessionExporter"/> + the platform save picker.
///
/// The inline session PLOT VIEWER and DELETE / DELETE-ALL (#7 phase-2) reuse the desktop's
/// WPF-free building blocks directly — <see cref="SessionDataRepository"/> (load + transactional
/// delete over the injected DbContext factory) and <see cref="PlotModelFactory"/> for a styled
/// OxyPlot model, plus the reusable <see cref="ConfirmOverlayViewModel"/> for destructive confirms
/// (the desktop MahApps MessageBoxService is main-window-bound and NOT reusable on mobile). The
/// heavy DB read + plot build run off the UI thread; the viewer uses the same two-phase strategy
/// as the desktop (fast initial batch, full-range downsample for large sessions) so the phone never
/// materializes millions of rows.
/// </summary>
public partial class LoggedSessionsMobileViewModel : ObservableObject
{
    private readonly IAppLogger _appLogger = AppLogger.Instance;

    /// <summary>Set by the view (which owns the TopLevel): shows the save picker for a
    /// single-session export, given a suggested name WITHOUT an extension (the picker adds
    /// it), and returns the picked file, or null if cancelled.</summary>
    /// <remarks>A storage item, not a path: on Android the pick is a <c>content://</c> URI
    /// that has no path at all (issue #587). <see cref="StorageExportWriter"/> writes through
    /// the item's own stream.</remarks>
    public Func<string, Task<IStorageFile?>>? SaveFileResolver { get; set; }

    /// <summary>As <see cref="SaveFileResolver"/>, for a file of another type.</summary>
    public Func<string, ExportFileType, Task<IStorageFile?>>? SaveTypeResolver { get; set; }

    /// <summary>Set by the view: asks for the type of file, under a title. Null where nobody can answer: then it is CSV.</summary>
    public Func<string, Task<ExportFileType?>>? FileTypeResolver { get; set; }

    /// <summary>Set by the view: shows the folder picker for a multi-session "Export all"
    /// (one file per session) and returns the picked folder, or null if cancelled.</summary>
    public Func<Task<IStorageFolder?>>? SaveFolderResolver { get; set; }

    /// <summary>Set by the view: where the user last tapped, in top-level coordinates, so an iPad
    /// can point the share popover at the Share button (#1019). Null gives a centred sheet.</summary>
    public Func<Rect?>? ShareAnchorResolver { get; set; }

    /// <summary>The platform share sheet, or null where the head registers none (desktop). Settable
    /// for the tests, which have no phone head.</summary>
    internal IFileSharer? Sharer { get; set; } = FileSharer.Current;

    /// <summary>True when this head can open a share sheet. The Share buttons show only then.</summary>
    public bool CanShare => Sharer is not null;

    /// <summary>Makes the exporter for one export or share. Settable for the tests, which give it
    /// their own database instead of the app's.</summary>
    internal Func<OptimizedLoggingSessionExporter> NewExporter { get; set; } = static () => new OptimizedLoggingSessionExporter();

    /// <summary>As <see cref="NewExporter"/>, for a workbook.</summary>
    internal Func<WorkbookExporter> NewWorkbookExporter { get; set; } =
        static () => new WorkbookExporter(Daqifi.Desktop.App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>());

    /// <summary>As <see cref="NewExporter"/>, for the files of analysis programs.</summary>
    internal Func<ResearchExporter> NewResearchExporter { get; set; } =
        static () => new ResearchExporter(Daqifi.Desktop.App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>());

    /// <summary>Keeps the computer or the phone awake during an export or a share. Settable for the tests.</summary>
    internal IKeepAwake KeepAwake { get; set; } = KeepAwakeOwner.ForThisProcess;

    public ObservableCollection<LoggingSession> Sessions { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSessions))]
    [NotifyPropertyChangedFor(nameof(HasNoSessions))]
    private bool _loaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoSessions))]
    [NotifyPropertyChangedFor(nameof(LoadFailed))]
    private bool _loadFailedFlag;

    public bool HasSessions => Sessions.Count > 0;

    // Only the definitive "no sessions" empty state — NOT a failed load, which would
    // otherwise render as "NO LOGGED SESSIONS" and hide that the list couldn't load.
    public bool HasNoSessions => Loaded && !LoadFailedFlag && Sessions.Count == 0;

    /// <summary>
    /// How the app records now, or null when it does not. The list does not have a recording until
    /// its first samples are committed, and never one on the SD card, so the empty state says that
    /// it runs instead of how to start one (#1265).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoSessionsTitle))]
    [NotifyPropertyChangedFor(nameof(NoSessionsText))]
    private LoggingMode? _recordingMode;

    public string NoSessionsTitle => RecordingMode is null ? "NO LOGGED SESSIONS" : "RECORDING IN PROGRESS";

    public string NoSessionsText => RecordingMode switch
    {
        null => "In Live Graph, turn on “Record in this app” and tap “Start recording”. Imported sessions also appear here.",
        LoggingMode.SdCard => LoggedDataViewModel.RecordingOnSdCardText,
        _ => LoggedDataViewModel.RecordingShowsHereText,
    };

    /// <summary>The <see cref="RecordingMode"/> of the app-wide run state.</summary>
    internal static LoggingMode? AppRecordingMode() =>
        LoggingManager.Instance is { IsRecording: true } manager ? manager.CurrentMode : null;

    /// <summary>
    /// Follows the app-wide run state. Every start and end of a recording changes it, also a start
    /// that fails, which raises neither <see cref="MobileShellViewModel.StreamingStopped"/> nor
    /// <see cref="RecordingResultNotice.RecordingCommitted"/> (review of PR #1275).
    /// </summary>
    internal void OnRunStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LoggingManager.IsRecording)) { RecordingMode = _readRecordingMode(); }
    }

    /// <summary>True when the last load threw — the view shows an error + Retry instead
    /// of the definitive empty state.</summary>
    public bool LoadFailed => LoadFailedFlag;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBusyOverlay))]
    private bool _isBusy;

    /// <summary>True while a share prepares its CSV. A share can start from the session viewer,
    /// so its progress must show above the viewer (review of PR #1031).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBusyOverlay))]
    private bool _isSharing;

    /// <summary>
    /// Whether the busy overlay shows. It is above the session viewer, so it does not show for a
    /// list reload while the viewer is open: that reload is not the user's action, and the viewer
    /// would flash under a scrim. A share from the viewer is the user's action, so it shows.
    /// </summary>
    public bool ShowBusyOverlay => IsBusy && (!IsViewerOpen || IsSharing);

    /// <summary>The status banner: the result of the last export, share, delete or load. It is pinned
    /// below the list, so it shows without a scroll (#1123).</summary>
    [ObservableProperty]
    private string _statusMessage = string.Empty;

    /// <summary>The status banner's close button.</summary>
    [RelayCommand]
    private void DismissStatus() => StatusMessage = string.Empty;

    /// <summary>
    /// What to do after an export that failed. The phone app has no place to read the logs, so a
    /// failure must not say "see logs" (#1123). An export fails when the picked place refuses the
    /// write or the storage is full.
    /// </summary>
    internal const string ExportRetryHint = "Pick a different folder, or free some storage, and try again.";

    /// <summary>
    /// The busy overlay's text while an operation runs. It is not <see cref="StatusMessage"/>: the
    /// status line shows through the overlay's scrim, and the overlay showed the same text twice,
    /// "Exporting…" in the centre and on the status line (#984).
    /// </summary>
    [ObservableProperty]
    private string _busyMessage = string.Empty;

    /// <summary>The percentage the overlay's bar shows, when <see cref="IsBusyBarMoving"/> is false.</summary>
    [ObservableProperty]
    private int _busyPercent;

    /// <summary>True while an operation runs with no percentage: before an export's first report, and
    /// for a delete. The bar then moves from side to side.</summary>
    [ObservableProperty]
    private bool _isBusyBarMoving;

    /// <summary>True while an export or a share runs that the overlay's Cancel can stop (#1327).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelBusyCommand))]
    private bool _canCancelBusy;

    /// <summary>The export or share that runs now, or null.</summary>
    private CancellationTokenSource? _busyCancellation;

    /// <summary>Shows Cancel, and gives the token to pass to the work. Cancel goes away when
    /// <see cref="IsBusy"/> does.</summary>
    internal CancellationToken AllowCancel()
    {
        _busyCancellation = new CancellationTokenSource();
        CanCancelBusy = true;
        return _busyCancellation.Token;
    }

    /// <summary>
    /// Stops the export or the share (#1327), as Cancel does for the desktop export and for an SD
    /// card operation. Android Back does the same (<see cref="MobileBackNavigation"/>). The overlay
    /// stays until the work has stopped and its files are removed.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCancelBusy))]
    private void CancelBusy()
    {
        if (!CanCancelBusy) { return; }

        CanCancelBusy = false;
        BusyMessage = "Cancelling…";
        _appLogger.Information("Mobile: the user cancelled an export or a share.");
        // CancelAsync: the token's callbacks run on the pool, not on the UI thread.
        _ = _busyCancellation?.CancelAsync();
    }

    /// <summary>The status line after a cancelled export that left no file.</summary>
    internal const string ExportCancelled = "Export cancelled.";

    /// <summary>The status line after a cancelled share.</summary>
    internal const string ShareCancelled = "Share cancelled.";

    // --- Session viewer + delete (#7 phase-2) ---

    /// <summary>Nested confirm overlay for destructive delete actions. Reuses the WPF-free
    /// <see cref="ConfirmOverlayViewModel"/> the desktop panes use; the view binds to
    /// <c>ConfirmOverlay.*</c> and the awaited <see cref="ConfirmOverlayViewModel.ShowAsync"/>
    /// resolves when the user taps DELETE or cancels.</summary>
    public ConfirmOverlayViewModel ConfirmOverlay { get; } = new();

    /// <summary>What to do with a workbook that is ready.</summary>
    public SpreadsheetChoiceViewModel SpreadsheetChoice { get; } = new();

    /// <summary>The question before an export or a share: which type of file.</summary>
    public FileTypeChoiceViewModel FileTypeChoice { get; } = new();

    /// <summary>Per-channel legend chips for the currently-viewed session. They are the desktop
    /// legend's own <see cref="LoggedSeriesLegendItem"/>s, so a tap shows or hides the channel's
    /// trace the same way (#1137). The plot's own legend stays disabled.</summary>
    public ObservableCollection<LoggedSeriesLegendItem> ViewerChannels { get; } = new();

    /// <summary>True when the session has two or more channels, so "Hide all" / "Show all" shows.</summary>
    public bool ViewerHasManyChannels => ViewerChannels.Count > 1;

    /// <summary>True when one or more channels are hidden. The all-channels button then shows them.</summary>
    public bool ViewerAnyChannelHidden => ViewerChannels.Any(channel => !channel.IsVisible);

    /// <summary>True when the session has channels and all of them are hidden.</summary>
    public bool ViewerAllChannelsHidden => ViewerChannels.Count > 0 && !ViewerChannels.Any(channel => channel.IsVisible);

    /// <summary>The text of the all-channels button.</summary>
    public string ViewerAllChannelsLabel => ViewerAnyChannelHidden ? "Show all" : "Hide all";

    /// <summary>The OxyPlot model for the viewed session, or null while loading / when it has no data.</summary>
    [ObservableProperty]
    private PlotModel? _sessionPlotModel;

    /// <summary>The spectrum and the histogram of the viewed session, in the place of its plot.</summary>
    public RecordedLabViewModel Lab { get; } = new();

    /// <summary>The time of X = 0 on the plot, or null while no plot shows.</summary>
    private DateTime? _viewerOrigin;

    /// <summary>Opens the lab on what the plot shows now, or goes back to the plot.</summary>
    [RelayCommand]
    private void ToggleViewerLab()
    {
        if (!Lab.IsOpen && _viewerOrigin is { } origin
            && SessionPlotModel?.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.TIME_AXIS_KEY) is { } time)
        {
            Lab.SetRange(origin, time.ActualMinimum, time.ActualMaximum);
        }

        Lab.IsOpen = !Lab.IsOpen;
    }

    private void ShowInLab(LoggingSession session, DateTime? origin, IEnumerable<LoggedSeriesLegendItem> channels)
    {
        _viewerOrigin = origin;
        if (origin is null || _factory is null) { return; }
        Lab.SetRecording(new DatabaseRecording(session, _factory), RecordedLabViewModel.SignalsOf(channels));
    }

    private void CloseLab()
    {
        _viewerOrigin = null;
        Lab.IsOpen = false;
        Lab.SetRecording(null, []);
    }

    /// <summary>True while the session-viewer overlay is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBusyOverlay))]
    private bool _isViewerOpen;

    /// <summary>A share failure while the viewer is open. The viewer covers the list's status
    /// line, so it shows this itself (review of PR #1031). Empty when there is nothing to say.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewerHasNotice))]
    private string _viewerNotice = string.Empty;

    public bool ViewerHasNotice => !string.IsNullOrEmpty(ViewerNotice);

    /// <summary>True while the plot shows a part of the samples and the viewer reads all of them, as the
    /// desktop's <c>IsRefiningData</c>. A short pulse can be missing until then.</summary>
    [ObservableProperty]
    private bool _isViewerRefining;

    /// <summary>True while the viewer is loading the session's samples off the UI thread.</summary>
    [ObservableProperty]
    private bool _isViewerLoading;

    /// <summary>The viewed session's name, shown in the viewer header.</summary>
    [ObservableProperty]
    private string _viewerTitle = string.Empty;

    /// <summary>
    /// The viewed session's sample rate, shown beside its name (review of PR #1229): the viewer
    /// covers the list row that shows it. Empty when the rate is not known.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasViewerRate), nameof(ViewerHasSeveralRates))]
    private string _viewerRate = string.Empty;

    /// <summary>True when the viewed session's rate is known.</summary>
    public bool HasViewerRate => !string.IsNullOrEmpty(ViewerRate);

    /// <summary>
    /// True when the rate names each device ("Nyquist 1 E898: 100 Hz · Demo board: 100 Hz"). That is too
    /// long for a place beside the session's name on a phone.
    /// </summary>
    public bool ViewerHasSeveralRates => ViewerRate.Contains(LoggingSession.RATE_SEPARATOR);

    /// <summary>Viewer status line (loading / empty / error); empty once the plot is shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewerHasStatus))]
    private string _viewerStatus = string.Empty;

    public bool ViewerHasStatus => !string.IsNullOrEmpty(ViewerStatus);

    /// <summary>Lazily-built read/delete repository over the mobile DI DbContext factory.</summary>
    private SessionDataRepository? _repository;

    /// <summary>The DbContext factory the repository was built over, cached for the static
    /// single-timestamp value-spread helper (which takes the factory directly).</summary>
    private IDbContextFactory<LoggingContext>? _factory;

    /// <summary>Reads the committed session list. A pure SELECT; see <see cref="LoadSessionsAsync"/>.</summary>
    private readonly Func<IReadOnlyList<LoggingSession>> _loadSnapshot;

    /// <summary>Runs the bound-collection mutation on the UI thread; completes once it has run.</summary>
    private readonly Func<Action, Task> _invokeOnUiAsync;

    /// <summary>Reads <see cref="RecordingMode"/>.</summary>
    private readonly Func<LoggingMode?> _readRecordingMode;

    /// <summary>The gate that the SD CARD half's imports claim, so a delete sees a running import.</summary>
    private readonly SessionStoreGate _sessionStore;

    public LoggedSessionsMobileViewModel()
        : this(
            static () => LoggingManager.Instance.GetLoggingSessionsSnapshot(),
            static action => Dispatcher.UIThread.InvokeAsync(action).GetTask(),
            AppRecordingMode,
            SessionStoreGate.Phone)
    {
    }

    /// <summary>
    /// Test seam (review of PR #609). The unit tests have no Avalonia lifetime, so
    /// <c>LoggingManager.Instance</c> throws and <c>Dispatcher.UIThread.InvokeAsync</c> never runs
    /// its action. The tests pass a snapshot source and an inline UI invoker instead; everything
    /// else is the real code.
    /// </summary>
    internal LoggedSessionsMobileViewModel(
        Func<IReadOnlyList<LoggingSession>> loadSnapshot,
        Func<Action, Task> invokeOnUiAsync,
        Func<LoggingMode?>? readRecordingMode = null,
        SessionStoreGate? sessionStore = null)
    {
        _loadSnapshot = loadSnapshot;
        _invokeOnUiAsync = invokeOnUiAsync;
        _readRecordingMode = readRecordingMode ?? (static () => null);
        _sessionStore = sessionStore ?? new SessionStoreGate();
        Comparison = new RecordingComparison(this);
        Comparison.Placed += () => Lab.SetCompared(_factory is null ? null : Comparison.ForLab(_factory));
        ViewerChannels.CollectionChanged += (_, _) => OnViewerChannelVisibilityChanged();
        // Fire-and-forget: Reload hydrates off the UI thread and handles its own
        // errors, so there is nothing to await at construction.
        _ = Reload();
    }

    [RelayCommand]
    private async Task Reload()
    {
        // A tap on the Logged Data tab while its viewer or a question is open goes back to the list. Leaving
        // the page has closed both already (SetViewVisible). Runs before the IsBusy guard so it still
        // resets even mid-load.
        CloseViewer();
        ConfirmOverlay.Cancel();
        SpreadsheetChoice.Close();

        await LoadSessionsAsync();
    }

    /// <summary>
    /// Re-reads the list in place because a phone recording has just been committed to SQLite
    /// (review of PR #609). <see cref="StorageMobileView"/> calls it when the shell raises
    /// <see cref="RecordingResultNotice.RecordingCommitted"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The user can stop a recording and open Logged Data while the Live Graph banner still says
    /// "Saving the recording…". That visit's snapshot is read before the writer commits, and APP
    /// LOGS lists only a session with a committed sample, so the list showed no new recording until
    /// a manual Refresh or another visit, even after the banner said it was saved.
    /// </para>
    /// <para>
    /// Unlike <see cref="Reload"/>, this does not close a session viewer or a confirm that the user
    /// opened meanwhile: nobody re-entered the list, so there is nothing left over to dismiss. Only
    /// the list underneath changes. And it is not dropped while a load, an export or a delete holds
    /// <see cref="IsBusy"/>: a load in flight may have read its snapshot before the commit, so the
    /// re-read runs as soon as the busy operation ends (<see cref="OnIsBusyChanged"/>).
    /// </para>
    /// </remarks>
    internal void RefreshSessions()
    {
        if (IsBusy) { _refreshPending = true; return; }
        _ = LoadSessionsAsync(keepOperationResult: true);
    }

    private bool _refreshPending;

    private TaskCompletionSource? _busyEnded;

    /// <summary>
    /// Waits until no load runs. A refresh can start while a delete confirm is open, and the user can
    /// accept the confirm before it ends. The refresh read its list before the delete, so it would show
    /// the deleted row again.
    /// </summary>
    private async Task WaitForRunningLoadAsync()
    {
        // A loop: a refresh that waited for the end of another operation starts at that end.
        while (IsBusy)
        {
            _busyEnded ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await _busyEnded.Task;
        }
    }

    partial void OnIsBusyChanged(bool value)
    {
        IsBusyBarMoving = value;
        if (!value)
        {
            BusyMessage = string.Empty;
            CanCancelBusy = false;
            _busyCancellation = null;
            _busyEnded?.SetResult();
            _busyEnded = null;
        }

        if (value || !_refreshPending) { return; }
        _refreshPending = false;
        // The busy operation that just ended may be an export or a delete that has written its
        // result to the status line. Keep it: the user did not ask for this reload.
        _ = LoadSessionsAsync(keepOperationResult: true);
    }

    /// <summary>The status line a failed load shows. A later successful load clears exactly this
    /// text, and nothing else, when it must keep an operation result.</summary>
    private const string LoadFailedMessage = "Couldn't load logged sessions. Tap Refresh to retry.";

    /// <summary>
    /// The one load path. <see cref="Reload"/> (every visit and the Refresh tap) and
    /// <see cref="RefreshSessions"/> (a committed recording) both read the list here.
    /// </summary>
    /// <param name="keepOperationResult">
    /// True for the automatic refresh after a commit (review of PR #609). A commit can land while
    /// an export or a delete holds <see cref="IsBusy"/>; the queued refresh then runs just after
    /// that operation writes its result ("Exported 1 session to …", "Couldn't delete that session…").
    /// Clearing the status line on success would erase that result before the user could read
    /// it. So this load clears only a previous load error. A user Reload still clears the line.
    /// </param>
    private async Task LoadSessionsAsync(bool keepOperationResult = false)
    {
        if (IsBusy) { return; }
        IsBusy = true;
        try
        {
            // Hydrate straight from the DB, OFF the UI thread. Use the snapshot, which deletes
            // nothing (not LoadPersistedLoggingSessions): this pane re-reads on every Storage
            // visit, and LoadPersistedLoggingSessions PURGES empty-session rows as a side effect —
            // which would race the SD-card importer and delete its in-flight (0-sample)
            // session. GetLoggingSessionsSnapshot only reads, apart from the sample count of a
            // session whose writer has ended (#1181), so a refresh can't destroy it.
            // It returns a fresh list without touching the shared singleton collection, and
            // the EF Core query runs on a background thread so opening Storage never blocks.
            var loaded = await Task.Run(_loadSnapshot);
            // Marshal the ObservableCollection mutation onto the UI thread explicitly:
            // the await above does not guarantee resuming on the UI thread (e.g. the
            // fire-and-forget ctor path may have no captured context), and Sessions is
            // bound to the UI.
            await _invokeOnUiAsync(() =>
            {
                // Newest first, as on the desktop (#836, #1225): the snapshot comes in ID order.
                LoggingSessionListViewModel.ShowNewestFirst(Sessions, KeepUnchanged(Sessions, loaded));
                RecordingMode = _readRecordingMode();
            });
            LoadFailedFlag = false;
            // Clear any prior load error on success — otherwise a successful retry against an
            // EMPTY db would show the definitive "NO LOGGED SESSIONS" empty state AND the stale
            // "Couldn't load…" error at the same time. An automatic refresh clears only that
            // error and keeps an export or delete result (see keepOperationResult).
            if (!keepOperationResult || StatusMessage == LoadFailedMessage)
            {
                StatusMessage = string.Empty;
            }
        }
        catch (Exception ex)
        {
            // Surface the failure: an empty Sessions list here means the load FAILED, not
            // that there are genuinely no sessions — so flag it and show an error + Retry
            // instead of the definitive "NO LOGGED SESSIONS" empty state.
            _appLogger.Error(ex, "Mobile: failed to load logged sessions");
            LoadFailedFlag = true;
            StatusMessage = LoadFailedMessage;
        }
        finally
        {
            Loaded = true;
            IsBusy = false;
            OnPropertyChanged(nameof(HasSessions));
            OnPropertyChanged(nameof(HasNoSessions));
        }
    }

    /// <summary>
    /// <paramref name="loaded"/>, with the listed object in place of each session that did not change.
    /// Each visit reads the list again, and a new object is a new row: with 100 recordings the phone
    /// built all rows again for more than a second (#1409).
    /// </summary>
    private static IEnumerable<LoggingSession> KeepUnchanged(
        IEnumerable<LoggingSession> listed, IReadOnlyList<LoggingSession> loaded)
    {
        var listedByRecording = new Dictionary<Guid, LoggingSession>();
        foreach (var session in listed)
        {
            if (session.RecordingId is { } id) { listedByRecording.TryAdd(id, session); }
        }

        return loaded.Select(session =>
            session.RecordingId is { } id && listedByRecording.TryGetValue(id, out var row) && IsUnchanged(row, session)
                ? row
                : session);
    }

    /// <summary>
    /// Whether two objects for the same recording hold the same data. All of it, not only what a row
    /// shows: the viewer, the export and the delete get the row's object too. A new property of
    /// either type belongs here (<c>MobileSessionListRefreshTests</c> fails without it).
    /// </summary>
    private static bool IsUnchanged(LoggingSession listed, LoggingSession loaded) =>
        listed.ID == loaded.ID
        && listed.RecordingId == loaded.RecordingId
        && listed.SessionStart == loaded.SessionStart
        && listed.Name == loaded.Name
        && listed.SampleCount == loaded.SampleCount
        && listed.Duration == loaded.Duration
        && listed.Status == loaded.Status
        && listed.IsRecording == loaded.IsRecording
        && listed.AnalogValuesAreRawCounts == loaded.AnalogValuesAreRawCounts
        && listed.GapCount == loaded.GapCount
        && listed.MissingSeconds == loaded.MissingSeconds
        && listed.Marks == loaded.Marks
        && listed.TestEndedEarly == loaded.TestEndedEarly
        && listed.SourceLogPath == loaded.SourceLogPath
        && listed.PartialSourceLogPath == loaded.PartialSourceLogPath
        && listed.SourceLogBytes == loaded.SourceLogBytes
        && listed.SourceDeviceSerial == loaded.SourceDeviceSerial
        && listed.UtcOffsetMinutes == loaded.UtcOffsetMinutes
        && listed.PreviousFirstSampleId == loaded.PreviousFirstSampleId
        && listed.PreviousLastSampleId == loaded.PreviousLastSampleId
        && DevicesOf(listed).SequenceEqual(DevicesOf(loaded));

    private static IEnumerable<(string, string, int, string?, string?)> DevicesOf(LoggingSession session) =>
        session.DeviceMetadata
            .OrderBy(device => device.DeviceSerialNo, StringComparer.Ordinal)
            .Select(device => (device.DeviceSerialNo, device.DeviceName, device.SamplingFrequencyHz, device.DeviceLabel, device.Channels));

    [RelayCommand]
    private Task ExportSession(LoggingSession? session) => ExportSessionsAsync(session);

    [RelayCommand]
    private Task ExportAll() => ExportSessionsAsync(null);

    /// <summary>The status line after a one-session export into a picked file (#943).</summary>
    internal static string SingleExportStatus(StorageExportWriter.ReplaceOutcome outcome, string fileName)
    {
        fileName = ShownName(fileName);
        return outcome switch
        {
            StorageExportWriter.ReplaceOutcome.Written => $"Exported 1 session to {fileName}.",
            StorageExportWriter.ReplaceOutcome.EarlierContentLost =>
                $"Couldn't export to {fileName}, and its earlier content could not be put back. {ExportRetryHint}",
            _ => $"Couldn't export to {fileName}. Nothing was saved. {ExportRetryHint}",
        };
    }

    /// <summary>Exports a single session to a user-picked file, or every session to a
    /// user-picked folder (one file per session), as the type that the user chooses. Non-destructive; failures
    /// are logged and surfaced on the status line, never thrown.</summary>
    private async Task ExportSessionsAsync(LoggingSession? single)
    {
        // Guard re-entrancy: no overlapping export/reload, and no second picker while one
        // is open. IsBusy is held for the WHOLE operation (picker + write).
        if (IsBusy) { return; }
        if (single is not null ? SaveFileResolver is null : SaveFolderResolver is null) { return; }

        var toExport = single is not null ? new[] { single } : Sessions.ToArray();
        if (toExport.Length == 0) { return; }

        if (toExport.Any(SessionSaveState.IsStillSaving))
        {
            StatusMessage = single is not null
                ? "Wait for this session to finish saving before exporting it."
                : "Wait for the stopped session to finish saving before exporting all sessions.";
            return;
        }

        // A recording or an import can start while the question is open.
        if (await ChooseFileTypeAsync(single is not null ? "EXPORT AS" : "EXPORT ALL AS") is not { } type || IsBusy) { return; }

        IsBusy = true;
        BusyMessage = "Exporting…";
        try
        {
            StatusMessage = string.Empty;
            await (single is not null ? ExportToFileAsync(single, type) : ExportToFolderAsync(toExport, type));
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Mobile: session export failed");
            StatusMessage = $"Export failed. {ExportRetryHint}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Exports one session into one picked file.</summary>
    private async Task ExportToFileAsync(LoggingSession session, ExportFileType type)
    {
        using var file = await PickAsync(() => type == ExportFileType.Csv
            ? SaveFileResolver!(SuggestedSaveName(session.Name, session.ID))
            : SaveTypeResolver!(ExportFileNamer.SafeName(session.Name, session.ID, type.Extension), type), "file");
        if (file is null) { return; }

        using var awake = KeepAwake.Hold();
        var cancellationToken = AllowCancel();
        var exportOne = ExportWithOneExporter(type, totalSessions: 1, cancellationToken);
        var outcome = await new StorageExportWriter(_appLogger).WriteAsync(file,
            staging => exportOne(session, 0, staging), cancellationToken);
        // A listed session always has samples, so NotWritten here means the export
        // FAILED (unwritable destination, disk full) — not that it was "empty". The
        // picked file is then as it was, earlier content included (#943).
        StatusMessage = outcome == StorageExportWriter.ReplaceOutcome.NotWritten && cancellationToken.IsCancellationRequested
            ? ExportCancelled
            : SingleExportStatus(outcome, file.Name);
    }

    /// <summary>
    /// Exports each session into a file of its own in a picked folder. A completed export REPLACES its
    /// destination, so with one name for all of them only the last session would be left.
    /// </summary>
    private async Task ExportToFolderAsync(LoggingSession[] sessions, ExportFileType type)
    {
        using var folder = await PickAsync(() => SaveFolderResolver!(), "folder");
        if (folder is null) { return; }

        using var awake = KeepAwake.Hold();
        var cancellationToken = AllowCancel();
        var exportOne = ExportWithOneExporter(type, sessions.Length, cancellationToken);
        var writer = new StorageExportWriter(_appLogger);
        // Disambiguate duplicate / sanitization-colliding names so two sessions never
        // target the same file. Shared with the desktop Export dialog, which has to
        // make the same promise.
        var namer = new ExportFileNamer();
        var written = new List<string>();
        for (var i = 0; i < sessions.Length && !cancellationToken.IsCancellationRequested; i++)
        {
            var session = sessions[i];
            var index = i;
            var name = await writer.WriteNewAsync(folder, namer.NextName(session.Name, session.ID, extension: type.Extension) + "." + type.Extension,
                staging => exportOne(session, index, staging), cancellationToken);
            if (name is not null) { written.Add(name); }
        }

        // Off the UI thread for a content:// folder, and never throws (#1234, review of PR #1243).
        var folderName = await FolderDisplayName.OfAsync(folder.Path, () => folder.Name);
        StatusMessage = ExportAllStatus(written, sessions.Length, folderName, cancellationToken.IsCancellationRequested);
    }

    /// <summary>
    /// What the user picked. Null after a cancel, and after a picker that failed, which the status line then says.
    /// </summary>
    private async Task<T?> PickAsync<T>(Func<Task<T?>> pick, string what) where T : class
    {
        try
        {
            return await pick();
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, $"Mobile: export {what} picker failed");
            StatusMessage = $"Couldn't open the {what} picker. Nothing was exported. Try again.";
            return null;
        }
    }

    /// <summary>
    /// Exports a session, given with its index, into a staging file. One exporter for the WHOLE operation: its
    /// ctor reads DaqifiSettings.CsvDelimiter, so a change in Settings during an "Export all" can't make a
    /// folder of CSVs with mixed delimiters.
    /// </summary>
    private Func<LoggingSession, int, string, bool> ExportWithOneExporter(ExportFileType type, int totalSessions, CancellationToken cancellationToken)
    {
        if (type.Create is { } create)
        {
            var research = NewResearchExporter();
            var all = BusyProgress("Exporting…", cancellationToken);
            return (session, index, staging) => WriteResearchFile(research, create, session, staging,
                new PartOfProgress(all, index, totalSessions), cancellationToken);
        }

        var exporter = NewExporter();
        var progress = BusyProgress("Exporting…", cancellationToken);
        return (session, index, staging) =>
            ExportOne(exporter, session, staging, index, totalSessions, progress, cancellationToken);
    }

    /// <summary>The type of file for an export or a share, or null when the user cancels.</summary>
    private Task<ExportFileType?> ChooseFileTypeAsync(string title) =>
        FileTypeResolver?.Invoke(title) ?? Task.FromResult<ExportFileType?>(ExportFileType.Csv);

    /// <summary>Writes all samples of a session for an analysis program. Not on the UI thread: it waits for the file.</summary>
    private static bool WriteResearchFile(ResearchExporter exporter, Func<Stream, ResearchRecording, IResearchFile> create,
        LoggingSession session, string path, IProgress<int> progress, CancellationToken cancellationToken) =>
        exporter.ExportAsync(create, session, path, averageWindow: null, replaceExisting: true, progress, cancellationToken).GetAwaiter().GetResult();

    /// <summary>The progress of one session as a part of the progress of all.</summary>
    private sealed class PartOfProgress(IProgress<int> all, int index, int total) : IProgress<int>
    {
        public void Report(int value) => all.Report((index * 100 + value) / total);
    }

    // ---- Share (#1019): one session to the system share sheet ----

    [RelayCommand]
    private Task ShareSession(LoggingSession? session) => ShareSessionAsync(session);

    /// <summary>Opens the session as a workbook in Excel, Google Sheets or another app of the phone.</summary>
    [RelayCommand]
    private Task OpenInSpreadsheet(LoggingSession? session) => ShareSessionAsync(session, asWorkbook: true);

    /// <summary>Shares the session the viewer shows, from the viewer's header.</summary>
    [RelayCommand]
    private Task ShareViewedSession() =>
        ShareSessionAsync(Sessions.FirstOrDefault(s => s.ID == _viewedSessionId));

    /// <summary>
    /// Writes the session into the share folder, as the type of file that the user chooses, with the same exporter and
    /// options as Export, and opens the system share sheet with it. With <paramref name="asWorkbook"/> it is an Excel workbook, and
    /// where the phone can open a file in another app, the user chooses between that, a save and the share sheet. Failures are logged and shown on the status line,
    /// never thrown.
    /// </summary>
    private async Task ShareSessionAsync(LoggingSession? session, bool asWorkbook = false)
    {
        if (session is null || IsBusy || Sharer is not { } sharer) { return; }

        if (SessionSaveState.IsStillSaving(session))
        {
            ReportShareFailure("Wait for this session to finish saving before sharing it.");
            return;
        }

        // Read before the question and the export: the popover must point at the Share button.
        var anchor = ShareAnchorResolver?.Invoke();
        var type = asWorkbook ? ExportFileType.Workbook : await ChooseFileTypeAsync("SHARE AS");
        if (type is null || IsBusy) { return; }

        IsSharing = true;
        IsBusy = true;
        BusyMessage = asWorkbook ? PreparingSpreadsheet : PreparingToShare;
        var cancellationToken = AllowCancel();
        try
        {
            StatusMessage = string.Empty;
            ViewerNotice = string.Empty;
            var (path, average, isStorageFull) = await PrepareShareAsync(sharer, session, type, cancellationToken);

            if (cancellationToken.IsCancellationRequested)
            {
                // A tap on Cancel after the last row: the file is complete, but the user does not want it.
                if (path is not null) { DeleteShareFolder(Path.GetDirectoryName(path)!); }
                // Only on the status line: the viewer's own notice is for a failure.
                StatusMessage = ShareCancelled;
                return;
            }

            // The sheet is next, and it has its own way to close.
            CanCancelBusy = false;
            if (path is null)
            {
                // Not "use Export": that needs the same space twice.
                ReportShareFailure(isStorageFull
                    ? "There isn't enough free storage for this file, so nothing was shared. Free some storage, and try again."
                    : asWorkbook
                    ? "Couldn't make the spreadsheet. Try again, or use Export."
                    : "Couldn't prepare the session to share. Nothing was shared. Try again, or use Export.");
                return;
            }

            await HandOverAsync(sharer, path, average, type, anchor);
        }
        finally
        {
            IsBusy = false;
            IsSharing = false;
        }
    }

    /// <summary>
    /// Writes the file to share. The path is null when there is no file: after a failure, which is logged, and
    /// after a cancel. Each row of the file is the average of <c>Average</c> samples.
    /// </summary>
    private async Task<(string? Path, int Average, bool IsStorageFull)> PrepareShareAsync(
        IFileSharer sharer, LoggingSession session, ExportFileType type, CancellationToken cancellationToken)
    {
        var asWorkbook = type == ExportFileType.Workbook;
        try
        {
            using var awake = KeepAwake.Hold(); // Not during the share sheet.
            var progress = BusyProgress(asWorkbook ? PreparingSpreadsheet : PreparingToShare, cancellationToken);
            var directory = sharer.ShareDirectory; // In here, because the platform can fail to give it.
            if (asWorkbook)
            {
                var workbookExporter = NewWorkbookExporter();
                var (path, average) = await Task.Run(() => WriteWorkbookToShareAsync(workbookExporter, directory, session, progress, _appLogger, cancellationToken));
                return (path, average, false);
            }

            if (type.Create is { } create)
            {
                var research = NewResearchExporter();
                return (await Task.Run(() => WriteShareFile(type, directory, session, _appLogger,
                    path => WriteResearchFile(research, create, session, path, progress, cancellationToken))), 1, false);
            }

            var exporter = NewExporter();
            return (await Task.Run(() => WriteShareFile(exporter, directory, session, progress, _appLogger, cancellationToken)), 1, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (null, 1, false);
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Mobile: could not write the session to share");
            // With little storage left, Android empties the folder while the app writes the file there.
            return (null, 1, DestinationFailureClassifier.IsDiskFull(ex) || ex is FileNotFoundException or DirectoryNotFoundException);
        }
    }

    /// <summary>Opens the share sheet with the finished file, or first the choice of what to do with a workbook.</summary>
    private async Task HandOverAsync(IFileSharer sharer, string path, int average, ExportFileType type, Rect? anchor)
    {
        var asWorkbook = type == ExportFileType.Workbook;
        try
        {
            var note = average > 1
                ? $"This recording is too long for a spreadsheet, so each row is the average of {average} samples. Export has all of them."
                : string.Empty;
            if (asWorkbook && sharer.CanOpen)
            {
                SpreadsheetChoice.Show(Path.GetFileName(path), note,
                    open: () => OpenWorkbook(sharer, path),
                    save: () => SaveWorkbookAsync(path),
                    share: () => ShareWorkbookAsync(sharer, path),
                    discard: () => DeleteShareFolder(Path.GetDirectoryName(path)!));
                return;
            }

            FileSharer.BeginLifetime(path);
            await sharer.ShareAsync(path, MimeType(type), anchor);
            StatusMessage = note;
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Mobile: could not open the share sheet");
            ReportShareFailure(asWorkbook
                ? "Couldn't open the spreadsheet. Try again, or use Export."
                : "Couldn't open the share sheet. Try again, or use Export.");
        }
    }

    private bool OpenWorkbook(IFileSharer sharer, string path)
    {
        try
        {
            FileSharer.BeginLifetime(path);
            return sharer.Open(path, WorkbookMimeType);
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Mobile: could not open the spreadsheet");
            return false;
        }
    }

    private async Task ShareWorkbookAsync(IFileSharer sharer, string path)
    {
        try
        {
            FileSharer.BeginLifetime(path);
            await sharer.ShareAsync(path, WorkbookMimeType, ShareAnchorResolver?.Invoke());
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Mobile: could not open the share sheet");
            StatusMessage = "Couldn't open the share sheet. Try again, or use Export.";
        }
    }

    /// <summary>Copies a finished workbook to a place that the user picks. After a cancel the choice shows again.</summary>
    private async Task SaveWorkbookAsync(string path)
    {
        if (IsBusy || SaveTypeResolver is not { } pick) { return; }

        IsBusy = true;
        BusyMessage = "Saving…";
        var saved = false;
        try
        {
            using var file = await pick(Path.GetFileNameWithoutExtension(path), ExportFileType.Workbook);
            if (file is null) { return; }

            using var awake = KeepAwake.Hold();
            var cancellationToken = AllowCancel();
            var outcome = await new StorageExportWriter(_appLogger).WriteAsync(file,
                staging => { File.Copy(path, staging, overwrite: true); return true; }, cancellationToken);
            saved = outcome == StorageExportWriter.ReplaceOutcome.Written;
            StatusMessage = saved || !cancellationToken.IsCancellationRequested ? SingleExportStatus(outcome, file.Name) : ExportCancelled;
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Mobile: could not save the spreadsheet");
            StatusMessage = "Couldn't save the spreadsheet. Try again.";
        }
        finally
        {
            IsBusy = false;
            // Not over a message: that would hide what happened.
            if (saved) { SpreadsheetChoice.Discard(); }
            else if (StatusMessage.Length == 0) { SpreadsheetChoice.ShowAgain(); }
        }
    }

    /// <summary>Shows a share failure on the status line, and in the viewer when it is open.</summary>
    private void ReportShareFailure(string message)
    {
        StatusMessage = message;
        if (IsViewerOpen) { ViewerNotice = message; }
    }

    private const string PreparingToShare = "Preparing to share…";
    private const string PreparingSpreadsheet = "Preparing the spreadsheet…";

    /// <summary>
    /// Writes one session's CSV for the share sheet into a new folder of its own under
    /// <paramref name="shareRoot"/>, after it deletes the shares that have expired
    /// (<see cref="FileSharer.DeleteExpiredShares"/>). The file name is the session's safe file name,
    /// so the receiving app shows the name Export suggests.
    /// </summary>
    /// <remarks>
    /// A folder per share, because the sheet returns before the receiving app reads the file. Two
    /// sessions can have the same safe name ("Bench:1" and "Bench_1"), and a later share must not
    /// replace or delete a file that an earlier receiver has not read yet (review of PR #1031).
    /// </remarks>
    /// <returns>The CSV's path, or null when the export wrote nothing.</returns>
    /// <exception cref="OperationCanceledException">The user cancelled. The folder is removed.</exception>
    internal static string? WriteShareFile(OptimizedLoggingSessionExporter exporter, string shareRoot,
        LoggingSession session, IProgress<int> progress, IAppLogger logger, CancellationToken cancellationToken) =>
        WriteShareFile(ExportFileType.Csv, shareRoot, session, logger,
            path => exporter.ExportLoggingSession(
                session, path, exportRelativeTime: false, progress, cancellationToken, sessionIndex: 0, totalSessions: 1));

    /// <summary>As the other one, for any type of file. <paramref name="write"/> gets the path, and says whether it wrote.</summary>
    private static string? WriteShareFile(ExportFileType type, string shareRoot, LoggingSession session, IAppLogger logger, Func<string, bool> write)
    {
        var path = NewSharePath(shareRoot, session, type.Extension, logger);
        var directory = Path.GetDirectoryName(path)!;
        var written = false;
        try
        {
            written = write(path);
            return written ? path : null;
        }
        finally
        {
            // Nothing to share: do not leave an empty folder until it expires.
            if (!written) { DeleteShareFolder(directory); }
        }
    }

    /// <summary>
    /// As <see cref="WriteShareFile"/>, for a workbook. The phone has no choice of an average, so a recording that is
    /// too long for a workbook gets the smallest average that fits, and the caller says so.
    /// </summary>
    private static async Task<(string? Path, int Average)> WriteWorkbookToShareAsync(WorkbookExporter exporter, string shareRoot,
        LoggingSession session, IProgress<int> progress, IAppLogger logger, CancellationToken cancellationToken)
    {
        var path = NewSharePath(shareRoot, session, ExportFileType.Workbook.Extension, logger);
        var written = false;
        var average = 1;
        try
        {
            try
            {
                written = await exporter.ExportAsync(session, path, averageWindow: null, replaceExisting: true, progress, cancellationToken);
            }
            catch (WorkbookTooLongException tooLong)
            {
                average = tooLong.AverageWindow;
                written = await exporter.ExportAsync(session, path, average, replaceExisting: true, progress, cancellationToken);
            }

            return (written ? path : null, average);
        }
        finally
        {
            if (!written) { DeleteShareFolder(Path.GetDirectoryName(path)!); }
        }
    }

    /// <summary>A path in a new folder of its own, after the shares that have expired are deleted.</summary>
    private static string NewSharePath(string shareRoot, LoggingSession session, string extension, IAppLogger logger)
    {
        if (!FileSharer.DeleteExpiredShares(shareRoot, DateTime.UtcNow))
        {
            logger.Warning($"Mobile share: could not delete every expired share in {shareRoot}");
        }

        var directory = Path.Combine(shareRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, ExportFileNamer.SafeName(session.Name, session.ID, extension) + "." + extension);
    }

    internal const string WorkbookMimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    /// <summary>For the system. It knows no apps for the files of analysis programs, so those are only "a file", which
    /// every app for mail or storage takes.</summary>
    internal static string MimeType(ExportFileType type) =>
        type == ExportFileType.Csv ? "text/csv" : type == ExportFileType.Workbook ? WorkbookMimeType : "application/octet-stream";

    private static void DeleteShareFolder(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the expiry deletes it */ }
    }

    /// <summary>
    /// Shows an export's percentage in the busy overlay, in the text and in the bar, so a long export
    /// of a large session shows that it moves. Made on the UI thread, so its reports come back to the
    /// UI thread. A late report, after Cancel or after the operation ends, changes nothing, also when
    /// the next operation runs by then.
    /// </summary>
    internal IProgress<int> BusyProgress(string action, CancellationToken cancellationToken) =>
        new Progress<int>(percent =>
        {
            if (cancellationToken.IsCancellationRequested || _busyCancellation?.Token != cancellationToken) { return; }

            BusyMessage = $"{action} {percent}%";
            BusyPercent = percent;
            IsBusyBarMoving = false;
        });

    // ---- Session viewer (#7 phase-2): tap a session → plot its logged data ----

    /// <summary>Opens the viewer overlay for a session and loads its samples into an OxyPlot model
    /// off the UI thread (reusing the desktop <see cref="SessionDataRepository"/> +
    /// <see cref="PlotModelFactory"/>). Small sessions plot their full initial batch; large ones use
    /// the full-range downsampled load (~3000 pts/channel) so the phone never materializes millions
    /// of rows. Failures and empty sessions surface on the viewer status line, never thrown.</summary>
    // Monotonic token: each ViewSession/CloseViewer bumps it so an off-thread load can tell whether
    // it is still the current one. Supersedes a stale load (so it can't clobber a newer viewer) AND,
    // with CloseViewer resetting IsViewerLoading, prevents a close-then-tap-new-session from being
    // silently dropped by a re-entry guard the old in-flight load hadn't released yet.
    private int _viewToken;

    // Cancels the previous viewer load when a newer ViewSession/CloseViewer supersedes it, so
    // AllowConcurrentExecutions can't let rapid tapping pile up unbounded concurrent loads. Written
    // only on the UI thread (command handlers); never Disposed (see the ViewSession finally) so that
    // a concurrent Cancel() can never hit a disposed source.
    private CancellationTokenSource? _viewCts;

    // The ID of the session the viewer shows, so a delete of that session can close it (#998).
    private int? _viewedSessionId;

    // AllowConcurrentExecutions: without it, the generated AsyncRelayCommand reports CanExecute=false
    // while a load's ExecutionTask is in flight, disabling EVERY row's View button — so a
    // close-then-tap-new-session tap during a slow (>100k-sample) load was still silently dropped
    // until the stale load finished. The _viewToken makes concurrent loads safe (newest wins, stale
    // result dropped), so allow them and keep the buttons responsive.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ViewSession(LoggingSession? session)
    {
        if (session is null) { return; }
        var token = ++_viewToken;   // newest wins; supersedes any in-flight load

        // Bound concurrency: cancel the previous (superseded) load so rapid tapping can't pile up
        // unbounded concurrent DB reads + plot builds, then adopt a fresh source for this load.
        _viewCts?.Cancel();
        var cts = _viewCts = new CancellationTokenSource();

        // Open immediately with a loading state; the DB read + plot build run off-thread below.
        _viewedSessionId = session.ID;
        ViewerTitle = session.Name;
        ViewerRate = session.FrequencyDisplay;
        CloseComparison();
        ViewerChannels.Clear();
        CloseLab();
        SessionPlotModel = null;
        ViewerStatus = "Loading…";
        ViewerNotice = string.Empty;
        IsViewerOpen = true;
        IsViewerLoading = true;
        IsViewerRefining = false;
        try
        {
            var repo = Repo();
            if (repo is null)
            {
                ViewerStatus = "Logged data isn't available in this app.";
                return;
            }

            var built = await Task.Run(() => BuildSessionPlot(repo, session, cts.Token), cts.Token);
            // The comparison can add lines to the model once it shows, so take these before.
            List<ChannelLineSeries> lines = built is null ? [] : [.. built.Value.model.Series.OfType<ChannelLineSeries>()];
            // Marshal the plot-model + legend assignment onto the UI thread: SessionPlotModel is
            // bound to the PlotView and ViewerChannels to the legend, and the await may not resume
            // on the UI thread.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // A newer ViewSession or a CloseViewer ran while this load was off-thread — its token
                // bump means this result is stale, so drop it rather than clobber the newer state.
                if (token != _viewToken) { return; }

                if (built is null)
                {
                    ViewerStatus = "This session has no data to plot.";
                    return;
                }

                foreach (var channel in built.Value.channels) { ViewerChannels.Add(channel); }
                SessionPlotModel = built.Value.model;
                OpenForComparison(session, built.Value.model, isExact: built.Value.sampledFrom is null);
                ShowInLab(session, built.Value.firstTime, built.Value.channels);
                ViewerStatus = string.Empty;
                IsViewerLoading = false;
                IsViewerRefining = built.Value.sampledFrom is not null;
            });

            if (built?.sampledFrom is { } firstTime)
            {
                var model = built.Value.model;
                var every = await Task.Run(() => ReadEverySample(repo, session, firstTime, model, lines, cts.Token), cts.Token);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token != _viewToken) { return; }

                    if (every is not null)
                    {
                        ShowEverySample(every);
                        return;
                    }

                    CloseComparison();
                    ViewerChannels.Clear();
                    CloseLab();
                    SessionPlotModel = null;
                    ViewerStatus = SessionGone;
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer view/close (its cancellation) — the newer load owns the UI now.
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Mobile: failed to load session plot");
            // Marshalled: the post-await catch may run off the UI thread, and ViewerStatus is UI-bound.
            OnUi(() =>
            {
                if (token != _viewToken) { return; }

                if (SessionPlotModel is null) { ViewerStatus = "Couldn't load this session's data. Close it and open it again."; }
                else { ViewerNotice = NotEverySampleRead; }
            });
        }
        finally
        {
            // Deliberately do NOT Dispose `cts`: we never use its WaitHandle or a timer, so there is no
            // unmanaged resource to release, and not disposing removes the Cancel()-vs-Dispose() race —
            // a concurrent CloseViewer/ViewSession only ever Cancel()s a live-or-superseded source (a
            // harmless no-op), never a disposed one. _viewCts holds the newest source until replaced,
            // and GC reclaims superseded ones. Only the UI-bound spinner needs the UI thread + the
            // current-load guard (a superseded load must not clear a newer load's "Loading…").
            OnUi(() => { if (token == _viewToken) { IsViewerLoading = false; IsViewerRefining = _viewerDetailCts is not null; } });
        }
    }

    /// <summary>The viewer's status when the recording was deleted while the viewer read its samples.</summary>
    internal const string SessionGone = "This session is no longer stored. Close it and tap Refresh.";

    /// <summary>The notice over a plot that shows only a part of the samples, after the read of all failed.</summary>
    internal const string NotEverySampleRead =
        "Not all samples could be read. Short pulses can be missing. Close the session and open it again.";

    /// <summary>
    /// The parts of the time range that the viewer draws, each as its lowest and its highest sample. Half
    /// of the desktop's number: that gives about as many points as the first picture has, so a pan or a
    /// pinch stays as fast, and it is still more parts than a phone's plot has pixels.
    /// </summary>
    private const int VIEWER_PARTS = SessionDataRepository.SAMPLED_POINTS_PER_CHANNEL / 2;

    /// <summary>
    /// Reads every sample of a session whose first picture holds only a part of them
    /// (<see cref="SessionDataRepository.LoadEnvelope"/>), so that a pulse of one sample shows too.
    /// Null when this recording is not stored any more. The zoom stays as it is.
    /// </summary>
    /// <param name="ofSession">The lines of <paramref name="model"/> that this recording has.</param>
    internal static EverySample? ReadEverySample(
        SessionDataRepository repo, LoggingSession session, DateTime firstTime, PlotModel model,
        IEnumerable<ChannelLineSeries> ofSession, CancellationToken ct)
    {
        var lines = ofSession.ToDictionary(line => ((string, string))line.Tag);
        var envelope = repo.LoadEnvelope(
            session, firstTime, lines.ToDictionary(line => line.Key, line => line.Value.IsDigital), VIEWER_PARTS, ct);
        if (envelope is null) { return null; }

        var drawn = lines.ToDictionary(line => line.Value, line => envelope.Gaps.Apply(line.Key, envelope.Points[line.Key]));
        return new(() =>
        {
            foreach (var (line, points) in drawn) { line.ItemsSource = points; }
            model.InvalidatePlot(true);
        }, envelope.Means);
    }

    /// <summary>What <see cref="ReadEverySample"/> gives: the change to the plot, for the UI thread, and the means of the parts.</summary>
    internal sealed record EverySample(Action Draw, Dictionary<(string, string), List<PartMean>> Means);

    /// <summary>The status line when the session that an SD import made is gone (#1214).</summary>
    internal const string ImportedSessionGone = "That imported session is no longer on this phone.";

    /// <summary>
    /// Opens the session that an SD import made (#1214), from the list as it is now. The import's
    /// notice can stay up while the user deletes that session and records a new one with the same
    /// ID, so the session is found by its ID and its recording, and a session that is gone opens
    /// nothing and says so. An export, a share or a delete that runs is waited for, as on the
    /// desktop, because the list cannot be read until it ends.
    /// </summary>
    /// <param name="imported">The session that the import made.</param>
    /// <param name="isShown">Whether the user is still on the page after the reload; if not, nothing opens.</param>
    internal async Task OpenImportedSessionAsync(LoggingSession imported, Func<bool>? isShown = null)
    {
        // The pivot to IN THIS APP has just started a reload; an open with no reload reads one.
        if (ReloadCommand.ExecutionTask is { IsCompleted: false } reload)
        {
            await reload;
        }
        else
        {
            while (IsBusy) { await WhenIdleAsync(); }
            await LoadSessionsAsync(keepOperationResult: true);
        }

        if (isShown?.Invoke() == false) { return; }

        if (FindListed(imported) is { } listed)
        {
            await ViewSessionCommand.ExecuteAsync(listed);
        }
        else
        {
            StatusMessage = ImportedSessionGone;
        }
    }

    /// <summary>
    /// Completes when <see cref="IsBusy"/> goes false. The caller looks again after the await: the
    /// next operation can start before it runs.
    /// </summary>
    private Task WhenIdleAsync()
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(IsBusy) && !IsBusy)
            {
                PropertyChanged -= OnChanged;
                idle.TrySetResult();
            }
        }

        PropertyChanged += OnChanged;
        if (!IsBusy)
        {
            PropertyChanged -= OnChanged;
            idle.TrySetResult();
        }

        return idle.Task;
    }

    /// <summary>The listed session that is the recording <paramref name="imported"/>, or null.</summary>
    internal LoggingSession? FindListed(LoggingSession imported) =>
        imported.RecordingId is { } id
            ? Sessions.FirstOrDefault(s => s.ID == imported.ID && s.RecordingId == id)
            : null;

    /// <summary>Runs a UI-bound state mutation on the UI thread — inline if already there, else
    /// marshalled. Used by the post-await catch/finally, whose continuation isn't guaranteed to
    /// resume on the UI thread (the success path already marshals via Dispatcher.InvokeAsync).</summary>
    private static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) { action(); }
        else { Dispatcher.UIThread.Post(action); }
    }

    /// <summary>
    /// The view tells whether the user can see it. When the user leaves the page, the viewer closes, which
    /// stops its read of the samples (#1392): the read used one core for up to 18 s more on a Galaxy A16,
    /// next to a stream on Live Graph, and its result was lost. A question that the user cannot see closes too.
    /// </summary>
    internal void SetViewVisible(bool visible)
    {
        if (visible) { return; }

        ConfirmOverlay.Cancel();
        SpreadsheetChoice.Close();
        CloseViewer();
    }

    /// <summary>Closes the viewer overlay and releases the plot model + legend so a large session's
    /// points don't linger in memory after the viewer is dismissed.</summary>
    [RelayCommand]
    private void CloseViewer()
    {
        _viewToken++;             // supersede any in-flight load so its result is dropped
        _viewCts?.Cancel();       // and cancel it so it stops early instead of running to completion
        _viewedSessionId = null;
        IsViewerOpen = false;
        IsViewerRefining = false;
        IsViewerLoading = false;  // release the re-entry spinner so the next View tap isn't dropped
        CloseComparison();
        SessionPlotModel = null;
        CloseLab();
        ViewerChannels.Clear();
        ViewerStatus = string.Empty;
        ViewerNotice = string.Empty;
    }

    /// <summary>Builds a styled OxyPlot model (analog/digital/time axes, dark theme) with one line
    /// series per channel from a session's samples, plus the matching legend chips. Runs entirely on
    /// a background thread — the OxyPlot objects are unattached POCOs until assigned to the bound
    /// property. Returns null for a session that yields no plottable channel. <c>sampledFrom</c> is the time
    /// of X = 0 when the plot holds only a part of the samples (<see cref="ReadEverySample"/>), else null.
    /// <c>firstTime</c> is the time of X = 0, or null when all samples have one time.</summary>
    internal (PlotModel model, List<LoggedSeriesLegendItem> channels, DateTime? sampledFrom, DateTime? firstTime)? BuildSessionPlot(
        SessionDataRepository repo, LoggingSession session, CancellationToken ct)
    {
        var sessionId = session.ID;
        var initial = repo.LoadInitialSession(sessionId, drawsPartialBatch: false);
        ct.ThrowIfCancellationRequested();
        if (initial.IsEmpty) { return null; }

        var points = initial.Points;
        SessionDataRepository.SeekCoverage? coverage = null;
        DateTime? sampledFrom = null;
        var firstPlotted = initial.FirstTime;
        // The Phase-1 batch of a session past the cap covers only its start, and gives only the channels.
        // Plot the uniformly-sampled full-range view instead (Phase 2 on the desktop).
        if (!initial.ReadWholeSession)
        {
            // Skip the expensive multi-query full-range load if a newer view/close already superseded us.
            ct.ThrowIfCancellationRequested();
            var fullRange = repo.LoadFullRange(sessionId, initial.Points.Keys);
            points = fullRange.Points;
            coverage = fullRange.Coverage;
            sampledFrom = firstPlotted = fullRange.FirstTime;
        }

        ct.ThrowIfCancellationRequested();
        var frequencies = repo.LoadSessionDeviceFrequency(sessionId);
        var gaps = LoggedPlotGaps.Find(points, frequencies, coverage);
        var model = new PlotModelFactory().CreateMainPlotModel();
        PlotModelFactory.SetTrackerSampleRate(model, frequencies);
        var traces = RecordedTraces.Make(
            repo, session, initial.Channels, model,
            isDrawn: channel => points.TryGetValue((channel.DeviceSerialNo, channel.ChannelName), out var ofChannel) && ofChannel.Count > 0,
            namesOnlyDevice: false);
        foreach (var series in traces.Series)
        {
            var key = ((string, string))series.Tag;
            var line = points[key];
            if (sampledFrom is not null)
            {
                // A day at 1 kHz comes with 80,000 samples for each channel. The plot needed seconds to draw them, and the app
                // stood still. ReadEverySample gives it the same number of parts.
                line = [];
                MinMaxVisible.Reduce(
                    line, points[key], series is ChannelLineSeries { IsDigital: true }, double.NegativeInfinity, double.PositiveInfinity, VIEWER_PARTS);
            }

            series.ItemsSource = gaps.Apply(key, line);
            model.Series.Add(series);
        }

        PlotModelFactory.LabelAnalogAxis(model, session.AnalogValuesAreRawCounts, traces.AnalogUnits);
        PlotModelFactory.LayOutValueAxes(model);
        return model.Series.Count == 0 ? null : (model, traces.Legend, sampledFrom, firstPlotted);
    }

    // ---- Legend chips (#1137): show and hide channels, as the desktop legend does ----

    /// <summary>Shows or hides one channel's trace, as a click on a desktop legend chip does.</summary>
    [RelayCommand]
    private void ToggleViewerChannel(LoggedSeriesLegendItem? channel)
    {
        if (channel is null) { return; }
        channel.IsVisible = !channel.IsVisible;
        FitValueAxesToVisibleChannels();
    }

    /// <summary>
    /// Shows all channels when one or more are hidden, else hides all. With 16 channels, "Hide all"
    /// and then a tap on one chip shows that channel only.
    /// </summary>
    [RelayCommand]
    private void ToggleAllViewerChannels()
    {
        var show = ViewerAnyChannelHidden;
        foreach (var channel in ViewerChannels) { channel.IsVisible = show; }
        FitValueAxesToVisibleChannels();
    }

    /// <summary>
    /// Fits the value axes to the traces that show, so one channel fills the plot. OxyPlot sizes an
    /// axis from its visible series only, but a pinch or a pan on an axis keeps that axis's range
    /// until it is reset. The time axis keeps its zoom.
    /// </summary>
    private void FitValueAxesToVisibleChannels()
    {
        if (SessionPlotModel is { } model)
        {
            foreach (var axis in model.Axes.Where(axis => axis.IsVertical())) { axis.Reset(); }
            model.InvalidatePlot(true);
        }

        // A channel that is hidden has no change.
        Comparison.RefreshChanges();
        OnViewerChannelVisibilityChanged();
    }

    private void OnViewerChannelVisibilityChanged()
    {
        OnPropertyChanged(nameof(ViewerCanCompare));
        OnPropertyChanged(nameof(ViewerHasManyChannels));
        OnPropertyChanged(nameof(ViewerAnyChannelHidden));
        OnPropertyChanged(nameof(ViewerAllChannelsHidden));
        OnPropertyChanged(nameof(ViewerAllChannelsLabel));
    }

    // ---- Delete (#7 phase-2): per-session + delete-all, each behind a confirm ----

    /// <summary>Deletes one session after a destructive confirm. The DB delete is transactional and
    /// rethrows on failure (<see cref="SessionDataRepository.DeleteSession"/>), so the bound row is
    /// removed only on success — a failed delete keeps the row rather than hiding data that survived.</summary>
    [RelayCommand]
    private async Task DeleteSession(LoggingSession? session)
    {
        // Also bail if a confirm is already open, so a second destructive prompt can't be stacked
        // (e.g. via keyboard/switch-access reaching a delete button behind the scrim).
        if (session is null || IsBusy || ConfirmOverlay.IsOpen) { return; }

        // Refuse before the confirm, as DELETE ALL does: a "can't be undone" warning followed by a
        // refusal asked the user to accept a delete the app was never going to do (#1008).
        if (RefusedWhileLogging() || RefusedWhileImported(session)) { return; }

        var confirmed = await ConfirmOverlay.ShowAsync(
            "Delete session?",
            $"Delete “{session.Name}”? This permanently removes its logged data and can't be undone.",
            affirmativeLabel: "DELETE", isDestructive: true);
        if (!confirmed) { return; }

        await WaitForRunningLoadAsync();

        // Re-verify nothing writes the session before touching storage — it may have started while the
        // confirm was open, and a delete must not race an in-flight logging session's writes.
        if (RefusedWhileLogging() || RefusedWhileImported(session)) { return; }

        var repo = Repo();
        if (repo is null) { StatusMessage = "Delete isn't available in this app."; return; }

        IsBusy = true;
        BusyMessage = "Deleting…";
        try
        {
            await Task.Run(() => repo.DeleteSession(session));
            GiveSpaceBack(repo);
            RemoveListed(session.ID);
            StatusMessage = "Session deleted.";
            OnPropertyChanged(nameof(HasSessions));
            OnPropertyChanged(nameof(HasNoSessions));
        }
        catch (SessionReplacedException ex)
        {
            // Another writer deleted this recording, or stored a new one at its ID, while the confirm
            // was open (#680 review). Nothing was deleted; re-read the list when this delete ends.
            _appLogger.Warning(ex, "Mobile: a session changed before its delete, so nothing was deleted");
            StatusMessage = "That session changed outside this list, so nothing was deleted.";
            _refreshPending = true;
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Mobile: failed to delete session");
            StatusMessage = "Couldn't delete that session. Tap Refresh and try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Lets the background purge also make the database file smaller, when nothing writes (#1039). The
    /// delete does not wait for it.
    /// </summary>
    private void GiveSpaceBack(SessionDataRepository repo) =>
        _ = repo.WhenDeletedSamplesRemoved(
            new DeletedSamplePurge.IdleStore(_sessionStore, static () => WhyLoggingBlocksDeleteAll() is not null));

    /// <summary>Refuses a one-session delete while logging is active, saying why on the status line.</summary>
    private bool RefusedWhileLogging()
    {
        if (!LoggingManager.Instance.Active) { return false; }
        StatusMessage = "Stop logging before deleting a session.";
        return true;
    }

    /// <summary>
    /// Refuses a delete of the session that an SD card import writes now, saying why on the status
    /// line: the next batch of the import has no session to go to and fails. The list shows the
    /// session after its first batch, unlike the desktop. Another session can be deleted.
    /// </summary>
    private bool RefusedWhileImported(LoggingSession session)
    {
        if (session.Status != SessionStatus.Importing || !_sessionStore.IsImportRunning) { return false; }
        StatusMessage = "Wait for the import to finish before deleting this session.";
        return true;
    }

    /// <summary>
    /// Why a bulk delete must wait, or null: for logging, or for an SD card import, which writes a
    /// session that the list can have and would fill the emptied list again.
    /// </summary>
    private string? WhyDeleteAllMustWait() =>
        WhyLoggingBlocksDeleteAll()
        ?? (_sessionStore.IsImportRunning ? "Wait for the import to finish before deleting all sessions." : null);

    /// <summary>
    /// Why a bulk delete must wait for logging, or null. The stopped session's buffered samples and
    /// sample count are still written in the background for a moment after logging stops (#698).
    /// </summary>
    private static string? WhyLoggingBlocksDeleteAll()
    {
        if (LoggingManager.Instance.Active)
        {
            return "Stop logging before deleting all sessions.";
        }

        return LoggingManager.Instance.IsSavingSession
            ? "Wait for the stopped session to finish saving before deleting all sessions."
            : null;
    }

    /// <summary>Deletes every listed session after a destructive confirm, refusing while logging or an
    /// import is active (mirrors the desktop guard). Each delete is independent, so a single failure doesn't
    /// abort the rest; only the sessions that actually deleted are removed from the list, and the
    /// reported count is truthful.</summary>
    [RelayCommand]
    private async Task DeleteAll()
    {
        // Also bail if a confirm is already open, so overlapping destructive prompts can't stack.
        if (IsBusy || Sessions.Count == 0 || ConfirmOverlay.IsOpen) { return; }

        // Refuse while a logging session or an import is writing — a bulk delete must not race active writes.
        if (WhyDeleteAllMustWait() is { } wait)
        {
            StatusMessage = wait;
            return;
        }

        // Snapshot the session set BEFORE prompting so the confirmed count matches exactly what gets
        // deleted (the collection could change while the confirm is open).
        var toDelete = Sessions.ToArray();
        var total = toDelete.Length;
        var confirmed = await ConfirmOverlay.ShowAsync(
            "Delete all sessions?",
            $"Delete all {total} logged session{(total == 1 ? "" : "s")}? This permanently removes their data and can't be undone.",
            affirmativeLabel: "DELETE ALL", isDestructive: true);
        if (!confirmed) { return; }

        await WaitForRunningLoadAsync();

        // Re-verify logging didn't start (or stop and begin its save), and no import started, while the
        // confirm was open.
        if (WhyDeleteAllMustWait() is { } stillWait)
        {
            StatusMessage = stillWait;
            return;
        }

        var repo = Repo();
        if (repo is null) { StatusMessage = "Delete isn't available in this app."; return; }

        IsBusy = true;
        BusyMessage = "Deleting…";
        try
        {
            var deleted = await Task.Run(() =>
            {
                var succeeded = new List<LoggingSession>(toDelete.Length);
                foreach (var session in toDelete)
                {
                    try { repo.DeleteSession(session); succeeded.Add(session); }
                    catch (SessionReplacedException ex)
                    {
                        // Changed by another writer while the confirm was open (#680 review): nothing
                        // deleted, and the list is re-read when this delete ends.
                        _appLogger.Warning(ex, $"Mobile: session {session.ID} changed before delete-all, so it was kept");
                        _refreshPending = true;
                    }
                    catch (Exception ex) { _appLogger.Error(ex, $"Mobile: delete-all failed for session {session.ID}"); }
                }
                return succeeded;
            });

            GiveSpaceBack(repo);

            foreach (var session in deleted) { RemoveListed(session.ID); }
            OnPropertyChanged(nameof(HasSessions));
            OnPropertyChanged(nameof(HasNoSessions));

            StatusMessage = deleted.Count == total
                ? $"Deleted {total} session{(total == 1 ? "" : "s")}."
                : $"Deleted {deleted.Count} of {total}; some couldn't be removed. Tap Delete all to try again.";
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Mobile: delete-all failed");
            StatusMessage = "Delete all failed. Tap Refresh to see what is left, and try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Removes every listed row with <paramref name="sessionId"/>, after a delete removed every stored
    /// row with that ID. By ID, not by the object the delete was given (#680 review): a refresh
    /// (<see cref="RefreshSessions"/>) can put a fresh object for the same recording in the list
    /// while the confirm is open, and a session is equal only to itself.
    /// </summary>
    private void RemoveListed(int sessionId)
    {
        foreach (var listed in Sessions.Where(s => s.ID == sessionId).ToList()) { Sessions.Remove(listed); }

        // The viewer covers the list, so a touch cannot reach a row's delete while it is open, but
        // the keyboard or switch access can. A viewer of a deleted session must not stay open (#998).
        if (IsViewerOpen && _viewedSessionId == sessionId) { CloseViewer(); }
    }

    /// <summary>Lazily builds a <see cref="SessionDataRepository"/> over the mobile DI DbContext
    /// factory (the same one <c>App.InitializeMobile</c> registers and <see cref="Reload"/> reads
    /// through). Returns null if the data layer never initialized, so viewer/delete degrade to a
    /// status message instead of throwing.</summary>
    private SessionDataRepository? Repo()
    {
        if (_repository is not null) { return _repository; }

        var provider = Daqifi.Desktop.App.ServiceProvider;
        _factory = provider?.GetService<IDbContextFactory<LoggingContext>>();
        if (_factory is null) { return null; }

        _repository = new SessionDataRepository(_factory, _appLogger);
        return _repository;
    }

    /// <summary>Exports one session; returns true only if the export actually completed and
    /// the destination now holds this run's CSV — so the caller reports a truthful count and
    /// never claims "Exported…" for a failed export or clobbers a good prior file.</summary>
    /// <remarks>
    /// The staging this used to do for itself now lives in <see cref="OptimizedLoggingSessionExporter"/>
    /// (issue #236), where the desktop export gets it too: every export is written beside its
    /// destination and moved into place only once it has finished, so a failed or cancelled export
    /// leaves a good prior CSV untouched. All that is left to do here is believe the return value.
    /// The exporter is passed in (one per batch) so the CSV delimiter it captured at construction
    /// stays fixed across a whole "Export all" even if Settings is toggled.
    /// </remarks>
    /// <summary>The name the save picker suggests for a single-session export: the session's
    /// safe file name WITHOUT an extension. The picker adds <c>.csv</c> itself (the view sets
    /// <c>DefaultExtension</c> to <see cref="ExportFileNamer.CsvExtension"/>, and the Android
    /// picker appends it to this name), so adding it here as well gave <c>.csv.csv</c> (#587).</summary>
    internal static string SuggestedSaveName(string? sessionName, int sessionId) =>
        ExportFileNamer.SafeName(sessionName, sessionId);

    /// <summary>The status line after "Export all": names the folder, so the user knows where to look,
    /// and the file when there is exactly one. The count shows one time (#1234).</summary>
    /// <param name="folderName">The folder's display name, or null when there is none to show (an
    /// Android folder whose provider gives no name): the message then says "the folder you chose".</param>
    /// <param name="cancelled">The user cancelled. The files written before that stay, as on the desktop.</param>
    internal static string ExportAllStatus(IReadOnlyList<string> written, int total, string? folderName, bool cancelled = false)
    {
        if (cancelled && written.Count == 0) { return ExportCancelled; }

        var folder = folderName is null ? "the folder you chose" : $"the folder {ShownName(folderName)}";
        if (written.Count == 0)
        {
            return $"Couldn't export to {folder}. Nothing was saved. {ExportRetryHint}";
        }

        var file = written.Count == 1 ? $" as {ShownName(written[0])}" : string.Empty;
        if (written.Count == total)
        {
            return $"Exported {total} {(total == 1 ? "session" : "sessions")} to {folder}{file}.";
        }

        return cancelled
            ? $"{ExportCancelled} {written.Count} of {total} sessions are in {folder}{file}."
            : $"Exported {written.Count} of {total} sessions to {folder}{file}. The others failed. {ExportRetryHint}";
    }

    /// <summary>The longest file or folder name a status message shows, in text elements.</summary>
    internal const int MaxShownNameLength = 40;

    /// <summary>
    /// A picked file or folder name, cut in the middle to <see cref="MaxShownNameLength"/> when it is
    /// longer. The status banner cannot scroll, and a 240-character name pushed the recovery text
    /// below a landscape phone screen (review of PR #1133). The start and the end (with the
    /// extension) stay, so the user can still find the file. Cut by text element, so an emoji or
    /// an accented letter is never split.
    /// </summary>
    internal static string ShownName(string name)
    {
        var info = new StringInfo(name);
        var length = info.LengthInTextElements;
        if (length <= MaxShownNameLength) { return name; }

        const int tail = 12;
        var head = MaxShownNameLength - tail - 1;
        return info.SubstringByTextElements(0, head) + "…" + info.SubstringByTextElements(length - tail, tail);
    }

    private static bool ExportOne(OptimizedLoggingSessionExporter exporter, LoggingSession session, string filepath,
        int sessionIndex, int totalSessions, IProgress<int> progress, CancellationToken cancellationToken) =>
        exporter.TryExportLoggingSession(
            session, filepath, exportRelativeTime: false,
            progress, cancellationToken,
            sessionIndex, totalSessions);

}
