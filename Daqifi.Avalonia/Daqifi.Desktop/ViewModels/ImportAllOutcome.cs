using Daqifi.Desktop.Loggers;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// What an "Import All" run did. Filled while the run goes on, then worded by
/// <see cref="SdCardImportReport.DescribeImportAll"/>.
/// </summary>
// @port: Daqifi.Desktop.ViewModels.ImportAllOutcome
internal sealed class ImportAllOutcome
{
    private readonly List<string> _skippedFiles = [];
    private readonly List<string> _skipGuidance = [];
    private readonly List<(string Notice, List<string> Files)> _notices = [];
    private readonly List<(string Name, bool Truncated, int Skipped)> _partialFiles = [];

    /// <summary>How many files the batch started with, without <see cref="AlreadyImportedCount"/>.</summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.TotalCount
    public int TotalCount { get; init; }

    /// <summary>How many files of the list the batch left out, because the app has a complete session of each (#1286).</summary>
    public int AlreadyImportedCount { get; init; }

    /// <summary>How many files imported successfully.</summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.ImportedCount
    public int ImportedCount { get; set; }

    /// <summary>How many imported sessions carried at least one substituted timestamp.</summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.TimestampWarningCount
    public int TimestampWarningCount { get; set; }

    /// <summary>The files with readings left out. One with no usable reading is also a skipped file.</summary>
    public IReadOnlyList<(string Name, bool Truncated, int Skipped)> PartialFiles => _partialFiles;

    /// <summary>
    /// Files that failed for a reason that may be specific to them, in list order. The batch
    /// went on after each, and the user can try each one again.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.SkippedFiles
    public IReadOnlyList<string> SkippedFiles => _skippedFiles;

    /// <summary>The advice for the skipped files, each sentence once, in first-seen order.</summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.SkipGuidance
    public IReadOnlyList<string> SkipGuidance => _skipGuidance;

    /// <summary>The failed files of which a part is in the list of sessions now, and how much of each (#1478).</summary>
    public List<(string Name, string Amount)> KeptParts { get; } = [];

    /// <summary>
    /// What the user must know about files that did import (#412), each sentence once, in first-seen
    /// order. Its files are named only where the user must find the session: the values that are not
    /// scaled (#1345).
    /// </summary>
    public IReadOnlyList<(string Notice, List<string> Files)> Notices => _notices;

    /// <summary>
    /// The card-wide failure that ended the batch early, or <c>null</c> if it ran to completion.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.AbortingFailure
    public SdCardFailure? AbortingFailure { get; set; }

    /// <summary>The file the batch stopped at, set with <see cref="AbortingFailure"/>.</summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.AbortedOnFile
    public string? AbortedOnFile { get; set; }

    /// <summary>True when the device went away between two files, so there is no failing file to name.</summary>
    public bool DisconnectedMidBatch { get; set; }

    /// <summary>True when the user stopped the batch with the overlay's Cancel (#1252).</summary>
    public bool Cancelled { get; set; }

    /// <summary>Records a file whose import left readings out; other files are ignored.</summary>
    public void RecordIncompleteData(string fileName, SdCardImportResult result)
    {
        if (result.HasIncompleteData)
        {
            _partialFiles.Add((fileName, result.TruncatedFinalRow, result.RowsSkipped));
        }
    }

    /// <summary>Records a note about a file that imported successfully.</summary>
    /// <param name="notice">What the user should know. Deduped, so it must carry no file name.</param>
    /// <param name="fileName">The file to list under the notice, or <c>null</c> to name none.</param>
    public void RecordNotice(string notice, string? fileName = null)
    {
        var index = _notices.FindIndex(n => n.Notice == notice);
        if (index < 0)
        {
            index = _notices.Count;
            _notices.Add((notice, []));
        }

        if (fileName != null)
        {
            _notices[index].Files.Add(fileName);
        }
    }

    /// <summary>Records a file the batch skipped, with what the user should do about it.</summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.RecordSkip
    public void RecordSkip(string fileName, string guidance)
    {
        _skippedFiles.Add(fileName);

        if (!_skipGuidance.Contains(guidance))
        {
            _skipGuidance.Add(guidance);
        }
    }
}
