using Daqifi.Desktop.Loggers;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// What an "Import All" run did, in the terms its completion dialog reports. Accumulated as the
/// batch runs and handed to <see cref="SdCardImportReport.BuildImportAllSummary"/>, which is
/// separated out so the wording can be unit-tested without a dialog or a device.
/// </summary>
// @port: Daqifi.Desktop.ViewModels.ImportAllOutcome
internal sealed class ImportAllOutcome
{
    private readonly List<string> _skippedFiles = [];
    private readonly List<string> _skipGuidance = [];
    private readonly List<(string Notice, List<string> Files)> _notices = [];
    private readonly List<(string Name, bool Truncated, int Skipped)> _partialFiles = [];

    // Independent of whether any samples were recovered. A cut first row is also a skipped file.
    public IReadOnlyList<(string Name, bool Truncated, int Skipped)> PartialFiles => _partialFiles;

    public void RecordIncompleteData(string fileName, SdCardImportResult result)
    {
        if (result.HasIncompleteData)
        {
            _partialFiles.Add((fileName, result.TruncatedFinalRow, result.RowsSkipped));
        }
    }

    /// <summary>How many files the batch started with.</summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.TotalCount
    public int TotalCount { get; init; }

    /// <summary>How many files imported successfully.</summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.ImportedCount
    public int ImportedCount { get; set; }

    /// <summary>How many imported sessions carried at least one substituted timestamp.</summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.TimestampWarningCount
    public int TimestampWarningCount { get; set; }

    /// <summary>
    /// Files that failed for a reason that may be specific to them, in list order. The batch
    /// carried on past each of these, and the user can still retry them individually.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.SkippedFiles
    public IReadOnlyList<string> SkippedFiles => _skippedFiles;

    /// <summary>
    /// The distinct guidance sentences the skipped files produced, in first-seen order. Deduped
    /// so ten empty logs read out their advice once rather than ten times.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.SkipGuidance
    public IReadOnlyList<string> SkipGuidance => _skipGuidance;

    /// <summary>
    /// Things that need saying about files that DID import, in first-seen order and deduped.
    /// Downstream addition: a log some of whose readings were NaN imports fine and still owes the
    /// user a word (#412), which is neither a skip nor a silence.
    /// </summary>
    public IReadOnlyList<(string Notice, List<string> Files)> Notices => _notices;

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

    /// <summary>
    /// The card-wide failure that ended the batch early, or <c>null</c> if it ran to completion.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.AbortingFailure
    public SdCardFailure? AbortingFailure { get; set; }

    /// <summary>The file the batch stopped at, set with <see cref="AbortingFailure"/>.</summary>
    // @port: Daqifi.Desktop.ViewModels.ImportAllOutcome.AbortedOnFile
    public string? AbortedOnFile { get; set; }

    /// <summary>
    /// True when the batch stopped because the device went away mid-run. Port-only: this app
    /// re-checks <c>IDevice.IsConnected</c> on every iteration, which upstream does not, and a
    /// batch cut short that way has no failing file to name.
    /// </summary>
    public bool DisconnectedMidBatch { get; set; }

    /// <summary>True when the user stopped the batch with the overlay's Cancel (#1252).</summary>
    public bool Cancelled { get; set; }

    /// <summary>True when that cancel stopped a download, after which the board can need a reconnect.</summary>
    public bool CancelledDuringDownload { get; set; }

    /// <summary>
    /// Records a file the batch skipped and carried on past.
    /// </summary>
    /// <param name="fileName">The file that failed.</param>
    /// <param name="guidance">What the user should do about it.</param>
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
