using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.ViewModels;

/// <summary>What the user is told when an import, an export or a delete of an SD card log ends.</summary>
/// <param name="Title">The heading of the desktop dialog and of the phone's notice.</param>
/// <param name="Message">The text that the user reads, the same on both.</param>
/// <param name="IsFailure">Whether it failed.</param>
/// <param name="IsWarning">Whether it is shown as a warning (#1346).</param>
/// <param name="IsCancelled">Whether the user cancelled. The phone's notice is then not green, but the
/// desktop dialog has no warning icon: the user knows what they did.</param>
internal sealed record SdCardOutcome(
    string Title, string Message, bool IsFailure, bool IsWarning = false, bool IsCancelled = false)
{
    /// <summary>The session that the import of a file from the disk made, which the box then offers to open.</summary>
    internal Logger.LoggingSession? ImportedSession { get; init; }

    /// <summary>
    /// Whether the card still has the only copy of something, or no file was written, although nothing failed. The
    /// phone's notice is then not green, but the desktop dialog has no warning icon, as with a cancel.
    /// </summary>
    internal bool IsIncomplete { get; init; }
}

/// <summary>
/// The texts that the user reads after an import or an export of an SD card log. A log with nothing
/// in it is not a failure: an interrupted recording leaves empty logs, and a card of them must not
/// read as a card of errors.
/// </summary>
internal static class SdCardImportReport
{
    /// <summary>A card can hold dozens of empty logs, and their names must not make the dialog taller than the screen.</summary>
    private const int MAX_LISTED_SKIPPED_FILES = 5;

    /// <summary>What the user reads when a file has rows and the app can use none of them.</summary>
    internal const string NotARecording = "The file is damaged, or it is not a DAQiFi recording.";

    /// <summary>Words an import that did not throw, also when it made no finished session.</summary>
    internal static SdCardOutcome DescribeImport(string fileName, SdCardImportResult result)
    {
        var message = result.SessionPersisted
            ? $"{(result.HasIncompleteData ? "Partially imported" : "Imported")} {fileName}{CountAndGuidance(result)}"
            : $"{fileName}: {result.OutcomeGuidance}";
        // No row at all could be read: often another CSV file, picked by mistake.
        var noRowRead = result is { SessionPersisted: false, SamplesImported: 0, ReadingsDropped: 0, ReadingsNotScaled: 0, RowsSkipped: > 0, TruncatedFinalRow: false };
        if (noRowRead) { message += " " + NotARecording; }
        // A user who reads only the title must not look for a session that is not there (#1642).
        var title = result switch
        {
            { SessionPersisted: true } => result.HasIncompleteData ? "Partial Import" : "Import Complete",
            _ when noRowRead => "No Readings Found",
            { HasIncompleteData: true } => "Incomplete Recording",
            { SamplesImported: > 0 } => "Import Not Finished",
            _ => "Nothing to Import",
        };

        return new SdCardOutcome(title, message + IncompleteData(result) + TimestampWarning(result), IsFailure: false)
        {
            IsIncomplete = title is not ("Import Complete" or "Nothing to Import"),
        };
    }

    /// <summary>
    /// Adds the other logs of the same recording to the words of an import. A user who imports only the first log has
    /// the start of the recording, and the title must not say that it is complete. Nor when the app has only a part of
    /// another log: the card then has the only copy of the rest.
    /// </summary>
    /// <param name="outcome">The words for the import.</param>
    /// <param name="first">The log whose import brings all of the recording (<see cref="SdCardLogPart.FirstOf"/>), or null.</param>
    /// <param name="otherParts">The logs of its recording that are not in the same session.</param>
    /// <param name="failure">Why the next log of the recording could not be downloaded, or null.</param>
    internal static SdCardOutcome WithPartsToImport(
        SdCardOutcome outcome, SdCardFile? first, IReadOnlyList<SdCardFile> otherParts, SdCardFailure? failure = null)
    {
        var open = otherParts.Where(part => !part.IsImported).ToList();
        if (open.Count == 0) { return outcome; }

        var missing = open.Where(part => !part.IsImportedWithDataLeftOut).ToList();
        var partly = open.Where(part => part.IsImportedWithDataLeftOut).Select(part => part.DisplayName).ToList();
        var message = outcome.Message;
        if (missing.Count > 0)
        {
            // The import of the first log takes the others with it, and then it is one recording.
            message += "\n\n" + (failure is null ? "" : CouldNotGet(missing[0].DisplayName, failure) + "\n\n")
                + OtherParts(missing, first is null
                    ? $"To have all of it, import {(missing.Count == 1 ? "this log" : "these logs")} too:"
                    : $"To have all of it in one recording, import {first.DisplayName}. Not in the app now:");
        }
        if (partly.Count > 0) { message += "\n\nOf the same recording, " + AlreadyPartlyImported(partly); }

        return outcome with
        {
            Title = outcome.Title != "Import Complete" ? outcome.Title : missing.Count > 0 ? "More Logs to Import" : "Partial Import",
            Message = message,
            IsIncomplete = true,
        };
    }

    /// <summary>As <see cref="WithPartsToImport"/>, for the CSV of one log. The app does not know which other logs the user exported.</summary>
    /// <param name="outcome">The words for the export.</param>
    /// <param name="parts">The logs of its recording that are not in the same CSV.</param>
    internal static SdCardOutcome WithPartsToExport(SdCardOutcome outcome, IReadOnlyList<SdCardFile> parts) =>
        parts.Count == 0 || outcome.IsFailure
            ? outcome
            : outcome with { Message = $"{outcome.Message}\n\n{OtherParts(parts, "Each log needs its own CSV:")}" };

    /// <summary>Words a CSV export that wrote nothing, because a later log of the recording could not be downloaded.</summary>
    /// <param name="fileName">The log that the user exported.</param>
    /// <param name="part">The log that failed.</param>
    /// <param name="failure">Why it failed.</param>
    internal static SdCardOutcome DescribeCsvExportWithoutALaterPart(string fileName, string part, SdCardFailure failure) =>
        new("Export Failed",
            $"Could not export all of {fileName}, so no CSV was saved.\n\n{CouldNotGet(part, failure)}\n\n" +
            $"If {part} cannot be read, import {fileName}. The app then keeps the logs before it, and you can export them from Logged Data.",
            IsFailure: true);

    private static string CouldNotGet(string part, SdCardFailure failure) => $"The app could not get {part}. {failure.Guidance}";

    private static string OtherParts(IReadOnlyList<SdCardFile> parts, string advice) =>
        $"This recording has {parts.Count} more {(parts.Count == 1 ? "log" : "logs")} on the SD card. {advice}"
        + Listed(parts.Select(part => part.DisplayName), parts.Count);

    /// <summary>Words an import that threw.</summary>
    /// <param name="fileName">The log on the card.</param>
    /// <param name="failure">Why it failed.</param>
    /// <param name="kept">The part of the log that is in the list of sessions now, or <c>null</c>.</param>
    internal static SdCardOutcome DescribeImportFailure(string fileName, SdCardFailure failure, KeptImport? kept = null) =>
        new("Import Failed", $"Could not import {(kept is null ? "" : "all of ")}{fileName}.\n\n{WithKeptPart(failure.Guidance, kept)}", IsFailure: true);

    /// <summary>
    /// <paramref name="message"/> and, when a part of the log is saved, how much and where (#1478). It does not say
    /// that the part is the start of the log: the digital channels of a log can be written after all its other samples.
    /// </summary>
    internal static string WithKeptPart(string message, KeptImport? kept) => kept is null
        ? message
        : $"A part of this log is saved ({kept.Amount}). It is in Logged Data, marked as an incomplete import.\n\n"
          + message.Replace(SdCardFailureClassifier.SAMPLES_MAY_REMAIN, string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// What to tell the user after a cancel, or <c>null</c> when nothing of the log is left, as it should be. Puts what the
    /// database did not remove in the list of sessions, where the user can delete it.
    /// </summary>
    internal static SdCardOutcome? DescribeCancelledImport(string fileName, Exception cancel, UiThread uiThread, IAppLogger logger)
    {
        if (KeptImport.Of(cancel) is not { } kept) { return null; }

        var isListed = KeptImport.AddToList(cancel, uiThread, logger) is not null;
        var where = !isListed
            ? "Start the app again, and then delete it in Logged Data."
            : "It is in Logged Data, where you can delete it.";
        return new("Import Cancelled", $"The app could not remove the part of {fileName} that was already imported ({kept.Amount}). {where}", IsFailure: true)
        {
            ImportedSession = isListed ? kept.Session : null,
        };
    }

    /// <summary>Words a CSV export that did not throw (#334).</summary>
    /// <param name="fileName">The log on the card.</param>
    /// <param name="destinationName">The full path of the picked file, or its name where it has no path.</param>
    /// <param name="written">Whether the picked file holds the complete CSV.</param>
    /// <param name="result">What the import of the log said, or <c>null</c> when it did not run.</param>
    /// <param name="earlierContentLost">The copy into a file that had content failed, and the
    /// content could not be put back (#943).</param>
    /// <param name="onPhone">True on a phone: a text then names the phone, not a computer.</param>
    internal static SdCardOutcome DescribeCsvExport(
        string fileName, string destinationName, bool written, SdCardImportResult? result, bool earlierContentLost = false,
        bool onPhone = false)
    {
        if (result is not { SessionPersisted: true })
        {
            return DescribeExportOfNothing(fileName, result, onPhone);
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

        return new SdCardOutcome(
            result.HasIncompleteData ? "Partial Export" : "Export Complete",
            $"Exported {fileName} to {destinationName}{CountAndGuidance(result)}{IncompleteData(result)}{TimestampWarning(result)}",
            IsFailure: false) { IsIncomplete = result.HasIncompleteData };
    }

    /// <summary>
    /// The import's own guidance names the session list, which an export does not touch, so these
    /// cases have their own words.
    /// </summary>
    private static SdCardOutcome DescribeExportOfNothing(string fileName, SdCardImportResult? result, bool onPhone) => result switch
    {
        // The samples were read, but the private session could not be finished: a fault on this
        // computer, not on the board or the log.
        { SamplesImported: > 0 } => new SdCardOutcome(
            "Export Failed",
            $"Could not export {fileName}. Its samples were read, but this {(onPhone ? "phone" : "computer")} could not finish processing them, so no CSV was written. " +
            $"Make sure that the {(onPhone ? "phone has free storage" : "computer has free disk")} space, then try again.",
            IsFailure: true),
        { TruncatedFinalRow: true } or { RowsSkipped: > 0 } => new SdCardOutcome(
            "Incomplete Recording",
            $"{fileName} has no usable readings. No CSV was written.{IncompleteData(result)}",
            IsFailure: false) { IsIncomplete = true },
        { ReadingsNotScaled: > 0 } =>
            NoCsv($"The scale expression of the recording gave no valid result for any reading in {fileName}", result),
        { ReadingsDropped: > 0 } => NoCsv($"Every reading in {fileName} was NaN (it had no numeric value)", result),
        _ => NoCsv($"{fileName} holds no samples", result),
    };

    /// <summary>Not "Export Complete": a user who reads only the title would look for a CSV, or erase the only copy.</summary>
    private static SdCardOutcome NoCsv(string why, SdCardImportResult? result) =>
        new("No CSV Written", $"{why}, so no CSV was written.{(result is null ? "" : IncompleteData(result))}", IsFailure: false) { IsIncomplete = true };

    /// <summary>
    /// How much data there is, so that the user can tell a full log from one with a few samples (#521),
    /// and then the notes of the import. The count is one sample per channel per time point, thus
    /// the number of channels (#777).
    /// </summary>
    private static string CountAndGuidance(SdCardImportResult result)
    {
        var samples = $"{result.SamplesImported:N0} {(result.SamplesImported == 1 ? "sample" : "samples")}";
        var channels = result.ChannelCount > 0
            ? $" from {result.ChannelCount} {(result.ChannelCount == 1 ? "channel" : "channels")}"
            : string.Empty;
        var guidance = result.OutcomeGuidance.Length > 0 ? $"\n\n{result.OutcomeGuidance}" : string.Empty;
        return $" — {samples}{channels}.{guidance}";
    }

    private static string IncompleteData(SdCardImportResult result)
    {
        if (!result.HasIncompleteData) { return string.Empty; }

        var cut = result.TruncatedFinalRow
            ? "The recording ends partway through its final set of readings. That incomplete set was left out. "
            : string.Empty;
        var skipped = result.RowsSkipped switch
        {
            <= 0 => string.Empty,
            1 => "1 row could not be read and was left out. ",
            _ => $"{result.RowsSkipped:N0} rows could not be read and were left out. ",
        };
        return $"\n\n{cut}{skipped}Keep the original file.";
    }

    private static string TimestampWarning(SdCardImportResult result) =>
        result.TimestampQuality.BuildUserWarning() is { } warning ? $"\n\nWarning: {warning}" : string.Empty;

    /// <summary>
    /// Words the end of an Import All. A batch that the device or the card stopped is a warning with
    /// its own title: a user who reads "Import Complete" can format a card that still holds the only
    /// copy of most logs (#1346).
    /// </summary>
    internal static SdCardOutcome DescribeImportAll(ImportAllOutcome outcome)
    {
        if (outcome is { TotalCount: 0, AlreadyPartlyImported.Count: 0, AlreadyImportedCount: > 0 and var all })
        {
            return new SdCardOutcome(
                "Nothing to Import",
                $"{(all == 1 ? "The file is" : $"All {all} files are")} already imported. To import a file again, use the Import button on its row.",
                IsFailure: false);
        }

        if (outcome is { TotalCount: 0, AlreadyPartlyImported.Count: > 0 })
        {
            var complete = outcome.AlreadyImportedCount switch
            {
                0 => string.Empty,
                1 => "1 file is already imported.\n\n",
                var count => $"{count} files are already imported.\n\n",
            };
            return new SdCardOutcome("Nothing to Import", complete + AlreadyPartlyImported(outcome.AlreadyPartlyImported), IsFailure: false) { IsIncomplete = true };
        }

        var stopped = !outcome.Cancelled && (outcome.DisconnectedMidBatch || outcome.AbortingFailure != null);
        var title = outcome.Cancelled ? "Import Cancelled"
            : stopped ? "Import Stopped"
            : TitleOfAllFilesTried(outcome);
        return new SdCardOutcome(title, BuildImportAllSummary(outcome), IsFailure: false,
            IsWarning: stopped, IsCancelled: outcome.Cancelled) { IsIncomplete = title != "Import Complete" };
    }

    /// <summary>
    /// "Import Complete" only when the app has all of each file. With one file skipped, or with a file that was
    /// imported only in part, now or earlier, the card still has the only copy of something.
    /// </summary>
    private static string TitleOfAllFilesTried(ImportAllOutcome outcome)
    {
        if (outcome.ImportedCount == 0 && outcome.KeptParts.Count == 0)
        {
            if (outcome.PartialFiles.Count > 0) { return "Incomplete Recordings"; }
            if (outcome.SkippedFiles.Count > 0) { return "No Files Imported"; }
        }

        var hasAll = outcome is { PartialFiles.Count: 0, SkippedFiles.Count: 0, KeptParts.Count: 0, AlreadyPartlyImported.Count: 0 };
        return hasAll ? "Import Complete" : "Partial Import";
    }

    /// <summary>
    /// The text that ends an Import All. A skipped file is named with the advice for it: it is not a
    /// fault of the card, and the other files imported.
    /// </summary>
    internal static string BuildImportAllSummary(ImportAllOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        // Why the batch stopped comes directly after the count, before the notes about files (#1346).
        var alreadyImported = outcome.AlreadyImportedCount switch
        {
            0 => string.Empty,
            1 => " Skipped 1 file that is already imported.",
            var count => $" Skipped {count} files that are already imported.",
        };
        List<string> paragraphs =
            [$"Imported {outcome.ImportedCount} of {outcome.TotalCount} files.{alreadyImported}", .. WhyItStopped(outcome)];

        if (outcome.AlreadyPartlyImported.Count > 0) { paragraphs.Add(AlreadyPartlyImported(outcome.AlreadyPartlyImported)); }

        if (outcome.PartialFiles.Count > 0)
        {
            paragraphs.Add("Some readings were left out. Keep these original files." + Listed(
                outcome.PartialFiles.Select(file => $"{file.Name} — {LeftOut(file.Result)}"),
                outcome.PartialFiles.Count,
                ". See the app log for all affected files."));
        }

        if (outcome.SkippedFiles.Count > 0)
        {
            paragraphs.Add($"Skipped {outcome.SkippedFiles.Count} file(s). You can retry any of them on their own from the file list." +
                           Listed(outcome.SkippedFiles, outcome.SkippedFiles.Count));
            paragraphs.AddRange(outcome.SkipGuidance);
        }

        if (outcome.KeptParts.Count > 0)
        {
            paragraphs.Add("A part of each of these logs is saved. It is in Logged Data, marked as an incomplete import." +
                           Listed(outcome.KeptParts.Select(part => $"{part.Name} — {part.Amount}"), outcome.KeptParts.Count));
        }

        paragraphs.AddRange(outcome.Notices.Select(note => note.Notice + Listed(note.Files, note.Files.Count)));

        if (outcome.TimestampWarningCount > 0)
        {
            paragraphs.Add($"Warning: {outcome.TimestampWarningCount} file(s) contain samples with no device timestamp; " +
                           "those samples were placed at the session start time, so their time spacing is not meaningful.");
        }

        return string.Join("\n\n", paragraphs);
    }

    /// <summary>
    /// The files that were left out and are not in the app completely. It must not read as "already imported":
    /// the user can then erase the only copy of the rest.
    /// </summary>
    private static string AlreadyPartlyImported(IReadOnlyList<string> files)
    {
        return (files.Count == 1
                   ? "1 file is only partially imported, because some of its readings cannot be used. Keep the original file. "
                   : $"{files.Count} files are only partially imported, because some of their readings cannot be used. Keep these original files. ")
               + "To try again, use the Import button on the row." + Listed(files, files.Count);
    }

    private static IEnumerable<string> WhyItStopped(ImportAllOutcome outcome)
    {
        // Import All again would import a kept file with no time in its name a second time (#1286), so
        // with a kept file it is not the advice.
        const string importTheRest =
            " The imported files are kept. You can import the remaining files one at a time from the file list.";
        var keptFiles = outcome.ImportedCount > 0 || outcome.PartialFiles.Count > 0;

        if (outcome.Cancelled)
        {
            yield return "Import stopped: you cancelled it." + importTheRest;
        }
        else if (outcome.DisconnectedMidBatch)
        {
            yield return "Import stopped early: the device disconnected. Reconnect it" +
                         (keptFiles ? "." + importTheRest : " and run Import All again.");
        }
        else if (outcome.AbortingFailure is { } failure)
        {
            yield return $"Import stopped at {outcome.AbortedOnFile}: {failure.Guidance}{(keptFiles ? importTheRest : string.Empty)}";
        }
    }

    private static string LeftOut(SdCardImportResult result)
    {
        return string.Join(", ", new[]
        {
            result.TruncatedFinalRow ? "incomplete final record" : null,
            result.RowsSkipped > 0 ? $"{result.RowsSkipped:N0} unreadable {(result.RowsSkipped == 1 ? "row" : "rows")}" : null,
            result.ReadingsNotScaled > 0 ? $"{Readings(result.ReadingsNotScaled)} that could not be scaled" : null,
            result.ReadingsInOtherUnit > 0 ? $"{Readings(result.ReadingsInOtherUnit)} in another unit" : null,
        }.OfType<string>());

        static string Readings(long count) => $"{count:N0} {(count == 1 ? "reading" : "readings")}";
    }

    /// <summary>The first few of <paramref name="lines"/>, one on each line, and how many more there are.</summary>
    private static string Listed(IEnumerable<string> lines, int count, string afterMore = "") =>
        string.Concat(lines.Take(MAX_LISTED_SKIPPED_FILES).Select(line => $"\n  • {line}")) +
        (count > MAX_LISTED_SKIPPED_FILES ? $"\n  • ...and {count - MAX_LISTED_SKIPPED_FILES} more{afterMore}" : string.Empty);
}
