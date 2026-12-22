using System.Globalization;
using System.Text;
using Daqifi.Desktop.Loggers;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// What a finished import has to say, in the terms every surface reports it in. Built once and
/// handed to <see cref="DeviceLogsViewModel.ReportImportOutcome"/>, which puts it on both of them.
/// </summary>
/// <param name="Title">The dialog's caption on the desktop head, the notice's heading on the phone.</param>
/// <param name="Message">The sentence(s) the user reads, identical on both heads.</param>
/// <param name="IsFailure">Whether this reports an import that failed.</param>
/// <param name="IsWarning">Whether the outcome is shown as a warning (#1346).</param>
/// <param name="IsCancelled">Whether the user cancelled. The phone's notice is then not green, but the
/// desktop dialog has no warning icon: the user knows what they did.</param>
internal sealed record SdCardOutcome(
    string Title, string Message, bool IsFailure, bool IsWarning = false,
    bool IsCancelled = false);

/// <summary>The texts that the user reads after an import or an export of an SD card log.</summary>
internal static class SdCardImportReport
{
    /// <summary>
    /// How many skipped file names the completion dialog lists before collapsing the rest into a
    /// count. A card carrying dozens of empty logs would otherwise produce a dialog taller than
    /// the screen.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DeviceLogsViewModel.MAX_LISTED_SKIPPED_FILES
    private const int MAX_LISTED_SKIPPED_FILES = 5;

    /// <summary>
    /// Words the end of an Import All. A batch that the device or the card stopped is a warning with
    /// its own title: a user who reads "Import Complete" can format a card that still holds the only
    /// copy of most logs (#1346).
    /// </summary>
    internal static SdCardOutcome DescribeImportAll(ImportAllOutcome outcome)
    {
        var stopped = !outcome.Cancelled && (outcome.DisconnectedMidBatch || outcome.AbortingFailure != null);
        var title = outcome.Cancelled ? "Import Cancelled"
            : stopped ? "Import Stopped"
            : outcome.PartialFiles.Count == 0 ? "Import Complete"
            : outcome.ImportedCount > 0 ? "Partial Import" : "Incomplete Recordings";
        return new SdCardOutcome(title, BuildImportAllSummary(outcome), IsFailure: false,
            IsWarning: stopped, IsCancelled: outcome.Cancelled);
    }

    /// <summary>
    /// Builds the text of the dialog that ends an Import All from what the batch actually did.
    ///
    /// Skipped files are reported as skipped, by name, with the advice that applies to them — not
    /// as a card-wide abort, and not as a bare "N file(s) failed to import." with no way to tell
    /// which. Telling the user to power-cycle the device because one log file was empty sent them
    /// after a fault that was not there and hid the fact that every other file imported fine.
    /// </summary>
    /// <param name="outcome">What the batch imported, skipped, and stopped at.</param>
    /// <returns>The message body shown in the completion dialog.</returns>
    // @port: Daqifi.Desktop.ViewModels.DeviceLogsViewModel.BuildImportAllSummary
    internal static string BuildImportAllSummary(ImportAllOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        var message = new StringBuilder();
        message.Append(CultureInfo.CurrentCulture, $"Imported {outcome.ImportedCount} of {outcome.TotalCount} files.");

        // Why the batch stopped comes directly after the count, before the notes about files (#1346).
        // Import All again would import the kept files a second time, so with a kept file it is not
        // the advice.
        const string importTheRest =
            " The imported files are kept. You can import the remaining files one at a time from the file list.";
        var keptFiles = outcome.ImportedCount > 0 || outcome.PartialFiles.Count > 0;
        if (outcome.Cancelled)
        {
            message.Append("\n\nImport stopped: you cancelled it.").Append(importTheRest);
            if (outcome.CancelledDuringDownload)
            {
                message.Append(CultureInfo.CurrentCulture, $"\n\n{SdCardDownloadCancelledException.ReconnectAdvice}");
            }
        }
        else if (outcome.DisconnectedMidBatch)
        {
            // Say so explicitly, or the user cannot tell that the untouched files were not imported.
            message.Append("\n\nImport stopped early: the device disconnected. Reconnect ");
            message.Append(keptFiles ? "it." + importTheRest : "it and run Import All again.");
        }
        else if (outcome.AbortingFailure != null)
        {
            message.Append(CultureInfo.CurrentCulture,
                $"\n\nImport stopped at {outcome.AbortedOnFile}: {outcome.AbortingFailure.Guidance}");
            message.Append(keptFiles ? importTheRest : string.Empty);
        }

        if (outcome.PartialFiles.Count > 0)
        {
            message.Append("\n\nSome readings were left out. Keep these original files.");
            foreach (var file in outcome.PartialFiles.Take(MAX_LISTED_SKIPPED_FILES))
            {
                message.Append(CultureInfo.CurrentCulture, $"\n  • {file.Name} — ");
                if (file.Truncated)
                {
                    message.Append("incomplete final record");
                }

                if (file.Skipped > 0)
                {
                    if (file.Truncated)
                    {
                        message.Append(", ");
                    }

                    message.Append(CultureInfo.CurrentCulture,
                        $"{file.Skipped:N0} unreadable {(file.Skipped == 1 ? "row" : "rows")}");
                }
            }

            var remaining = outcome.PartialFiles.Count - MAX_LISTED_SKIPPED_FILES;
            if (remaining > 0)
            {
                message.Append(CultureInfo.CurrentCulture, $"\n  • ...and {remaining} more. See the app log for all affected files.");
            }
        }

        if (outcome.SkippedFiles.Count > 0)
        {
            message.Append(CultureInfo.CurrentCulture, $"\n\nSkipped {outcome.SkippedFiles.Count} file(s).");
            message.Append(" You can retry any of them on their own from the file list.");

            foreach (var fileName in outcome.SkippedFiles.Take(MAX_LISTED_SKIPPED_FILES))
            {
                message.Append(CultureInfo.CurrentCulture, $"\n  • {fileName}");
            }

            var undisplayed = outcome.SkippedFiles.Count - MAX_LISTED_SKIPPED_FILES;
            if (undisplayed > 0)
            {
                message.Append(CultureInfo.CurrentCulture, $"\n  • ...and {undisplayed} more");
            }

            // One line per distinct reason: a card holding both an empty log and a corrupt one
            // needs both pieces of advice, but a card holding ten empty logs needs it once.
            foreach (var guidance in outcome.SkipGuidance)
            {
                message.Append(CultureInfo.CurrentCulture, $"\n\n{guidance}");
            }
        }

        // Deduped the same way, but about files that DID import — the batch is not going to name
        // them one by one, and the advice is the same for all of them.
        // Values that are not scaled are the exception (#1345): the user must know which session has them.
        foreach (var (notice, files) in outcome.Notices)
        {
            message.Append(CultureInfo.CurrentCulture, $"\n\n{notice}");
            foreach (var fileName in files.Take(MAX_LISTED_SKIPPED_FILES))
            {
                message.Append(CultureInfo.CurrentCulture, $"\n  • {fileName}");
            }

            if (files.Count > MAX_LISTED_SKIPPED_FILES)
            {
                message.Append(CultureInfo.CurrentCulture, $"\n  • ...and {files.Count - MAX_LISTED_SKIPPED_FILES} more");
            }
        }

        if (outcome.TimestampWarningCount > 0)
        {
            message.Append(CultureInfo.CurrentCulture,
                $"\n\nWarning: {outcome.TimestampWarningCount} file(s) contain samples with no device");
            message.Append(" timestamp; those samples were placed at the session start time, so their");
            message.Append(" time spacing is not meaningful.");
        }

        return message.ToString();
    }

    /// <summary>
    /// Words the outcome of one import that did not throw: a persisted session, or a run that
    /// produced no finished session at all.
    /// </summary>
    /// <remarks>
    /// Pure and <c>static</c> so the wording can be asserted without a device, a dialog or a
    /// dispatcher. That matters more than it looks: the persisted branch is unreachable from a
    /// unit test driving the view model, because <c>AddImportedSession</c> reaches
    /// <c>LoggingManager.Instance</c> through <c>Dispatcher.UIThread.Invoke</c> and this test
    /// project builds no Avalonia lifetime (see <c>DeviceLogsImportBatchTests</c>' remarks). Split
    /// out here, the success sentence is testable; left inline in the command, it was not.
    /// </remarks>
    internal static SdCardOutcome DescribeImport(string fileName, SdCardImportResult result)
    {
        string message;
        if (result.SessionPersisted)
        {
            // Says what landed, not just that something did. A bare "Successfully imported" left
            // the user with no way to tell a full log from one truncated to a handful of samples,
            // and on mobile this sentence is the ONLY confirmation an import ever produced
            // (issue #521) — the desktop head at least writes a row to its session list in view.
            var action = result.HasIncompleteData ? "Partially imported" : "Imported";
            message = $"{action} {fileName} — {result.SamplesImported:N0} " +
                      $"{(result.SamplesImported == 1 ? "sample" : "samples")}";

            // Says what the count counts: one sample per channel per time point (#777).
            message += result.ChannelCount > 0
                ? $" from {result.ChannelCount} {(result.ChannelCount == 1 ? "channel" : "channels")}."
                : ".";

            // A persisted session can still owe the user a word — readings that were NaN
            // and had to be left out of an otherwise good import (#412).
            if (result.OutcomeGuidance.Length > 0)
            {
                message += $"\n\n{result.OutcomeGuidance}";
            }
        }
        else
        {
            // Nothing threw, but no finished session came of it — an empty log, or samples
            // that could not be recorded as a completed session. The importer says which;
            // reporting a successful import here would name a session that is not there, or
            // is there flagged as incomplete.
            message = $"{fileName}: {result.OutcomeGuidance}";
        }

        message += DescribeIncompleteData(result);
        var timestampWarning = result.TimestampQuality.BuildUserWarning();
        if (timestampWarning != null)
        {
            message += $"\n\nWarning: {timestampWarning}";
        }

        // Not IsFailure even when no session was persisted: nothing went wrong with the device or
        // the app, the log simply had nothing in it. Painting it red would have a card of empty
        // logs — what an interrupted recording leaves behind — read as a card of errors.
        var title = result.HasIncompleteData
            ? result.SessionPersisted ? "Partial Import" : "Incomplete Recording"
            : "Import Complete";
        return new SdCardOutcome(title, message, IsFailure: false);
    }

    private static string DescribeIncompleteData(SdCardImportResult result)
    {
        if (!result.HasIncompleteData)
        {
            return string.Empty;
        }

        var warning = result.TruncatedFinalRow
            ? "The recording ends partway through its final set of readings. That incomplete set was left out. "
            : string.Empty;
        if (result.RowsSkipped > 0)
        {
            warning += result.RowsSkipped == 1
                ? "1 row could not be read and was left out. "
                : $"{result.RowsSkipped:N0} rows could not be read and were left out. ";
        }

        return $"\n\n{warning}Keep the original file.";
    }

    /// <summary>
    /// Words an import that threw, from the failure <see cref="SdCardFailureClassifier"/> already
    /// classified. The sentence is <see cref="SdCardFailure.Guidance"/>, unchanged — this method
    /// composes nothing of its own beyond naming the file.
    /// </summary>
    internal static SdCardOutcome DescribeImportFailure(string fileName, SdCardFailure failure) =>
        new("Import Failed", $"Could not import {fileName}.\n\n{failure.Guidance}", IsFailure: true);

    /// <summary>
    /// Words the outcome of a CSV export that did not throw (#334). Pure, so the wording can be
    /// asserted without a device or a dialog (see <see cref="DescribeImport"/>).
    /// </summary>
    /// <param name="fileName">The log on the card.</param>
    /// <param name="destinationName">The full path of the picked file, or its name where it has no path.</param>
    /// <param name="written">Whether the picked file holds the complete CSV.</param>
    /// <param name="result">What the import of the log said, or <c>null</c> when it did not run.</param>
    /// <param name="earlierContentLost">The copy into a file that had content failed, and the
    /// content could not be put back (#943).</param>
    internal static SdCardOutcome DescribeCsvExport(
        string fileName, string destinationName, bool written, SdCardImportResult? result, bool earlierContentLost = false)
    {
        if (result is not { SessionPersisted: true })
        {
            // The import's own sentence names the session list, which a CSV export never touches,
            // so the cases are worded here (review of PR #939).
            if (result is { SamplesImported: > 0 })
            {
                // The samples were read, but the private session could not be finished: a fault on
                // this computer, not on the board or the log.
                return new SdCardOutcome(
                    "Export Failed",
                    $"Could not export {fileName}. Its samples were read, but this computer could not finish processing them, so no CSV was written. " +
                    "Make sure that the computer has free disk space, then try again.",
                    IsFailure: true);
            }

            // Nothing went wrong, the log held nothing to write, so it is not red (see DescribeImport).
            if (result is { HasIncompleteData: true })
            {
                return new SdCardOutcome("Incomplete Recording",
                    $"{fileName} has no usable readings. No CSV was written.{DescribeIncompleteData(result)}",
                    IsFailure: false);
            }
            var why = result is { ReadingsNotScaled: > 0 }
                ? $"The scale expression of the recording gave no valid result for any reading in {fileName}"
                : result is { ReadingsDropped: > 0 }
                ? $"Every reading in {fileName} was NaN (it had no numeric value)"
                : $"{fileName} holds no samples";
            return new SdCardOutcome("Export Complete", $"{why}, so no CSV was written.", IsFailure: false);
        }

        if (earlierContentLost)
        {
            return new SdCardOutcome(
                "Export Failed",
                $"Could not write {destinationName}, and its earlier content could not be put back. " +
                "A copy of the earlier content is kept in the app's temporary files; its location is in the app log.",
                IsFailure: true);
        }

        if (!written)
        {
            return new SdCardOutcome(
                "Export Failed",
                $"Could not write {destinationName}. Nothing was saved. Make sure that the location can be written to and has free space.",
                IsFailure: true);
        }

        var message = $"Exported {fileName} to {destinationName} — {result.SamplesImported:N0} " +
                      $"{(result.SamplesImported == 1 ? "sample" : "samples")}" +
                      (result.ChannelCount > 0
                          ? $" from {result.ChannelCount} {(result.ChannelCount == 1 ? "channel" : "channels")}."
                          : ".");

        // The import's notes apply to the CSV as they do to a session: NaN readings left out, names
        // by position, raw counts (#412, #777, #801). The CSV holds what an import would.
        if (result.OutcomeGuidance.Length > 0)
        {
            message += $"\n\n{result.OutcomeGuidance}";
        }

        message += DescribeIncompleteData(result);
        var timestampWarning = result.TimestampQuality.BuildUserWarning();
        if (timestampWarning != null)
        {
            message += $"\n\nWarning: {timestampWarning}";
        }

        return new SdCardOutcome(result.HasIncompleteData ? "Partial Export" : "Export Complete",
            message, IsFailure: false);
    }
}
