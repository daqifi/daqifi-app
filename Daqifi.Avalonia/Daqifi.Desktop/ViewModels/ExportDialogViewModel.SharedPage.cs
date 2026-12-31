using System.Globalization;
using System.IO;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.SharedPage;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The export as one web page (<see cref="SharedPageWriter"/>): what the file will tell the person who gets it, and
/// how large it will be, before the export starts.
/// </summary>
public partial class ExportDialogViewModel
{
    /// <summary>The channel names the dialog lists before it says how many more there are.</summary>
    private const int LISTED_NAMES = 16;

    private const string READING = "Reading the recording…";

    private SharedPageContents? _pageContents;
    private string _noPageContents = READING;

    /// <summary>True after an export found a name that <see cref="PageContents"/> did not have.</summary>
    private bool _pageContentsNeedEveryRow;

    private SharedPageResult? _pageResult;
    private CancellationTokenSource? _pageContentsCts;

    /// <summary>The largest page; see <see cref="SharedPageExporter.MaxBytes"/>. Only a test sets it.</summary>
    internal long MaxPageBytes { get; init; } = SharedPageOptions.DEFAULT_MAX_BYTES;

    /// <summary>The read of <see cref="PageContents"/> that the last choice of the page started. For the tests.</summary>
    internal Task PageContentsTask { get; private set; } = Task.CompletedTask;

    /// <summary>True to export one HTML file that shows the recording in a browser.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAverageQuantityValid))]
    [NotifyPropertyChangedFor(nameof(ExportAsCsv))]
    [NotifyCanExecuteChangedFor(nameof(ExportLoggingSessionsCommand))]
    private bool _exportAsPage;

    /// <summary>
    /// True to put the label and the serial number of the board in the page. Off at each open, and not
    /// remembered: the choice is about the person who gets this one file.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageLeavesOut))]
    [NotifyPropertyChangedFor(nameof(PageNameWarning))]
    private bool _pageIncludesBoard;

    /// <summary>True for the export of one session. Export All writes a workbook or a CSV file for each session.</summary>
    public bool CanExportAsPage => !_writesIntoFolder;

    /// <summary>What the file always has, one fact on a line.</summary>
    public string PageContents => _pageContents is not { } contents
        ? _noPageContents
        : string.Join('\n',
            $"• The name of the recording: {OneLine(contents.Title)}",
            $"• The date and time: {contents.Start.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}, {Offset(contents.UtcOffset)}",
            $"• {ChannelText(contents)}",
            "• All samples with all digits, the sample rate and the gaps",
            "• The version of this app");

    /// <summary>The boards, on the line of the check box, so that the user sees what the box gives away.</summary>
    public string PageBoardChoice => _pageContents is not { Boards: { Count: > 0 } boards }
        ? "Also include the board's name and serial number"
        : (boards.Count == 1 ? "Also include the board's name and serial number: " : "Also include the names and serial numbers of the boards: ")
            + string.Join("; ", boards.Select(b => OneLine(b.Serial.Length == 0 ? b.Label : $"{b.Label}, {b.Serial}")));

    /// <summary>
    /// What the file does not have. Empty until the recording is read. It does not speak of the board when a name in
    /// the file gives it away.
    /// </summary>
    public string PageLeavesOut => _pageContents == null ? string.Empty : PageIncludesBoard || PageNameWarning != null
        ? "Not in the file: network and WiFi details. A recording has none."
        : "Not in the file: the board's name and serial number, and network and WiFi details.";

    /// <summary>Said when a name the user gave tells what the user leaves out.</summary>
    public string? PageNameWarning => !PageIncludesBoard && _pageContents?.TextThatNamesABoard() is { } text
        ? $"“{OneLine(text)}” is in the file and names the board. Rename it first if that matters."
        : null;

    /// <summary>The size, and what it means for the user and for the person who gets the file.</summary>
    public string PageSize => _pageContents?.EstimatedBytes is not { } bytes || IsPageTooLong
        ? string.Empty
        : bytes > _pageContents.MaxBytes
            ? $"About {Megabytes(bytes)}, from the first part of the recording. That is over the limit of {Megabytes(_pageContents.MaxBytes)}, so the export can stop without a file. A CSV file has no limit."
        : bytes > SharedPageOptions.MAIL_BYTES
            ? $"About {Megabytes(bytes)}. Too large for most e-mail: send it another way."
            : $"About {Megabytes(bytes)}. It opens in a browser, also without the internet.";

    /// <summary>The page can only be exported after the user can see what is in it.</summary>
    private bool CanExportPage => _pageContents is { IsTooLong: false };

    public bool IsPageTooLong => _pageContents?.IsTooLong == true;

    /// <summary>Why the export of the page is off.</summary>
    public string? PageTooLong => IsPageTooLong
        ? $"This recording is too long for one page: about {Megabytes(_pageContents!.EstimatedBytes!.Value)}. The limit is {Megabytes(_pageContents.MaxBytes)}, because Safari takes long to open more. Export a CSV file."
        : null;

    partial void OnExportAsPageChanged(bool value)
    {
        MovePathToFileType();
        if (value && _pageContents == null) { PageContentsTask = ReadPageContentsAsync(); }
    }

    private string CompleteFilePath(string text) =>
        ExportAsPage ? ExportFileNamer.CompletePagePath(text)
        : ExportAsWorkbook ? ExportFileNamer.CompleteWorkbookPath(text)
        : ExportFileNamer.CompleteCsvPath(text);

    /// <summary>
    /// Gives the path in the box the extension of the chosen type. The new name can be taken, and nobody
    /// was asked to replace that file, so it gets the first free one, as the suggested path does.
    /// </summary>
    private void MovePathToFileType()
    {
        // The box has the folder, and a folder can have a name that ends in ".csv".
        if (_writesIntoFolder) { return; }

        var path = ExportFilePath;
        var extension = ExportAsPage ? ExportFileNamer.PageExtension
            : ExportAsWorkbook ? ExportFileNamer.WorkbookExtension
            : ExportFileNamer.CsvExtension;
        var old = new[] { ExportFileNamer.CsvExtension, ExportFileNamer.PageExtension, ExportFileNamer.WorkbookExtension }
            .FirstOrDefault(e => e != extension && path.EndsWith("." + e, StringComparison.OrdinalIgnoreCase));
        if (old == null)
        {
            // Check it again: what completes the path has changed.
            ExportFilePath = path;
            return;
        }

        var moved = path[..^old.Length] + extension;
        ExportFilePath = Path.IsPathFullyQualified(moved) && Path.GetDirectoryName(moved) is { } folder
            ? FreeCsvPath(folder, Path.GetFileName(moved)) ?? moved
            : moved;
    }

    private async Task ReadPageContentsAsync()
    {
        StopReadingPageContents();
        var cts = _pageContentsCts = new CancellationTokenSource();
        var token = cts.Token;
        _pageContents = null;
        _noPageContents = READING;
        PageContentsChanged();
        try
        {
            // Not on the UI thread: it reads the first part of the recording.
            _pageContents = await Task.Run(async () =>
                await GetLoggingSessionFromId(_sessionsIds[0]) is { } session
                    ? await PageExporter().DescribeAsync(session, _pageContentsNeedEveryRow, token)
                    : null, token);
            _noPageContents = "This recording has no samples.";
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not read what the web page of the session will contain.");
            _noPageContents = "Could not read the recording, so a web page is not possible now. Choose the CSV file and then the web page to try again.";
        }

        PageContentsChanged();
    }

    private void PageContentsChanged()
    {
        foreach (var name in new[]
                 {
                     nameof(PageContents), nameof(PageBoardChoice), nameof(PageLeavesOut), nameof(PageNameWarning),
                     nameof(PageSize), nameof(IsPageTooLong), nameof(PageTooLong),
                 })
        {
            OnPropertyChanged(name);
        }

        ExportLoggingSessionsCommand.NotifyCanExecuteChanged();
    }

    private void StopReadingPageContents()
    {
        _pageContentsCts?.Cancel();
        _pageContentsCts = null;
    }

    private SharedPageExporter PageExporter() => new(_loggingContext) { LocalZone = LocalZone, MaxBytes = MaxPageBytes };

    /// <returns>Whether the page was written: false when the session has no samples.</returns>
    private async Task<bool> ExportPageAsync(LoggingSession session, string filepath, IProgress<int> progress, CancellationToken cancellationToken)
    {
        _pageResult = null;
        try
        {
            _pageResult = await PageExporter().ExportAsync(
                session, filepath, PageIncludesBoard, ReplaceConfirmed(filepath), progress, _pageContents, cancellationToken);
        }
        catch (SharedPageNotShownException)
        {
            // Try again reads it again, and the user can look before the next export.
            _pageContents = null;
            _pageContentsNeedEveryRow = true;
            throw;
        }

        return _pageResult != null;
    }

    private string? PageResultMessage() => ExportAsPage && _pageResult is { } result
        ? $"Export complete: {Megabytes(result.Bytes)}" + (result.Bytes > SharedPageOptions.MAIL_BYTES ? ", too large for most e-mail" : "")
        : null;

    /// <summary>What the user is told when the recording itself is why there is no page, else null.</summary>
    private string? DescribePageFailure(Exception ex) => ex switch
    {
        SharedPageTooLongException => $"This recording is too long for one page: it would be more than {Megabytes(MaxPageBytes)}. No file was written. Export a CSV file.",
        SharedPageNotShownException => "The recording has a name that the list did not show. No file was written. Try again, and look at the list first.",
        SharedPageNotPossibleException problem => $"This recording cannot be a web page. {problem.Reason} Export a CSV file.",
        _ => null,
    };

    private FilePickerSaveOptions PagePickerOptions(string destination)
    {
        var sessionId = _sessionsIds[0];
        return new FilePickerSaveOptions
        {
            Title = "Export as a web page",
            SuggestedFileName = ExportLocationError is null && destination.EndsWith("." + ExportFileNamer.PageExtension, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(destination)
                : Path.ChangeExtension(SuggestedFileNames.SessionCsv(_sessionNameLookup(sessionId), sessionId), ExportFileNamer.PageExtension),
            DefaultExtension = ExportFileNamer.PageExtension,
            FileTypeChoices = [new FilePickerFileType("Web page") { Patterns = ["*." + ExportFileNamer.PageExtension] }.IgnoringCase()],
        };
    }

    private static string ChannelText(SharedPageContents contents)
    {
        var names = string.Join(", ", contents.ChannelNames.Take(LISTED_NAMES).Select(OneLine));
        var more = contents.ChannelNames.Count - LISTED_NAMES;
        return (contents.Channels.Count == 1 ? "The name, input and unit of the channel: " : $"The names, inputs and units of the {contents.Channels.Count} channels: ")
            + names + (more > 0 ? $" and {more} more" : "");
    }

    /// <summary>A name on one line of the dialog, so that a line break in it cannot look like a fact.</summary>
    private static string OneLine(string text)
    {
        var line = string.Concat(text.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? '\uFFFD' : c));
        return line.Length <= 60 ? line : line[..59] + "…";
    }

    private static string Offset(TimeSpan offset) =>
        (offset < TimeSpan.Zero ? "UTC−" : "UTC+") + offset.ToString("hh\\:mm", CultureInfo.InvariantCulture);

    private static string Megabytes(long bytes) => bytes < 995_000
        ? $"{Math.Max(1, bytes / 1000)} kB"
        : bytes < 1_000_000_000
            ? (bytes / 1e6).ToString(bytes < 9_950_000 ? "0.0" : "0", CultureInfo.CurrentCulture) + " MB"
            : (bytes / 1e9).ToString("0.0", CultureInfo.CurrentCulture) + " GB";
}
