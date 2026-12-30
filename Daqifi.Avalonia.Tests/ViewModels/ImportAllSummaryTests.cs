using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Tests for <see cref="SdCardImportReport.BuildImportAllSummary"/>, the text of the dialog that
/// closes an "Import All" run.
///
/// It used to say "N file(s) failed to import." and nothing else — no names, and guidance only in
/// the case where nothing at all imported. A user with sixty logs on a card and three bad ones had
/// no way to find out which three, and no advice about them. The wording is separated from the
/// view model so it can be asserted without a dialog or a device.
/// </summary>
public class ImportAllSummaryTests
{
    private static SdCardFailure Failure(string guidance) =>
        new(SdCardState.Error, "status", guidance, IsExpectedDeviceCondition: true, IsCardUnavailable: true);

    [Fact]
    public void A_clean_run_says_only_what_it_imported()
    {
        var summary = SdCardImportReport.BuildImportAllSummary(
            new ImportAllOutcome { TotalCount = 4, ImportedCount = 4 });

        Assert.Equal("Imported 4 of 4 files.", summary);
    }

    /// <summary>The count of the logs that are already imported (#1286) comes before the reason for a stop.</summary>
    [Theory]
    [InlineData(1, "Imported 0 of 4 files. Skipped 1 file that is already imported.")]
    [InlineData(82, "Imported 0 of 4 files. Skipped 82 files that are already imported.")]
    public void The_files_that_are_already_imported_are_counted(int count, string expected)
    {
        var outcome = new ImportAllOutcome { TotalCount = 4, AlreadyImportedCount = count, DisconnectedMidBatch = true };

        var report = SdCardImportReport.DescribeImportAll(outcome);

        Assert.StartsWith(expected + "\n\nImport stopped early", report.Message, StringComparison.Ordinal);
        Assert.Equal("Import Stopped", report.Title);
    }

    [Theory]
    [InlineData(1, "The file is already imported.")]
    [InlineData(82, "All 82 files are already imported.")]
    public void With_nothing_left_to_import_the_report_says_so(int count, string expected)
    {
        var report = SdCardImportReport.DescribeImportAll(new ImportAllOutcome { TotalCount = 0, AlreadyImportedCount = count });

        Assert.Equal("Nothing to Import", report.Title);
        Assert.Equal(expected + " To import a file again, use the Import button on its row.", report.Message);
        Assert.False(report.IsFailure || report.IsWarning);
    }

    /// <summary>A user who reads "all files are already imported" can erase the only copy of the readings that were left out.</summary>
    [Fact]
    public void Files_that_are_only_partly_imported_are_never_counted_as_imported()
    {
        const string Keep = "2 files are only partially imported, because some of their readings cannot be used. Keep these original files. "
            + "To try again, use the Import button on the row.\n  • a.bin\n  • b.bin";

        var nothing = SdCardImportReport.DescribeImportAll(
            new ImportAllOutcome { AlreadyImportedCount = 7, AlreadyPartlyImported = ["a.bin", "b.bin"] });
        var mixed = SdCardImportReport.DescribeImportAll(
            new ImportAllOutcome { TotalCount = 1, ImportedCount = 1, AlreadyImportedCount = 7, AlreadyPartlyImported = ["a.bin", "b.bin"] });

        Assert.Equal(("Nothing to Import", "7 files are already imported.\n\n" + Keep), (nothing.Title, nothing.Message));
        Assert.Equal("Imported 1 of 1 files. Skipped 7 files that are already imported.\n\n" + Keep, mixed.Message);
    }

    /// <summary>
    /// A file can import successfully and still owe the user a word — readings that were NaN and
    /// had to be left out (#412). That is not a skip: the file imported and is counted, so it gets
    /// its own line rather than inflating the skip list. Deduped like the skip advice, since the
    /// same sentence applies to every file it happened to.
    /// </summary>
    [Fact]
    public void A_file_that_imported_but_left_something_to_do_says_so_once()
    {
        var outcome = new ImportAllOutcome { TotalCount = 2, ImportedCount = 2 };
        outcome.RecordNotice("some readings were left out");
        outcome.RecordNotice("some readings were left out");

        var summary = SdCardImportReport.BuildImportAllSummary(outcome);

        Assert.Contains("Imported 2 of 2 files.", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Skipped", summary, StringComparison.Ordinal);
        Assert.Equal(
            "Imported 2 of 2 files.\n\nsome readings were left out",
            summary);
    }

    /// <summary>
    /// Values with no scale look like scaled ones, so the summary names their logs (review of
    /// PR #1350), with the limit that the other lists have.
    /// </summary>
    [Fact]
    public void A_notice_about_scaling_names_its_files()
    {
        var outcome = new ImportAllOutcome { TotalCount = 8, ImportedCount = 8 };
        outcome.RecordNotice("other");
        for (var i = 1; i <= 7; i++)
        {
            outcome.RecordNotice("not scaled", $"LOG_{i}.bin");
        }

        Assert.Equal(
            "Imported 8 of 8 files.\n\nother\n\nnot scaled\n  • LOG_1.bin\n  • LOG_2.bin\n  • LOG_3.bin" +
            "\n  • LOG_4.bin\n  • LOG_5.bin\n  • ...and 2 more",
            SdCardImportReport.BuildImportAllSummary(outcome));
    }

    [Fact]
    public void Partial_files_are_identified_individually_without_repeating_the_warning()
    {
        var outcome = new ImportAllOutcome { TotalCount = 4, ImportedCount = 4 };
        void Add(string name, bool cut, int skipped) =>
            outcome.RecordIncompleteData(name, new SdCardImportResult
            {
                Session = new LoggingSession(),
                SessionPersisted = true,
                SamplesImported = 12,
                TimestampQuality = new ImportTimestampQuality(),
                TruncatedFinalRow = cut,
                RowsSkipped = skipped,
                OutcomeGuidance = string.Empty,
            });
        Add("clean.csv", false, 0);
        Add("short.csv", true, 0);
        Add("interrupted.csv", true, 1);
        Add("bad.csv", false, 5);

        var summary = SdCardImportReport.BuildImportAllSummary(outcome);

        Assert.Contains("Imported 4 of 4 files.", summary);
        Assert.DoesNotContain("clean.csv", summary);
        Assert.Equal(1, CountOccurrences(summary, "Keep these original files"));
        Assert.Contains("short.csv — incomplete final record", summary);
        Assert.Contains("interrupted.csv — incomplete final record, 1 unreadable row", summary);
        Assert.Contains("bad.csv — 5 unreadable rows", summary);
        Assert.DoesNotContain("Skipped", summary);
    }

    [Fact]
    public void Skipped_files_are_named()
    {
        var outcome = new ImportAllOutcome { TotalCount = 3, ImportedCount = 1 };
        outcome.RecordSkip("LOG_0002.bin", "advice A");
        outcome.RecordSkip("LOG_0003.bin", "advice A");

        var summary = SdCardImportReport.BuildImportAllSummary(outcome);

        Assert.Contains("Imported 1 of 3 files.", summary, StringComparison.Ordinal);
        Assert.Contains("Skipped 2 file(s).", summary, StringComparison.Ordinal);
        Assert.Contains("LOG_0002.bin", summary, StringComparison.Ordinal);
        Assert.Contains("LOG_0003.bin", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Identical_advice_is_given_once_and_distinct_advice_once_each()
    {
        // Ten empty logs need their sentence once; a card holding an empty log and a corrupt one
        // needs both sentences.
        var outcome = new ImportAllOutcome { TotalCount = 4, ImportedCount = 1 };
        outcome.RecordSkip("a.bin", "advice A");
        outcome.RecordSkip("b.bin", "advice A");
        outcome.RecordSkip("c.bin", "advice B");

        var summary = SdCardImportReport.BuildImportAllSummary(outcome);

        Assert.Equal(1, CountOccurrences(summary, "advice A"));
        Assert.Equal(1, CountOccurrences(summary, "advice B"));
        Assert.Equal(["advice A", "advice B"], outcome.SkipGuidance);
    }

    [Fact]
    public void A_long_list_of_skipped_files_is_capped_and_the_rest_counted()
    {
        var outcome = new ImportAllOutcome { TotalCount = 20, ImportedCount = 8 };
        for (var i = 0; i < 12; i++)
        {
            outcome.RecordSkip($"LOG_{i:D4}.bin", "advice");
        }

        var summary = SdCardImportReport.BuildImportAllSummary(outcome);

        Assert.Contains("LOG_0004.bin", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("LOG_0005.bin", summary, StringComparison.Ordinal);
        Assert.Contains("...and 7 more", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_stopped_by_a_card_wide_failure_names_the_file_it_stopped_at()
    {
        var outcome = new ImportAllOutcome
        {
            TotalCount = 9,
            ImportedCount = 2,
            AbortingFailure = Failure("power-cycle the device"),
            AbortedOnFile = "LOG_0003.bin",
        };

        var summary = SdCardImportReport.BuildImportAllSummary(outcome);

        Assert.Contains("Import stopped at LOG_0003.bin: power-cycle the device", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_cut_short_by_a_disconnect_says_so_instead_of_reading_as_complete()
    {
        // Port-only: this app re-checks IsConnected every iteration, so a disconnect has no
        // failing file to name. Without this line the dialog would look like a finished run.
        var outcome = new ImportAllOutcome
        {
            TotalCount = 9,
            ImportedCount = 2,
            DisconnectedMidBatch = true,
        };

        var summary = SdCardImportReport.BuildImportAllSummary(outcome);

        Assert.Contains("the device disconnected", summary, StringComparison.Ordinal);
    }

    /// <summary>
    /// Import All starts at the first file and makes a session of each, so it is the advice only when
    /// nothing was kept (review of PR #1348). A partial file is kept too.
    /// </summary>
    [Theory]
    [InlineData(true, 2, false, true)]
    [InlineData(true, 0, true, true)]
    [InlineData(true, 0, false, false)]
    [InlineData(false, 2, false, true)]
    [InlineData(false, 0, false, false)]
    public void After_a_stop_the_advice_does_not_import_the_kept_files_again(
        bool disconnected, int imported, bool partialFile, bool oneAtATime)
    {
        var outcome = new ImportAllOutcome { TotalCount = 9, ImportedCount = imported, DisconnectedMidBatch = disconnected };
        if (!disconnected)
        {
            outcome.AbortingFailure = Failure("Reconnect the device and try again.");
            outcome.AbortedOnFile = "LOG_0003.bin";
        }

        if (partialFile)
        {
            outcome.RecordIncompleteData("LOG_0001.bin", new SdCardImportResult
            {
                Session = new LoggingSession(),
                SessionPersisted = true,
                SamplesImported = 12,
                TimestampQuality = new ImportTimestampQuality(),
                RowsSkipped = 1,
                OutcomeGuidance = string.Empty,
            });
        }

        var summary = SdCardImportReport.BuildImportAllSummary(outcome);

        Assert.Equal(disconnected && !oneAtATime, summary.Contains("Import All again", StringComparison.Ordinal));
        Assert.Equal(oneAtATime, summary.Contains("remaining files one at a time", StringComparison.Ordinal));
    }

    [Fact]
    public void A_disconnect_wins_over_a_card_wide_failure_it_caused()
    {
        // The disconnect is the cause; reporting both would give the user two explanations for
        // one event, one of which points at the SD card.
        var outcome = new ImportAllOutcome
        {
            TotalCount = 9,
            ImportedCount = 2,
            DisconnectedMidBatch = true,
            AbortingFailure = Failure("power-cycle the device"),
            AbortedOnFile = "LOG_0003.bin",
        };

        var summary = SdCardImportReport.BuildImportAllSummary(outcome);

        Assert.Contains("the device disconnected", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Import stopped at", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Substituted_timestamps_are_reported_for_the_batch_too()
    {
        var outcome = new ImportAllOutcome
        {
            TotalCount = 5,
            ImportedCount = 5,
            TimestampWarningCount = 2,
        };

        var summary = SdCardImportReport.BuildImportAllSummary(outcome);

        Assert.Contains("2 file(s) contain samples with no device timestamp", summary, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1252: a batch the user cancelled says so and says that the files it imported are kept,
    /// and does not tell the user to run IMPORT ALL again, which would import them a second time.
    /// </summary>
    [Fact]
    public void A_cancelled_batch_keeps_its_imported_files_and_says_so()
    {
        var outcome = new ImportAllOutcome { TotalCount = 5, ImportedCount = 2, Cancelled = true };

        var summary = SdCardImportReport.BuildImportAllSummary(outcome);

        Assert.StartsWith("Imported 2 of 5 files.", summary, StringComparison.Ordinal);
        Assert.Contains("you cancelled it. The imported files are kept.", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Import All again", summary, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1346: a batch that lost its device after 5 of 87 files had the title "Import Complete". Each
    /// end has its own title, and only a batch that the device or the card stopped is a warning. A
    /// stop wins over partial files, whose list stays in the text.
    /// </summary>
    [Theory]
    [InlineData("complete", false, "Import Complete", false)]
    [InlineData("complete", true, "Partial Import", false)]
    [InlineData("cancelled", false, "Import Cancelled", false)]
    [InlineData("cancelled", true, "Import Cancelled", false)]
    [InlineData("failure", false, "Import Stopped", true)]
    [InlineData("failure", true, "Import Stopped", true)]
    [InlineData("disconnected", false, "Import Stopped", true)]
    [InlineData("disconnected", true, "Import Stopped", true)]
    public void Each_end_of_a_batch_has_its_own_title(string end, bool partialFile, string title, bool isWarning)
    {
        var described = SdCardImportReport.DescribeImportAll(BatchThatEnded(end, partialFile));

        Assert.Equal(title, described.Title);
        Assert.Equal(isWarning, described.IsWarning);
        Assert.False(described.IsFailure);
    }

    /// <summary>
    /// #1346: the reason was the last paragraph, below a note about channel names. It now comes
    /// directly after the count, before every note about files.
    /// </summary>
    [Theory]
    [InlineData("cancelled", "Import stopped: you cancelled it.")]
    [InlineData("failure", "Import stopped at LOG_0006.bin: reconnect the device")]
    [InlineData("disconnected", "Import stopped early: the device disconnected.")]
    public void The_reason_for_a_stop_is_the_second_paragraph(string end, string reason)
    {
        var outcome = BatchThatEnded(end, partialFile: true);
        outcome.RecordSkip("LOG_0002.bin", "advice A");
        outcome.RecordNotice("a note about channel names");
        outcome.TimestampWarningCount = 1;

        var paragraphs = SdCardImportReport.BuildImportAllSummary(outcome).Split("\n\n");

        Assert.Equal("Imported 5 of 87 files.", paragraphs[0]);
        Assert.StartsWith(reason, paragraphs[1], StringComparison.Ordinal);
        Assert.Contains("a note about channel names", paragraphs[2..]);
        Assert.StartsWith("Warning: 1 file(s)", paragraphs[^1], StringComparison.Ordinal);
    }

    private static ImportAllOutcome BatchThatEnded(string end, bool partialFile)
    {
        var outcome = new ImportAllOutcome { TotalCount = 87, ImportedCount = 5 };
        switch (end)
        {
            case "cancelled":
                outcome.Cancelled = true;
                break;
            case "failure":
                outcome.AbortingFailure = Failure("reconnect the device");
                outcome.AbortedOnFile = "LOG_0006.bin";
                break;
            case "disconnected":
                outcome.DisconnectedMidBatch = true;
                break;
        }

        if (partialFile)
        {
            outcome.RecordIncompleteData("LOG_0001.bin", new SdCardImportResult
            {
                Session = new LoggingSession(),
                SessionPersisted = true,
                SamplesImported = 12,
                TimestampQuality = new ImportTimestampQuality(),
                RowsSkipped = 1,
                OutcomeGuidance = string.Empty,
            });
        }

        return outcome;
    }

    [Fact]
    public void BuildImportAllSummary_rejects_a_null_outcome()
    {
        Assert.Throws<ArgumentNullException>(() => SdCardImportReport.BuildImportAllSummary(null!));
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}
