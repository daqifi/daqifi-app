using System.Globalization;
using System.IO;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Workbook;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The export as an Excel workbook (<see cref="WorkbookExporter"/>), and the export that a click on "Open in
/// spreadsheet" starts, which opens the file and closes the dialog.
/// </summary>
public partial class ExportDialogViewModel
{
    /// <summary>The smallest average that fits, after an export that was too long. Try again offers it.</summary>
    private int? _workbookAverage;

    /// <summary>See <see cref="WorkbookExporter.MaxCells"/>. Only a test sets it.</summary>
    internal long MaxWorkbookCells { get; init; } = WorkbookExporter.DEFAULT_MAX_CELLS;

    /// <summary>Opens a file with the program of its type, and says whether it did. Settable for the tests.</summary>
    public Func<string, Task<bool>> OpenFile { get; init; } = ExternalLaunch.OpenFileAsync;

    /// <summary>True to export an Excel workbook, one for each session.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExportAsCsv))]
    [NotifyPropertyChangedFor(nameof(CanOpenWorkbook))]
    private bool _exportAsWorkbook;

    /// <summary>True for a CSV file, which is what no other choice means.</summary>
    public bool ExportAsCsv => !ExportAsPage && !ExportAsWorkbook;

    /// <summary>True to start the export when the dialog opens, and to open the workbook after it.</summary>
    public bool OpenWhenDone { get; private set; }

    /// <summary>True when the result page offers to open the workbook.</summary>
    public bool CanOpenWorkbook => ExportAsWorkbook && ExportSucceeded && !_writesIntoFolder;

    /// <summary>The workbook with all samples that was opened, so that a second click can open it again. Else null.</summary>
    internal string? OpenedWorkbook { get; private set; }

    /// <summary>The workbook is open in its program, so the dialog has nothing more to say.</summary>
    internal event Action? WorkbookOpened;

    /// <summary>
    /// Makes this the dialog that opens a session in a spreadsheet: a workbook with all samples, in the folder of the
    /// last export and under a free name. It does not change the choices that the export dialog remembers.
    /// </summary>
    internal void PrepareToOpen()
    {
        OpenWhenDone = true;
        _choicesStore = null;
        ExportAverageSelected = false;
        ExportAllSelected = true;
        ExportAsWorkbook = true;
    }

    partial void OnExportAsWorkbookChanged(bool value) => MovePathToFileType();

    partial void OnExportSucceededChanged(bool value) => OnPropertyChanged(nameof(CanOpenWorkbook));

    /// <returns>Whether the workbook was written: false when the session has no samples.</returns>
    private Task<bool> ExportWorkbookAsync(LoggingSession session, string filepath, IProgress<int> progress,
        CancellationToken cancellationToken, int sessionIndex, int totalSessions) =>
        new WorkbookExporter(_loggingContext) { LocalZone = LocalZone, MaxCells = MaxWorkbookCells }.ExportAsync(
            session, filepath, ExportAverageSelected ? AverageWindow : null, ReplaceConfirmed(filepath),
            new PartOfAll(progress, sessionIndex, totalSessions), cancellationToken);

    /// <summary>The percentage of one session as the percentage of all of them, as the CSV export reports it.</summary>
    private sealed class PartOfAll(IProgress<int> all, int index, int count) : IProgress<int>
    {
        public void Report(int value) => all.Report((int)((index * 100L + value) / count));
    }

    /// <summary>Opens the workbook that was exported, or says that nothing on this computer did.</summary>
    [RelayCommand]
    private async Task OpenWorkbook()
    {
        if (await OpenFile(ExportFilePath))
        {
            OpenedWorkbook = ExportAverageSelected ? null : ExportFilePath;
            if (OpenWhenDone) { WorkbookOpened?.Invoke(); }
            return;
        }

        ExportResultMessage = "The workbook is saved, but this computer has no program that opens it. To see it in Google Sheets, choose File and Import there.";
    }

    /// <summary>What the user is told when the length of the recording is why there is no workbook, else null.</summary>
    private string? DescribeWorkbookFailure(Exception ex, string filepath)
    {
        if (ex is not WorkbookTooLongException tooLong) { return null; }

        if (_writesIntoFolder)
        {
            // An average here would be for every session, also for those that fit.
            return $"'{Path.GetFileName(filepath)}' was not written, because its recording is too long for a spreadsheet with all samples. Export it by itself with an average, or as a CSV file.";
        }

        _workbookAverage = tooLong.AverageWindow;
        return $"This recording is too long for a spreadsheet with all samples. No file was written. Press Try again to export the average of every {tooLong.AverageWindow.ToString(CultureInfo.CurrentCulture)} samples, or choose a CSV file.";
    }

    /// <summary>Fills in the average that <see cref="DescribeWorkbookFailure"/> spoke of.</summary>
    private void OfferWorkbookAverage()
    {
        if (_workbookAverage is not { } average) { return; }

        _workbookAverage = null;
        ExportAllSelected = false;
        ExportAverageSelected = true;
        AverageQuantityText = average.ToString(CultureInfo.CurrentCulture);
    }

    private FilePickerSaveOptions WorkbookPickerOptions(string destination)
    {
        var sessionId = _sessionsIds[0];
        return new FilePickerSaveOptions
        {
            Title = "Export as an Excel workbook",
            SuggestedFileName = ExportLocationError is null && destination.EndsWith("." + ExportFileNamer.WorkbookExtension, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(destination)
                : Path.ChangeExtension(SuggestedFileNames.SessionCsv(_sessionNameLookup(sessionId), sessionId), ExportFileNamer.WorkbookExtension),
            DefaultExtension = ExportFileNamer.WorkbookExtension,
            FileTypeChoices = [new FilePickerFileType("Excel workbook") { Patterns = ["*." + ExportFileNamer.WorkbookExtension] }.IgnoringCase()],
        };
    }
}
