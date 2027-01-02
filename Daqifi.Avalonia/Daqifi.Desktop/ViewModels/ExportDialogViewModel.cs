using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Research;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Daqifi.Desktop.ViewModels;

public partial class ExportDialogViewModel : ObservableObject, IDisposable
{
    #region Private Variables
    /// <summary>
    /// What a failure message calls the destination when the path is blank — this dialog's own
    /// name for the artefact it writes. See <see cref="DestinationFailureClassifier.Describe"/>.
    /// </summary>
    private const string EXPORT_FILE = "the export file";

    private readonly List<int> _sessionsIds;

    /// <summary>The sessions to export. For the tests.</summary>
    internal IReadOnlyList<int> SessionIds => _sessionsIds;
    private string _exportFilePath = string.Empty;

    /// <summary>
    /// Cancellation source for the in-flight export; null whenever no export is running.
    /// </summary>
    private CancellationTokenSource? _cts;

    // When true, <see cref="ExportFilePath"/> is a folder and every session is written into it as
    // its own "{session}.csv"; when false it is the one CSV file. True for the "Export All" dialog,
    // whose Browse is a folder picker, and for the UI-test export hook
    // (<see cref="ExportToDirectoryAsync"/>). It used to follow the session COUNT instead, so
    // "Export All" with exactly one logged session tried to write the CSV over the folder the user
    // had just picked, and failed.
    private bool _writesIntoFolder;

    /// <summary>
    /// Where this dialog remembers its choices, or null when it neither reads nor writes any. Set by
    /// <see cref="ApplyRememberedChoices"/>: the dialogs the app opens always have one, and a unit
    /// test has one only when it asks, so tests never share a file or export into a real folder.
    /// </summary>
    private ExportChoicesStore? _choicesStore;

    /// <summary>The last file the save panel returned; see <see cref="AcceptPickedFile"/>.</summary>
    private string? _replaceConfirmedPath;

    /// <summary>
    /// The folder a typed name without a full path goes into: the one the dialog suggested, or the
    /// one last chosen with Browse. A one-file export also moves it to the folder it exported to.
    /// Null when there was none.
    /// </summary>
    private string? _baseFolder;

    /// <summary>
    /// How many <c>"name (n).csv"</c> names the pre-filled path tries before it gives up and leaves
    /// the box empty. A folder that already holds this many exports of one session is not one to
    /// guess in.
    /// </summary>
    private const int MAX_FREE_NAME_ATTEMPTS = 1000;

    /// <summary>
    /// How a selected session's id becomes the display name its CSV is named after. Defaults to
    /// <see cref="LoggingManager"/>'s UI-bound session list — the same list the row the user
    /// selected came from, so the file matches what that row says even if it was renamed after the
    /// dialog opened. Replaced only by the multi-session test constructor; see its remarks.
    /// </summary>
    private readonly Func<int, string?> _sessionNameLookup = SessionNameFromLoggingManager;

    /// <summary>
    /// The smallest averaging window that can produce a row — every sample is its own average.
    /// Anything below it produces no rows and therefore no file (issue #312).
    /// </summary>
    private const int MINIMUM_AVERAGE_WINDOW = 1;

    [ObservableProperty]
    private bool _exportAllSelected = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAverageQuantityValid))]
    [NotifyCanExecuteChangedFor(nameof(ExportLoggingSessionsCommand))]
    private bool _exportAverageSelected;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfiguring))]
    private bool _isExporting;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfiguring))]
    private bool _isExportComplete;
    /// <summary>
    /// True from the click on Export until the exporter's first progress report for the session it
    /// exports, which it sends when the session is read and the first row is about to be written;
    /// true again when Export All starts its next session. The dialog then says "Preparing…" with a
    /// moving bar, not a percentage (#1248).
    /// </summary>
    [ObservableProperty]
    private bool _isPreparingExport;
    [ObservableProperty]
    private bool _exportSucceeded;
    [ObservableProperty]
    private string? _exportResultMessage;
    /// <summary>
    /// The averaging window AS THE USER TYPED IT, because that is what the box actually holds. It
    /// used to bind straight to an <c>int</c>, and an empty or non-numeric box could not update
    /// one — the binding conversion simply failed and the property kept its last good value, so the
    /// dialog showed a blank box, an enabled Export button and no complaint, and then exported
    /// averaged by a number that was no longer on screen.
    /// <para>Nullable because <c>TextBox.Text</c> is: an emptied box can hand the binding a null,
    /// and annotating this as non-null would only mean the next person to reach for
    /// <c>.Trim()</c> here gets a NullReferenceException instead of a compiler warning. Nothing
    /// dereferences it — <see cref="AverageWindow"/> parses it, and a null parses to 0 like any
    /// other unusable box.</para>
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAverageQuantityValid))]
    [NotifyCanExecuteChangedFor(nameof(ExportLoggingSessionsCommand))]
    private string? _averageQuantityText = "2";
    [ObservableProperty]
    private bool _exportRelativeTime;
    private int _exportProgress;
    #endregion

    #region Properties
    public string ExportFilePath
    {
        get => _exportFilePath;
        set
        {
            _exportFilePath = value ?? string.Empty;
            ExportLocationError = ExportFileNamer.DestinationNameError(
                _writesIntoFolder ? ExportFileNamer.TypedFolder(_exportFilePath) : CompleteFilePath(_exportFilePath));
            OnPropertyChanged();
            OnPropertyChanged(nameof(ExportLocationError));
            // WPF CommandManager.InvalidateRequerySuggested() has no Avalonia analog;
            // toolkit commands re-query via NotifyCanExecuteChanged() above.
            ExportLoggingSessionsCommand.NotifyCanExecuteChanged();
        }
    }

    public string? ExportLocationError { get; private set; }

    public int ExportProgress
    {
        get => _exportProgress;
        set
        {
            _exportProgress = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// True while the dialog is showing its configuration form — i.e. not mid-export and not
    /// showing the completion result. Selects which of the dialog's three states is visible.
    /// </summary>
    public bool IsConfiguring => !IsExporting && !IsExportComplete;

    /// <summary>
    /// The window the averaged export will use: the number in the box, or <c>0</c> when the box does
    /// not hold one — empty, non-numeric, or larger than an <c>int</c>. Nothing downstream needs to
    /// tell those apart from a box holding <c>"0"</c>, because a window of 0 is already refused, so
    /// this collapses "no number" and "a useless number" into the one case both are.
    /// </summary>
    private int AverageWindow =>
        int.TryParse(AverageQuantityText, NumberStyles.Integer, CultureInfo.CurrentCulture, out var window)
            ? window
            : 0;

    /// <summary>
    /// False only while the dialog is set to average and the box cannot produce a single row.
    /// Disables Export and shows the reason under the box, so an export that could only do nothing is
    /// never started (issue #312) — the box is a bare <c>TextBox</c> with no minimum and no spinner,
    /// so clearing it and typing a digit passes through <c>0</c> on the way to <c>10</c>, and holds
    /// whatever else is typed in the meantime. Bound by <c>ExportDialog.axaml</c>, which since #327
    /// declares <c>x:DataType</c> and <c>x:CompileBindings="True"</c> — so renaming this member is an
    /// <c>AVLN2000</c> at build time rather than a silently blank warning line at run time. Which
    /// <i>attribute</i> the binding feeds is still nobody's business but the binding facts test's.
    /// </summary>
    public bool IsAverageQuantityValid => ExportAsPage || !ExportAverageSelected || AverageWindow >= MINIMUM_AVERAGE_WINDOW;
    #endregion

    #region Commands
    public ICommand BrowseCommand { get; private set; }
    #endregion

    #region Constructor

    private readonly IDbContextFactory<LoggingContext> _loggingContext;

    /// <summary>
    /// The zone each absolute time is written in; see <see cref="OptimizedLoggingSessionExporter.LocalZone"/>.
    /// Only a test sets it.
    /// </summary>
    internal TimeZoneInfo LocalZone { get; init; } = TimeZoneInfo.Local;

    /// <param name="sessionId">The one session to export.</param>
    /// <param name="openInSpreadsheet">
    /// True to export a workbook with all samples when the dialog opens, and then to open it (<see cref="OpenWhenDone"/>).
    /// </param>
    public ExportDialogViewModel(int sessionId, bool openInSpreadsheet = false)
    {
        _loggingContext = App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>();
        _sessionsIds = [sessionId];
        BrowseCommand = BrowseExportPathCommand;
        ApplyRememberedChoices(ExportChoicesStore.Default, DocumentsFolder());
        if (openInSpreadsheet) { PrepareToOpen(); }
    }

    public ExportDialogViewModel(IEnumerable<LoggingSession> sessions)
    {
        _loggingContext = App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>();
        _sessionsIds = sessions.Select(s => s.ID).ToList();
        _writesIntoFolder = true;
        BrowseCommand = BrowseExportDirectoryCommand;
        ApplyRememberedChoices(ExportChoicesStore.Default, DocumentsFolder());
    }

    /// <summary>
    /// Test seam: supplies the logging-context factory directly so unit tests can exercise the
    /// dialog's state machine and export flow without booting the App/DI container.
    /// </summary>
    /// <param name="loggingContext">The database the export reads.</param>
    /// <param name="sessionId">The one session to export.</param>
    /// <param name="sessionNameLookup">
    /// Replaces <see cref="LoggingManager"/> as the name source, which a test host cannot read. Null
    /// keeps the production source.
    /// </param>
    internal ExportDialogViewModel(
        IDbContextFactory<LoggingContext> loggingContext, int sessionId, Func<int, string?>? sessionNameLookup = null)
    {
        _loggingContext = loggingContext;
        _sessionsIds = [sessionId];
        _sessionNameLookup = sessionNameLookup ?? SessionNameFromLoggingManager;
        BrowseCommand = BrowseExportPathCommand;
    }

    /// <summary>
    /// Test seam for the multi-session ("Export All") shape: as above, and additionally names the
    /// sessions from <paramref name="sessions"/> instead of from <see cref="LoggingManager"/>.
    /// </summary>
    /// <remarks>
    /// The name source has to be substitutable because <c>LoggingManager.Instance</c> is a lazy
    /// singleton whose factory resolves <c>App.ServiceProvider</c>, so merely reading it outside the
    /// app host throws. Everything downstream of the name — target resolution, the pre-flight, the
    /// real exporter writing real CSVs — is the production path.
    /// </remarks>
    internal ExportDialogViewModel(IDbContextFactory<LoggingContext> loggingContext, IReadOnlyList<LoggingSession> sessions)
    {
        _loggingContext = loggingContext;
        _sessionsIds = sessions.Select(s => s.ID).ToList();
        _sessionNameLookup = id => sessions.FirstOrDefault(s => s.ID == id)?.Name;
        _writesIntoFolder = true;
        BrowseCommand = BrowseExportDirectoryCommand;
    }
    #endregion

    #region Remembered Choices
    /// <summary>
    /// Opens the dialog ready to export: the choices of the last export that worked, and a
    /// destination in the folder it wrote to. Without this the path box was empty and Export stayed
    /// disabled until the user pressed Browse, on every open, and the timestamp format and the
    /// averaging went back to their defaults each time. So did the type of the file.
    /// </summary>
    /// <remarks>
    /// The folder is the remembered one if it still exists, else <paramref name="fallbackFolder"/>,
    /// else none, and the box stays empty as before. A one-session export gets the session's own
    /// file name in that folder, or the first free <c>"name (n).csv"</c>: the save panel asks before
    /// it replaces a file, and a path nobody picked must not replace one without asking. An export
    /// of several sessions gets the folder itself, as the folder picker would give it.
    /// </remarks>
    /// <param name="store">Where the choices are read from now, and saved to after an export that worked.</param>
    /// <param name="fallbackFolder">The folder to use when none is remembered or it is gone.</param>
    internal void ApplyRememberedChoices(ExportChoicesStore store, string? fallbackFolder)
    {
        _choicesStore = store;

        var choices = store.Load();
        if (choices != null)
        {
            // A web page is only for one session, and a newer version can know more types.
            FileType = FileTypes.FirstOrDefault(type => type.Extension == choices.FileType) ?? ExportFileType.Csv;
            ExportRelativeTime = choices.RelativeTime;
            ExportAverageSelected = choices.Average;
            ExportAllSelected = !choices.Average;
            if (choices.AverageWindow >= MINIMUM_AVERAGE_WINDOW)
            {
                AverageQuantityText = choices.AverageWindow.ToString(CultureInfo.CurrentCulture);
            }
        }

        var folder = UsableFolder(choices?.Folder) ?? UsableFolder(fallbackFolder);
        if (folder == null) { return; }

        _baseFolder = folder;
        if (_writesIntoFolder)
        {
            ExportFilePath = folder;
            return;
        }

        var sessionId = _sessionsIds[0];
        var name = Path.ChangeExtension(SuggestedFileNames.SessionCsv(_sessionNameLookup(sessionId), sessionId), FileType.Extension);
        ExportFilePath = FreeCsvPath(folder, name) ?? string.Empty;
    }

    /// <summary><paramref name="folder"/> if it is a full path to a folder that exists, else null.</summary>
    private static string? UsableFolder(string? folder) =>
        !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) && Directory.Exists(folder)
            ? folder
            : null;

    /// <summary>
    /// <paramref name="fileName"/> in <paramref name="folder"/> if nothing there has that name, else
    /// the first free <c>"name (n).csv"</c> from n = 2, or null when none of those is free either.
    /// The suffix is <see cref="ExportFileNamer.WithSuffix"/>'s, so the name still fits the file system.
    /// </summary>
    internal static string? FreeCsvPath(string folder, string fileName)
    {
        var candidate = Path.Combine(folder, fileName);
        if (!Path.Exists(candidate)) { return candidate; }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var n = 2; n < 2 + MAX_FREE_NAME_ATTEMPTS; n++)
        {
            candidate = Path.Combine(folder, ExportFileNamer.WithSuffix(stem, n, extension, "Session") + extension);
            if (!Path.Exists(candidate)) { return candidate; }
        }

        return null;
    }

    /// <summary>The user's Documents folder, or their home folder where there is none.</summary>
    private static string? DocumentsFolder()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return string.IsNullOrEmpty(documents) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : documents;
    }

    /// <summary>
    /// The full path the box stands for. A name without a full path is in <see cref="_baseFolder"/>.
    /// A one-file export also completes it: <c>test1</c> is <c>test1.csv</c>. There, a full path to a
    /// folder stays as it is, so that the export refuses it. An existing file chosen in the save panel
    /// is also taken as it is, because the user agreed to replace that file and no other.
    /// </summary>
    internal async Task<string> DestinationAsync()
    {
        var text = ExportFilePath;
        if (ExportLocationError is not null || ReplaceConfirmed(text)) { return text; }

        if (_writesIntoFolder)
        {
            return Path.GetFullPath(ExportFileNamer.TypedFolder(text), _baseFolder ?? Environment.CurrentDirectory);
        }

        var typed = ExportFileNamer.TypedPath(text);
        var file = CompleteFilePath(text);
        if (!Path.IsPathFullyQualified(typed)) { return Path.GetFullPath(file, _baseFolder ?? Environment.CurrentDirectory); }

        // Not on the UI thread: a network share can take seconds to answer.
        return await Task.Run(() => Directory.Exists(typed)) ? typed : file;
    }

    /// <summary>
    /// <paramref name="destination"/> itself when it is a folder, else the folder the file is in, or
    /// null when that folder is gone. Not on the UI thread, as in <see cref="DestinationAsync"/>.
    /// </summary>
    private static Task<string?> FolderOfAsync(string destination) =>
        Task.Run(() => UsableFolder(Directory.Exists(destination) ? destination : Path.GetDirectoryName(destination)));

    /// <summary>
    /// Where a picker opens: the folder of the path in the box, so Browse starts where the export
    /// would go. Null, and the picker opens where the platform chooses, when that folder is gone.
    /// </summary>
    private async Task<IStorageFolder?> PickerStartFolderAsync(IStorageProvider storageProvider, string destination)
    {
        var folder = await FolderOfAsync(destination);
        if (folder == null) { return null; }

        try
        {
            return await storageProvider.TryGetFolderFromPathAsync(folder);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not open the export picker at '{folder}'.");
            return null;
        }
    }

    /// <summary>Saves this export's choices for the next open, after an export that worked.</summary>
    private void RememberChoices()
    {
        _choicesStore?.Save(new ExportChoices(
            _writesIntoFolder ? ExportFilePath : _baseFolder, ExportRelativeTime, ExportAverageSelected, AverageWindow, FileType.Extension));
    }
    #endregion

    #region Private Methods

    [RelayCommand]
    private async Task BrowseExportPathAsync()
    {
        // Win32 SaveFileDialog → StorageProvider save picker (hal: file_pickers), owned by
        // this dialog's window (fallback: main window).
        var owner = FindOwnerWindowForPicker();
        if (owner == null) { return; }

        var destination = await DestinationAsync();
        var options = ExportFilePickerOptions(destination);
        options.SuggestedStartLocation = await PickerStartFolderAsync(owner.StorageProvider, destination);
        var file = await owner.StorageProvider.SaveFilePickerAsync(options);

        var path = file?.TryGetLocalPath();
        if (path == null) { return; }

        AcceptPickedFile(path);
    }

    /// <summary>
    /// Takes the file the save panel returned. The panel asks "Replace?" before it gives back a file
    /// that exists, so a path that named a file at that moment, and only that path, may replace one.
    /// A path that was free when the panel returned it got no such question: a file made there
    /// afterwards is not the user's to lose (review of PR #722).
    /// </summary>
    internal void AcceptPickedFile(string path)
    {
        _replaceConfirmedPath = Path.Exists(path) ? path : null;
        ExportFilePath = path;
        _baseFolder = Path.GetDirectoryName(path);
    }

    /// <summary>
    /// Whether the export may replace a file at <paramref name="filepath"/>: only when the user chose
    /// that existing file in the save panel. Every other write fails rather than replace a file, up
    /// to the final move (<see cref="OptimizedLoggingSessionExporter"/>'s <c>replaceExisting</c>).
    /// </summary>
    private bool ReplaceConfirmed(string filepath) =>
        string.Equals(filepath, _replaceConfirmedPath, StringComparison.Ordinal);

    /// <summary>What the user is told when the destination is a file the export may not replace.</summary>
    private string AlreadyExistsMessage(string filepath) =>
        $"'{Path.GetFileName(filepath)}' already exists, and it was not replaced. " + (_writesIntoFolder
            ? "Export again to write the session under a free name."
            : "To replace it, press Browse and choose it there. Or type another name.");

    /// <summary>
    /// True when a one-file export would replace a file that the user did not choose in the save
    /// panel. A typed path or the pre-filled one gets no "Replace?" prompt, and the exporter moves
    /// its file into place with overwrite, so without this check an earlier export typed back into
    /// the box, or a file that appeared at the suggested name after the dialog opened, was replaced
    /// without a word (review of PR #722). An Export All into a folder needs no check: every file it
    /// writes gets a name that is free in the folder (<see cref="ExportFileNamer.NextPath"/>).
    /// </summary>
    private bool IsUnconfirmedReplace(string filepath) =>
        !_writesIntoFolder && Path.Exists(filepath) && !ReplaceConfirmed(filepath);

    /// <summary>
    /// What the single-session save picker is opened with. The suggested name is the name in the
    /// path box (the pre-filled one is already free in its folder), else the session name with one
    /// extension, as on the mobile Storage tab, so the user can push Return to save (#632). The
    /// panel used to open with an empty name field and a disabled <b>Save</b> button.
    /// </summary>
    /// <param name="destination">The full path the box stands for; see <see cref="DestinationAsync"/>.</param>
    internal FilePickerSaveOptions ExportFilePickerOptions(string destination)
    {
        var sessionId = _sessionsIds[0];
        var extension = "." + FileType.Extension;
        return new FilePickerSaveOptions
        {
            Title = "Export logged data",
            SuggestedFileName = ExportLocationError is null && destination.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(destination)
                : Path.ChangeExtension(SuggestedFileNames.SessionCsv(_sessionNameLookup(sessionId), sessionId), extension),
            DefaultExtension = FileType.Extension,
            FileTypeChoices = [FileType.PickerType()],
        };
    }

    [RelayCommand]
    private async Task BrowseExportDirectoryAsync()
    {
        // WinForms FolderBrowserDialog → StorageProvider folder picker (hal: file_pickers).
        var owner = FindOwnerWindowForPicker();
        if (owner == null) { return; }

        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = false,
            SuggestedStartLocation = await PickerStartFolderAsync(owner.StorageProvider, await DestinationAsync())
        });

        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (path == null) { return; }

        AcceptPickedFolder(path);
    }

    /// <summary>Takes the folder the folder panel returned.</summary>
    internal void AcceptPickedFolder(string path)
    {
        ExportFilePath = path;
        _baseFolder = path;
    }

    private Window? FindOwnerWindowForPicker()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return null;
        }

        return desktop.Windows.FirstOrDefault(w => w.DataContext == this) ?? desktop.MainWindow;
    }

    [RelayCommand]
    private void CancelExport()
    {
        _cts?.Cancel();
    }

    /// <summary>Keeps the computer or the phone awake during an export. Settable for the tests.</summary>
    internal IKeepAwake KeepAwake { get; set; } = KeepAwakeOwner.ForThisProcess;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportLoggingSessions()
    {
        if (string.IsNullOrWhiteSpace(ExportFilePath) || ExportLocationError is not null) { return; }
        if (ExportAsPage && !CanExportPage) { return; }

        using var awake = KeepAwake.Hold();
        IsPreparingExport = true;
        IsExporting = true;
        IsExportComplete = false;
        _cts = new CancellationTokenSource();
        var cancellationToken = _cts.Token;
        AppLogger.Instance.AddBreadcrumb("export", $"Data export started ({_sessionsIds.Count} session(s))");

        // Written back, so the checks below, the result page and OPEN FOLDER all use the full path.
        ExportFilePath = await DestinationAsync();
        // Not for Export All: after a failure, the same folder name typed again must mean the same folder.
        if (!_writesIntoFolder) { _baseFolder = await FolderOfAsync(ExportFilePath) ?? _baseFolder; }

        // Resolved here rather than on the worker below because it reads LoggingManager's
        // UI-bound session collection. For Export All it also asks whether each name is already
        // in the folder (one Path.Exists per session), so that no existing file is replaced.
        var targets = ResolveExportTargets();

        // Made here, on the UI thread, because its reports come to the thread that made it.
        var progress = new RunProgress(this, targets.Count);

        var cancelled = false;

        // What to tell the user when the export did not write every file; null when it did.
        string? problem = null;
        try
        {
            var run = await Task.Run(() => RunExportAsync(targets, progress, cancellationToken), cancellationToken);
            problem = DescribeProblem(run);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            AppLogger.Instance.Information("Export operation was cancelled by user.");
            AppLogger.Instance.AddBreadcrumb("export", "Data export cancelled", Common.Loggers.BreadcrumbLevel.Warning);
        }
        catch (Exception ex)
        {
            // Only what happens outside a session's own write reaches here — reading the session list
            // from the database, say — since the run catches each write's failure itself. A
            // destination fault is therefore not expected here, and none is given a destination
            // message: the database file being denied is not the export folder being denied.
            problem = "Export failed. Please try again.";
            AppLogger.Instance.Error(ex, "Problem Exporting Data");
            AppLogger.Instance.AddBreadcrumb("export", "Data export failed", Common.Loggers.BreadcrumbLevel.Error);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;

            // A cancel returns to the configuration form with nothing to report — which is only
            // honest because the exporter stages each CSV and moves it into place on success, so a
            // cancelled export changed no file the user had (issue #236). A success or failure shows
            // the result state (set complete before clearing IsExporting so IsConfiguring never
            // flips true in between).
            if (!cancelled)
            {
                if (problem == null) { RememberChoices(); }
                ExportSucceeded = problem == null;
                ExportResultMessage = problem ?? PageResultMessage() ?? "Export complete";
                IsExportComplete = true;
            }

            IsExporting = false;
        }

        if (OpenWhenDone && IsExportComplete && ExportSucceeded && ExportAsWorkbook)
        {
            await OpenWorkbook();
        }
    }

    /// <summary>
    /// Writes every target it can, off the UI thread. One session that cannot be written does not end
    /// the run; a destination that is blocked before the first write does.
    /// </summary>
    private async Task<ExportRun> RunExportAsync(List<ExportTarget> targets, RunProgress progress, CancellationToken cancellationToken)
    {
        var run = new ExportRun(targets.Count);

        // Resolve the sessions that still exist first. Only their destinations are
        // pre-flighted below, so a stale id whose row has since been deleted — which the
        // export would skip anyway — can never block the whole run.
        var live = await FindSessionsAsync(targets, run, cancellationToken);

        // Pre-flight: check every destination before writing anything, so a multi-session
        // export can't leave half its files on disk before failing, and the user gets an
        // actionable message naming the file that blocked it (issue #747). Inherently racy,
        // and it probes only files that already exist, so the write loop's own catch still
        // handles a destination that goes bad after the check, or a new file that cannot be
        // written (a full disk, a path too long).
        foreach (var (_, filepath) in live)
        {
            cancellationToken.ThrowIfCancellationRequested();
            run.Blocked = CheckDestination(filepath);
            if (run.Blocked != null) { return run; }
        }

        for (var i = 0; i < live.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (session, filepath) = live[i];
            progress.Start(i);

            try
            {
                if (await WriteSessionAsync(session, filepath, progress.Of(i), cancellationToken, i, live.Count)) { run.Exported++; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Go on to the next session, and report every failure at the end (#683). The
                // loop used to end here, so one session that could not be written (a full
                // disk, a name too long for the file system) kept every session after it out
                // of the folder, and the message did not say which files were there. Each
                // session's file is staged and moved into place only on success, so the
                // failed one left nothing, and the next one is as safe to try as the first.
                // A cancel is not a failure: it still ends the run, in the command's own catch.
                run.Failures.Add(FailureOf(session, filepath, ex));
            }
        }

        return run;
    }

    /// <summary>The targets whose session can be written now. The others are counted in <paramref name="run"/>.</summary>
    private async Task<List<(LoggingSession Session, string Filepath)>> FindSessionsAsync(
        List<ExportTarget> targets, ExportRun run, CancellationToken cancellationToken)
    {
        var live = new List<(LoggingSession Session, string Filepath)>(targets.Count);
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var loggingSession = await GetLoggingSessionFromId(target.SessionId);
            if (loggingSession == null)
            {
                run.Missing++;
                AppLogger.Instance.Warning(
                    $"Skipping export for session {target.SessionId}: it was not found in the database.");
            }
            else if (DescribeUnfinishedSave(loggingSession, target.Filepath) is { } message)
            {
                // The file would hold a part of the session under an "Export complete".
                run.Failures.Add(new ExportFailure(target.Filepath, new InvalidOperationException(message), message));
                AppLogger.Instance.Warning($"Skipping export for session {target.SessionId}: {message}");
            }
            else
            {
                live.Add((loggingSession, target.Filepath));
            }
        }

        return live;
    }

    /// <summary>Why the export must not start to write <paramref name="filepath"/>, also logged, or null when it can.</summary>
    private string? CheckDestination(string filepath)
    {
        if (DescribeUnwritableDestination(filepath, out var probeError) is { } reason)
        {
            // DescribeUnwritableDestination only returns a reason when it caught an exception,
            // so probeError is non-null on this path.
            AppLogger.Instance.Warning(probeError!, $"Export aborted: {reason}");
            return reason;
        }

        if (!IsUnconfirmedReplace(filepath)) { return null; }

        var message = AlreadyExistsMessage(filepath);
        AppLogger.Instance.Information($"Export stopped: {message}");
        return message;
    }

    /// <summary>Writes one session as the type of file the user chose.</summary>
    /// <returns>Whether the file was written: false when the session has no samples.</returns>
    private async Task<bool> WriteSessionAsync(LoggingSession session, string filepath, IProgress<int> progress,
        CancellationToken cancellationToken, int sessionIndex, int totalSessions)
    {
        if (ExportAsPage) { return await ExportPageAsync(session, filepath, progress, cancellationToken); }
        if (ExportAsWorkbook) { return await ExportWorkbookAsync(session, filepath, progress, cancellationToken, sessionIndex, totalSessions); }
        if (FileType.Create is { } create)
        {
            return await new ResearchExporter(_loggingContext) { LocalZone = LocalZone }.ExportAsync(
                create, session, filepath, ExportAverageSelected ? AverageWindow : null, ReplaceConfirmed(filepath),
                new PartOfAll(progress, sessionIndex, totalSessions), cancellationToken);
        }

        if (ExportAllSelected) { return ExportAllSamples(session, filepath, progress, cancellationToken, sessionIndex, totalSessions); }

        return ExportAverageSelected
               && ExportAverageSamples(session, filepath, progress, cancellationToken, sessionIndex, totalSessions);
    }

    /// <summary>Logs why one session was not written, and says what the user is told about it.</summary>
    private ExportFailure FailureOf(LoggingSession session, string filepath, Exception ex)
    {
        // A file that appeared at the destination after the checks before the first write, which the
        // final move refused to replace. Said plainly, and not an error to report.
        var appeared = ex is IOException && !ReplaceConfirmed(filepath) && Path.Exists(filepath);
        var formatMessage = DescribePageFailure(ex) ?? DescribeWorkbookFailure(ex, filepath) ?? (ex as ResearchFileTooLongException)?.Message
            ?? (ex as FileTooLongForDriveException)?.Message
            ?? (ex is SessionDeletedException ? $"'{Path.GetFileName(filepath)}' was not written, because its session was deleted during the export." : null);
        if (formatMessage != null)
        {
            AppLogger.Instance.Warning(ex, $"Session {session.ID} was not exported: {formatMessage}");
        }
        else if (appeared)
        {
            AppLogger.Instance.Warning(ex, $"Export of session {session.ID} did not replace '{filepath}', which appeared during the export.");
        }
        else
        {
            LogSessionFailure(session.ID, filepath, ex);
        }

        return new ExportFailure(filepath, ex, appeared ? AlreadyExistsMessage(filepath) : formatMessage);
    }

    /// <summary>
    /// What to tell the user about a run that ended by itself, or null when it wrote every file it set
    /// out to. "Did not throw" is not that question: the export once answered it with "Export complete"
    /// after writing nothing (issue #312).
    /// </summary>
    private static string? DescribeProblem(ExportRun run)
    {
        if (run.Blocked != null)
        {
            AppLogger.Instance.AddBreadcrumb("export", "Data export blocked by destination file",
                Common.Loggers.BreadcrumbLevel.Warning);
            return run.Blocked;
        }

        if (run.Failures.Count > 0)
        {
            // Warning whatever the cause: each failure was already logged at its own level as it
            // happened, so an Error among them has its own Sentry event.
            AppLogger.Instance.AddBreadcrumb("export",
                $"Data export could not write {run.Failures.Count} of {run.Requested} file(s)",
                Common.Loggers.BreadcrumbLevel.Warning);
            return DescribeFailures(run.Exported, run.Requested, run.Failures);
        }

        // A session whose rows are gone, or one that was deleted between the dialog opening and
        // Export being pressed.
        //
        // `Exported == 0` is not redundant with the comparison beside it: it is what catches
        // ZERO targets, where `0 < 0` is false and the export would otherwise count as complete
        // although it was never even attempted. Only LoggingSessionListViewModel's own count check
        // keeps the dialog from opening on an empty selection today, and a guard in another class
        // is not what should decide whether this one tells the truth.
        if (run.Exported == 0 || run.Exported < run.Requested)
        {
            var shortfall = DescribeShortfall(run.Exported, run.Requested, run.Missing);
            AppLogger.Instance.Warning($"Export finished short: {shortfall}");
            AppLogger.Instance.AddBreadcrumb("export", "Data export wrote fewer files than requested",
                Common.Loggers.BreadcrumbLevel.Warning);
            return shortfall;
        }

        // A Cancel click that lands after the work is done does not suppress the result: only the
        // OperationCanceledException that a checkpoint throws is a cancel.
        AppLogger.Instance.AddBreadcrumb("export", "Data export completed");
        return null;
    }

    /// <summary>
    /// Returns the dialog to its configuration form after a failure so the user can close the
    /// program holding the file (or pick a different destination) and export again.
    /// </summary>
    [RelayCommand]
    private void RetryExport()
    {
        IsExportComplete = false;
        ExportProgress = 0;
        ExportResultMessage = null;
        OfferWorkbookAverage();
        if (ExportAsPage && _pageContents == null) { PageContentsTask = ReadPageContentsAsync(); }
    }

    private bool CanExport =>
        !string.IsNullOrWhiteSpace(ExportFilePath) && ExportLocationError is null && IsAverageQuantityValid
        && (!ExportAsPage || CanExportPage);

    /// <summary>
    /// Opens the export destination in the platform's file manager: the folder itself for a
    /// directory export, or the containing folder with the file selected for a single-file export.
    /// </summary>
    [RelayCommand]
    private void OpenExportLocation() => ExternalLaunch.ShowInFileManager(ExportFilePath);

    /// <returns>Whether the CSV was written; see <see cref="OptimizedLoggingSessionExporter.ExportLoggingSession"/>.</returns>
    private bool ExportAllSamples(LoggingSession session, string filepath, IProgress<int> progress, CancellationToken cancellationToken, int sessionIndex, int totalSessions)
    {
        var loggingSessionExporter = new OptimizedLoggingSessionExporter(_loggingContext) { LocalZone = LocalZone };
        return loggingSessionExporter.ExportLoggingSession(session, filepath, ExportRelativeTime, progress, cancellationToken, sessionIndex, totalSessions,
            replaceExisting: ReplaceConfirmed(filepath));
    }

    /// <returns>Whether the CSV was written; see <see cref="OptimizedLoggingSessionExporter.ExportAverageSamples"/>.</returns>
    private bool ExportAverageSamples(LoggingSession session, string filepath, IProgress<int> progress, CancellationToken cancellationToken, int sessionIndex, int totalSessions)
    {
        var loggingSessionExporter = new OptimizedLoggingSessionExporter(_loggingContext) { LocalZone = LocalZone };
        return loggingSessionExporter.ExportAverageSamples(session, filepath, AverageWindow, ExportRelativeTime, progress, cancellationToken, sessionIndex, totalSessions,
            replaceExisting: ReplaceConfirmed(filepath));
    }

    /// <summary>
    /// What the dialog says when the export ran to completion but produced fewer files than the user
    /// selected sessions. The count is in the message because "some of your sessions are missing" is
    /// only actionable if the user can see how many landed — and because the destination shown
    /// underneath it may well contain files from an earlier, complete export.
    /// </summary>
    /// <param name="exported">Sessions that produced a CSV.</param>
    /// <param name="requested">Sessions the user selected.</param>
    /// <param name="missing">How many of the shortfall were already gone from the database, as
    /// opposed to present but empty. Named separately because the two are different things to a user
    /// hunting for a file that is not there: a session deleted while the dialog was open is not a
    /// session with no rows in it, and reporting the second when the first happened sends them
    /// looking through data that was never the problem.</param>
    private static string DescribeShortfall(int exported, int requested, int missing)
    {
        if (requested == 0) { return "Nothing was exported: no sessions were selected."; }

        var lead = exported == 0
            ? "Nothing was exported"
            : $"Exported {exported} of {requested} sessions";

        // Agreement done by hand rather than with a "(s)": this string is read by someone who has
        // just been told their export did not fully happen, and that is the wrong moment to look
        // sloppy about how many of their sessions are gone.
        var goneSessions = missing == 1 ? "1 session is" : $"{missing} sessions are";

        // "No data was found", NOT "had no logged data". The difference matters because the two
        // causes are observed at different moments and the database can change in between: a
        // session deleted after the lookup pass but before its samples are read comes back with
        // missing == 0 and no rows, and calling that "had no logged data" would assert something
        // this code did not see. What it did see is that no data was found — which is true of an
        // empty session and of one deleted underneath it, so the sentence cannot be made false by
        // losing that race. The missing count is still reported when the deletion WAS observed,
        // because then it is a fact and the more useful one.
        //
        // Deliberately not closed further: distinguishing the two after the fact would mean the
        // exporter returning a reason rather than a bool, threaded through three public methods, to
        // choose between two sentences in a window of milliseconds — and a re-query would only move
        // the race, since the row can go at any point after any observation.
        return missing switch
        {
            0 when exported == 0 => $"{lead}: no data was found to export.",
            0 => $"{lead}: no data was found for the rest.",
            _ when missing == requested - exported => $"{lead}: {goneSessions} no longer in the database.",
            _ => $"{lead}: {goneSessions} no longer in the database, and no data was found for the rest.",
        };
    }

    /// <summary>
    /// What the dialog says when one or more sessions could not be written. It names the first file
    /// that failed and why, and for Export All it starts with how many files the folder now holds,
    /// because the run goes on past a failure and the folder has the others.
    /// </summary>
    /// <param name="exported">Sessions that produced a CSV.</param>
    /// <param name="requested">Sessions the user selected.</param>
    /// <param name="failures">The sessions that could not be written, in order; at least one.</param>
    /// <remarks>
    /// Only the first failure is described. A full disk usually fails each session after it in the
    /// same way, and a list of N copies of one reason does not help more than one copy and a count.
    /// The log has a line for each.
    /// </remarks>
    private static string DescribeFailures(int exported, int requested, IReadOnlyList<ExportFailure> failures)
    {
        var first = DescribeFailure(failures[0]);

        // One session: the old single-file message, with nothing to count.
        if (requested == 1) { return first; }

        var lead = exported == 0
            ? "Nothing was exported"
            : $"Exported {exported} of {requested} sessions";

        // Every session not exported other than the one described: other failures, and also any
        // session that had no data or was deleted, so that the sentence is true of all of them.
        var others = requested - exported - 1;
        var tail = others switch
        {
            <= 0 => string.Empty,
            1 => " 1 other session was not exported either.",
            _ => $" {others} other sessions were not exported either.",
        };

        return $"{lead}. {first}{tail}";
    }

    /// <summary>
    /// What the user is told about one session that could not be written.
    /// </summary>
    /// <remarks>
    /// A failure the classifier knows gets its sentence — a denied or missing folder, a path too
    /// long, a full disk. Anything else gets a fixed sentence and NOT the exception's own message:
    /// the write goes to a staging file, so the system's message names that file
    /// (<c>daqifi-exporting-…</c>), which the user has never seen and cannot find.
    /// </remarks>
    private static string DescribeFailure(ExportFailure failure) =>
        failure.Message ?? (DestinationFailureClassifier.IsBlocked(failure.Error) || DestinationFailureClassifier.IsDiskFull(failure.Error)
            ? DestinationFailureClassifier.Describe(failure.Error, failure.Filepath, EXPORT_FILE)
            : $"Could not export '{Path.GetFileName(failure.Filepath)}' because of an unexpected error. The log has the details.");

    /// <summary>Why the session may not have all of its samples in the database yet, or null when it has.</summary>
    private string? DescribeUnfinishedSave(LoggingSession session, string filepath)
    {
        if (SessionSaveState.IsStillSaving(session))
        {
            return $"'{Path.GetFileName(filepath)}' was not written, because its session is still being saved. Wait for the save to finish, then export it again.";
        }

        using var context = _loggingContext.CreateDbContext();
        return SessionSaveState.AnotherWindowCanSave(session, context.Database.GetDbConnection().DataSource)
            ? $"'{Path.GetFileName(filepath)}' was not written, because another DAQiFi window can still save samples of its session. Stop the recording there, or close that window, then export it again."
            : null;
    }

    /// <summary>
    /// Logs one session that could not be written, once. A destination fault — including a path
    /// too long for the file system — is the user's data or environment, so it is a Warning, with no
    /// Sentry event. Anything else, a full disk included, keeps the Error/Sentry path (see
    /// <see cref="DestinationFailureClassifier.IsBlocked"/>).
    /// </summary>
    private static void LogSessionFailure(int sessionId, string filepath, Exception ex)
    {
        if (DestinationFailureClassifier.IsBlocked(ex))
        {
            AppLogger.Instance.Warning(ex, $"Export of session {sessionId} could not write '{filepath}'.");
        }
        else
        {
            AppLogger.Instance.Error(ex, $"Export of session {sessionId} to '{filepath}' failed.");
        }
    }

    /// <summary>
    /// One session whose file could not be written: the file it was going to, and why not.
    /// <paramref name="Message"/> is what to tell the user, when it is known better than the
    /// exception can say.
    /// </summary>
    private sealed record ExportFailure(string Filepath, Exception Error, string? Message = null);

    /// <summary>
    /// One session mapped to the file it will be written to.
    /// </summary>
    private sealed record ExportTarget(int SessionId, string Filepath);

    /// <summary>What one run of the export did.</summary>
    /// <param name="requested">How many sessions the user selected.</param>
    private sealed class ExportRun(int requested)
    {
        public int Requested { get; } = requested;

        /// <summary>How many sessions produced a file.</summary>
        public int Exported { get; set; }

        /// <summary>
        /// How many sessions were already gone from the database when Export was pressed. Kept apart
        /// from "had no rows", so that the message can say which one happened: "the rest had no logged
        /// data" is untrue of a session that was deleted while the dialog was open.
        /// </summary>
        public int Missing { get; set; }

        /// <summary>Why nothing was written: a destination that is locked, unwritable or not to be replaced.</summary>
        public string? Blocked { get; set; }

        /// <summary>The sessions whose file could not be written, in order.</summary>
        public List<ExportFailure> Failures { get; } = [];
    }

    /// <summary>
    /// Shows the progress of the session that is being written. Each session starts in "Preparing…",
    /// and its own first report ends it (#1248): Export All can reach a long session after a short one.
    /// </summary>
    /// <remarks>
    /// The worker says when a session starts, and the exporter reports for one session at a time. Both
    /// come through a <see cref="Progress{T}"/>, so make this on the UI thread: the dialog then gets
    /// them there in the order they were sent. Even so, a late report of an earlier session must not
    /// show over the next one, so it is ignored. The rules do not depend on the order, and the lock is
    /// there, because a test has no UI thread: there the reports run on the thread pool, in any order.
    /// </remarks>
    private sealed class RunProgress
    {
        private readonly ExportDialogViewModel _dialog;
        private readonly Lock _gate = new();
        private readonly HashSet<int> _reported = [];
        private readonly IProgress<int> _started;
        private readonly List<Progress<int>> _sessions;
        private int _shown = -1;

        public RunProgress(ExportDialogViewModel dialog, int sessions)
        {
            _dialog = dialog;
            _started = new Progress<int>(OnStarted);
            _sessions = Enumerable.Range(0, sessions)
                .Select(index => new Progress<int>(percent => OnReport(index, percent)))
                .ToList();
        }

        /// <summary>Says that the session at <paramref name="index"/> is next.</summary>
        public void Start(int index) => _started.Report(index);

        /// <summary>Where the session at <paramref name="index"/> reports its percentage.</summary>
        public IProgress<int> Of(int index) => _sessions[index];

        private void OnStarted(int index)
        {
            lock (_gate)
            {
                _shown = Math.Max(_shown, index);
                _dialog.IsPreparingExport = !_reported.Contains(_shown);
            }
        }

        private void OnReport(int index, int percent)
        {
            lock (_gate)
            {
                _reported.Add(index);
                if (index < _shown) { return; }

                _shown = index;
                _dialog.IsPreparingExport = false;
                _dialog.ExportProgress = percent;
            }
        }
    }

    /// <summary>
    /// Resolves the destination file for every selected session up front, so the export can be
    /// pre-flighted before any data is written. Per-session file naming only applies when writing
    /// into a folder (the Export All dialog, or the UI-test hook); a plain
    /// single-file export writes straight to <see cref="ExportFilePath"/> and so doesn't depend on
    /// LoggingManager. Sessions no longer in the in-memory list fall back to "Session_{id}".
    /// </summary>
    /// <remarks>
    /// Materialising every target here is also what makes the export's promise — N selected
    /// sessions produce N files — enforceable, so the shared <see cref="ExportFileNamer"/> that
    /// keeps two sessions off one path lives on this loop. Without it, two rows sharing a name
    /// resolved to the same path and the second write truncated the first, silently, under an
    /// "Export complete" (issue #186).
    /// </remarks>
    private List<ExportTarget> ResolveExportTargets()
    {
        var targets = new List<ExportTarget>(_sessionsIds.Count);
        var namer = new ExportFileNamer();

        foreach (var sessionId in _sessionsIds)
        {
            string filepath;
            if (_writesIntoFolder)
            {
                filepath = namer.NextPath(ExportFilePath, _sessionNameLookup(sessionId), sessionId, FileType.Extension);
            }
            else
            {
                filepath = ExportFilePath;
            }

            targets.Add(new ExportTarget(sessionId, filepath));
        }

        return targets;
    }

    /// <summary>
    /// Returns a user-facing reason why <paramref name="filepath"/> cannot be written, or null when
    /// it looks writable. Only an existing file is probed, and the probe never truncates or creates
    /// anything, so a blocked export leaves the destination untouched.
    /// </summary>
    /// <remarks>
    /// <para>The probe asks for exactly what the export itself asks for — <see cref="FileAccess.Write"/>
    /// with <see cref="FileShare.Read"/>, the mode <c>StreamWriter</c> uses in
    /// <c>OptimizedLoggingSessionExporter.RunExport</c>. Anything stricter predicts failures the real
    /// write would not hit: with <see cref="FileShare.None"/> a destination merely being *read* by
    /// another program failed the probe while <c>StreamWriter</c> went on to succeed, which would have
    /// aborted a perfectly good export.</para>
    /// <para>Measured on macOS 26, holder vs. probe: a reader (either share mode) passes the probe and
    /// the write; an exclusive writer — the "still open in Excel" case this exists for — fails both.
    /// A chmod-444 destination raises <see cref="UnauthorizedAccessException"/>. So the probe is
    /// meaningful off Windows, though not exhaustive: Unix has no mandatory locking, so a non-.NET
    /// program holding the file goes undetected and is caught by the write itself.</para>
    /// </remarks>
    /// <param name="filepath">Destination to probe.</param>
    /// <param name="error">The exception the probe caught, so the caller can log it with its stack
    /// trace; null when the destination looks writable.</param>
    private static string? DescribeUnwritableDestination(string filepath, out Exception? error)
    {
        error = null;

        try
        {
            if (!File.Exists(filepath)) { return null; }

            using var probe = new FileStream(filepath, FileMode.Open, FileAccess.Write, FileShare.Read);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
            return DestinationFailureClassifier.Describe(ex, filepath, EXPORT_FILE);
        }
    }

    /// <summary>
    /// The production name source: the session list the Logged Data pane binds to.
    /// </summary>
    private static string? SessionNameFromLoggingManager(int sessionId) =>
        LoggingManager.Instance.LoggingSessions.FirstOrDefault(s => s.ID == sessionId)?.Name;

    private async Task<LoggingSession?> GetLoggingSessionFromId(int sessionId)
    {
        await using var context = _loggingContext.CreateDbContext();
        var loggingSession = await context.Sessions
            .AsNoTracking()
            .Where(s => s.ID == sessionId)
            .Select(s => new LoggingSession
            {
                ID = s.ID,
                // The CSV header names the unit from it: raw counts must not export as volts (#801).
                AnalogValuesAreRawCounts = s.AnalogValuesAreRawCounts,
                // SessionSaveState reads it.
                SampleCount = s.SampleCount,
                // The web page, the workbook and the research files show these.
                Name = s.Name,
                Status = s.Status,
                GapCount = s.GapCount,
                MissingSeconds = s.MissingSeconds,
                PartialSourceLogPath = s.PartialSourceLogPath,
            }).FirstOrDefaultAsync();
        return loggingSession;
    }
    #endregion

    #region Test Hook
    /// <summary>
    /// UI-test entry point: exports the configured session(s) straight into
    /// <paramref name="directory"/> — one <c>{session}.csv</c> per session — using the same
    /// exporter and the dialog's default options (all samples, absolute time), with no
    /// <c>SaveFileDialog</c>/<c>FolderBrowserDialog</c>. Wired only through the
    /// <see cref="Daqifi.Desktop.Common.AppDataPaths.TestExportPath"/> hook, so production
    /// export behaviour is unchanged. Awaitable so the harness can know when the file is on disk.
    /// </summary>
    /// <param name="directory">Destination directory (created if missing) the harness owns.</param>
    internal Task ExportToDirectoryAsync(string directory)
    {
        // The harness means its own working directory, not the folder the dialog suggests.
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        _writesIntoFolder = true;
        ExportFilePath = directory;

        // The default options the summary promises, not whatever an earlier export left
        // remembered — and nothing remembered from this one either.
        _choicesStore = null;
        ExportAllSelected = true;
        ExportAverageSelected = false;
        ExportRelativeTime = false;
        FileType = ExportFileType.Csv;
        return ExportLoggingSessionsCommand.ExecuteAsync(null);
    }
    #endregion

    #region IDisposable
    /// <summary>
    /// Cancels and releases the export cancellation source. Called by <c>ExportDialog</c> when the
    /// dialog window closes, so a dialog dismissed mid-export does not leak the token source (and its
    /// registrations) for the lifetime of the process.
    /// </summary>
    public void Dispose()
    {
        StopReadingPageContents();

        var cts = _cts;
        _cts = null;
        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by the export's finally block — nothing left to cancel.
            }

            cts.Dispose();
        }

        GC.SuppressFinalize(this);
    }
    #endregion
}
