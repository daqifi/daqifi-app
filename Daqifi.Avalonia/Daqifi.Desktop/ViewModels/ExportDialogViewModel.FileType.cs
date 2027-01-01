using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Desktop.Exporter;

namespace Daqifi.Desktop.ViewModels;

/// <summary>The type of file that the export writes.</summary>
public partial class ExportDialogViewModel
{
    /// <summary>The types to choose from. A web page is only for one session.</summary>
    public IReadOnlyList<ExportFileType> FileTypes =>
        CanExportAsPage ? ExportFileType.All : [.. ExportFileType.All.Where(t => t != ExportFileType.Page)];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExportAsCsv))]
    [NotifyPropertyChangedFor(nameof(ExportAsWorkbook))]
    [NotifyPropertyChangedFor(nameof(ExportAsPage))]
    [NotifyPropertyChangedFor(nameof(DataFileContents))]
    [NotifyPropertyChangedFor(nameof(CanOpenWorkbook))]
    [NotifyPropertyChangedFor(nameof(IsAverageQuantityValid))]
    [NotifyCanExecuteChangedFor(nameof(ExportLoggingSessionsCommand))]
    private ExportFileType _fileType = ExportFileType.Csv;

    /// <summary>True for a CSV file, which has a choice of its own for the time.</summary>
    public bool ExportAsCsv => FileType == ExportFileType.Csv;

    /// <summary>Where a program finds what in a data file for analysis programs, else null.</summary>
    public string? DataFileContents => FileType.Contents;

    partial void OnFileTypeChanged(ExportFileType value)
    {
        MovePathToFileType();
        if (value == ExportFileType.Page && _pageContents == null) { PageContentsTask = ReadPageContentsAsync(); }
    }

    private void Choose(ExportFileType type, bool value)
    {
        if (value) { FileType = type; }
        else if (FileType == type) { FileType = ExportFileType.Csv; }
    }

    private string CompleteFilePath(string text) => ExportFileNamer.CompletePath(text, FileType);

    /// <summary>
    /// Gives the path in the box the extension of the chosen type. The new name can be taken, and nobody
    /// was asked to replace that file, so it gets the first free one, as the suggested path does.
    /// </summary>
    private void MovePathToFileType()
    {
        // The box has the folder, and a folder can have a name that ends in ".csv".
        if (_writesIntoFolder) { return; }

        var path = ExportFilePath;
        var old = ExportFileType.All.Select(t => t.Extension)
            .FirstOrDefault(e => e != FileType.Extension && path.EndsWith("." + e, StringComparison.OrdinalIgnoreCase));
        if (old == null)
        {
            // Check it again: what completes the path has changed.
            ExportFilePath = path;
            return;
        }

        var moved = path[..^old.Length] + FileType.Extension;
        ExportFilePath = Path.IsPathFullyQualified(moved) && Path.GetDirectoryName(moved) is { } folder
            ? FreeCsvPath(folder, Path.GetFileName(moved)) ?? moved
            : moved;
    }
}
