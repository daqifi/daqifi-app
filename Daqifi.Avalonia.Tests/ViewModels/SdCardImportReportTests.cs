using System.Globalization;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The exact text and heading that the user reads after an import or an export of an SD card log.
/// <see cref="ImportAllSummaryTests"/> and <see cref="DeviceLogsImportOutcomeTests"/> say why each
/// text is as it is; this table finds any change of a text.
/// </summary>
public sealed class SdCardImportReportTests : IDisposable
{
    private const string Partial = "\n\nThe recording ends partway through its final set of readings. That incomplete set was left out. " +
                                   "1,200 rows could not be read and were left out. Keep the original file.";

    private const string NoTime = "\n\nWarning: This file does not contain usable per-sample timestamps, so every imported sample shares one " +
                                  "timestamp and the session's time axis will be flat. Older device firmware may not record timestamps in SD card logs.";

    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

    public SdCardImportReportTests() => CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

    public void Dispose() => CultureInfo.CurrentCulture = _culture;

    public static TheoryData<string, string, string> Imports => new()
    {
        { "1 sample", "Import Complete", "Imported a.bin — 1 sample from 1 channel." },
        { "many samples", "Import Complete", "Imported a.bin — 1,234 samples from 3 channels." },
        { "channels not known", "Import Complete", "Imported a.bin — 1,234 samples." },
        { "guidance", "Import Complete", "Imported a.bin — 1,234 samples from 3 channels.\n\nadvice" },
        { "everything", "Partial Import", $"Partially imported a.bin — 1,234 samples from 3 channels.\n\nadvice{Partial}{NoTime}" },
        { "1 row skipped", "Partial Import",
            "Partially imported a.bin — 1,234 samples from 3 channels.\n\n1 row could not be read and was left out. Keep the original file." },
        { "some not scaled", "Partial Import",
            "Partially imported a.bin — 1,234 samples from 3 channels.\n\nadvice\n\nKeep the original file." },
        { "empty", "Nothing to Import", "a.bin: advice" },
        { "all incomplete", "Incomplete Recording", $"a.bin: advice{Partial}" },
        { "all not a number", "Nothing to Import", "a.bin: advice" },
        { "all not scaled", "Incomplete Recording", "a.bin: advice\n\nKeep the original file." },
        { "not finished", "Import Not Finished", "a.bin: advice" },
    };

    [Theory]
    [MemberData(nameof(Imports))]
    public void An_import_says(string log, string title, string message)
    {
        var outcome = SdCardImportReport.DescribeImport("a.bin", Result(log)!);

        Assert.Equal((title, message), (outcome.Title, outcome.Message));
        Assert.Equal(title is not ("Import Complete" or "Nothing to Import"), outcome.IsIncomplete);
        Assert.False(outcome.IsFailure || outcome.IsWarning || outcome.IsCancelled);
    }

    public static TheoryData<string, string, string> Exports => new()
    {
        { "1 sample", "Export Complete", "Exported a.bin to a.csv — 1 sample from 1 channel." },
        { "many samples", "Export Complete", "Exported a.bin to a.csv — 1,234 samples from 3 channels." },
        { "channels not known", "Export Complete", "Exported a.bin to a.csv — 1,234 samples." },
        { "guidance", "Export Complete", "Exported a.bin to a.csv — 1,234 samples from 3 channels.\n\nadvice" },
        { "everything", "Partial Export", $"Exported a.bin to a.csv — 1,234 samples from 3 channels.\n\nadvice{Partial}{NoTime}" },
        { "not run", "No CSV Written", "a.bin holds no samples, so no CSV was written." },
        { "empty", "No CSV Written", "a.bin holds no samples, so no CSV was written." },
        { "all incomplete", "Incomplete Recording", $"a.bin has no usable readings. No CSV was written.{Partial}" },
        { "all not a number", "No CSV Written", "Every reading in a.bin was NaN (it had no numeric value), so no CSV was written." },
        { "all not scaled", "No CSV Written",
            "The scale expression of the recording gave no valid result for any reading in a.bin, so no CSV was written.\n\nKeep the original file." },
    };

    [Theory]
    [MemberData(nameof(Exports))]
    public void An_export_says(string log, string title, string message)
    {
        var outcome = SdCardImportReport.DescribeCsvExport("a.bin", "a.csv", written: true, Result(log));

        Assert.Equal((title, message), (outcome.Title, outcome.Message));
        Assert.Equal(title != "Export Complete", outcome.IsIncomplete);
        Assert.False(outcome.IsFailure || outcome.IsWarning || outcome.IsCancelled);
    }

    [Theory]
    [InlineData("not finished", false, "Could not export a.bin. Its samples were read, but this computer could not finish processing them, " +
                                       "so no CSV was written. Make sure that the computer has free disk space, then try again.")]
    [InlineData("many samples", false, "Could not write a.csv. Nothing was saved. Make sure that the location can be written to and has free space.")]
    [InlineData("many samples", true, "Could not write a.csv, and its earlier content could not be put back. A copy of the earlier content is kept " +
                                      "in the app's temporary files; its location is in the app log (see Settings).")]
    public void An_export_that_failed_says(string log, bool earlierContentLost, string message)
    {
        var outcome = SdCardImportReport.DescribeCsvExport("a.bin", "a.csv", written: false, Result(log), earlierContentLost);

        Assert.Equal(("Export Failed", message), (outcome.Title, outcome.Message));
        Assert.True(outcome.IsFailure);
    }

    [Fact]
    public void An_export_that_failed_on_the_phone_names_the_phone()
    {
        var outcome = SdCardImportReport.DescribeCsvExport(
            "a.bin", "a.csv", written: false, Result("not finished"), onPhone: true);

        Assert.Equal(
            "Could not export a.bin. Its samples were read, but this phone could not finish processing them, " +
            "so no CSV was written. Make sure that the phone has free storage space, then try again.",
            outcome.Message);
    }

    [Fact]
    public void An_import_that_failed_says()
    {
        var outcome = SdCardImportReport.DescribeImportFailure("a.bin", Failure);

        Assert.Equal(("Import Failed", "Could not import a.bin.\n\nadvice"), (outcome.Title, outcome.Message));
        Assert.True(outcome.IsFailure);
    }

    private const string TheRest =
        " The imported files are kept. You can import the remaining files one at a time from the file list.";

    public static TheoryData<string, int, string, string> Batches => new()
    {
        { "complete", 9, "Import Complete", "Imported 9 of 9 files." },
        { "cancelled", 0, "Import Cancelled", $"Imported 0 of 9 files.\n\nImport stopped: you cancelled it.{TheRest}" },
        { "cancelled", 2, "Import Cancelled", $"Imported 2 of 9 files.\n\nImport stopped: you cancelled it.{TheRest}" },
        { "disconnected", 0, "Import Stopped",
            "Imported 0 of 9 files.\n\nImport stopped early: the device disconnected. Reconnect it and run Import All again." },
        { "disconnected", 2, "Import Stopped",
            $"Imported 2 of 9 files.\n\nImport stopped early: the device disconnected. Reconnect it.{TheRest}" },
        { "failed", 0, "Import Stopped", "Imported 0 of 9 files.\n\nImport stopped at c.bin: advice" },
        { "failed", 2, "Import Stopped", $"Imported 2 of 9 files.\n\nImport stopped at c.bin: advice{TheRest}" },
        { "partial", 0, "Incomplete Recordings", "Imported 0 of 9 files." + PartialFiles },
        { "partial", 2, "Partial Import", "Imported 2 of 9 files." + PartialFiles },
        { "notes", 2, "Partial Import",
            "Imported 2 of 9 files.\n\nSkipped 7 file(s). You can retry any of them on their own from the file list." +
            "\n  • s1\n  • s2\n  • s3\n  • s4\n  • s5\n  • ...and 2 more\n\nskip A\n\nskip B" +
            "\n\nnote for all\n\nnote with files\n  • n1\n  • n2\n  • n3\n  • n4\n  • n5\n  • ...and 1 more" +
            "\n\nWarning: 3 file(s) contain samples with no device timestamp; those samples were placed at the session start time, " +
            "so their time spacing is not meaningful." },
    };

    private const string PartialFiles =
        "\n\nSome readings were left out. Keep these original files." +
        "\n  • p1 — incomplete final record\n  • p2 — 1 unreadable row\n  • p3 — incomplete final record, 1,200 unreadable rows" +
        "\n  • p4 — 2 unreadable rows\n  • p5 — 2 unreadable rows\n  • ...and 1 more. The app log (see Settings) lists all affected files.";

    /// <summary>
    /// IMPORT ALL said "Import Complete" with a file skipped and another one imported only in part. A user who
    /// reads only the title then erases the card.
    /// </summary>
    [Theory]
    [InlineData(2, false, false, false, "Import Complete")]
    [InlineData(1, true, false, false, "Partial Import")]
    [InlineData(2, false, true, false, "Partial Import")]
    [InlineData(1, true, false, true, "Partial Import")]
    [InlineData(0, true, false, true, "Partial Import")]
    [InlineData(0, true, false, false, "No Files Imported")]
    public void The_title_is_complete_only_when_the_app_has_all_of_each_file(
        int imported, bool skipped, bool earlierPartial, bool keptPart, string title)
    {
        var batch = new ImportAllOutcome
        {
            TotalCount = 2, ImportedCount = imported, AlreadyPartlyImported = earlierPartial ? ["cut.bin"] : [],
        };
        if (skipped) { batch.RecordSkip("a.bin", "advice"); }
        if (keptPart) { batch.KeptParts.Add(("a.bin", "10 samples")); }

        Assert.Equal(title, SdCardImportReport.DescribeImportAll(batch).Title);
    }

    [Theory]
    [MemberData(nameof(Batches))]
    public void An_import_of_all_files_says(string end, int imported, string title, string message)
    {
        var batch = new ImportAllOutcome { TotalCount = 9, ImportedCount = imported };
        switch (end)
        {
            case "cancelled":
                batch.Cancelled = true;
                break;
            case "disconnected":
                batch.DisconnectedMidBatch = true;
                break;
            case "failed":
                (batch.AbortingFailure, batch.AbortedOnFile) = (Failure, "c.bin");
                break;
            case "partial":
                batch.RecordIncompleteData("complete", Import(samples: 1));
                batch.RecordIncompleteData("p1", Import(samples: 1, cut: true));
                batch.RecordIncompleteData("p2", Import(samples: 1, rowsSkipped: 1));
                batch.RecordIncompleteData("p3", Import(samples: 1, cut: true, rowsSkipped: 1200));
                foreach (var name in new[] { "p4", "p5", "p6" })
                {
                    batch.RecordIncompleteData(name, Import(samples: 1, rowsSkipped: 2));
                }

                break;
            case "notes":
                for (var i = 1; i <= 7; i++) { batch.RecordSkip($"s{i}", i < 7 ? "skip A" : "skip B"); }
                batch.RecordNotice("note for all");
                for (var i = 1; i <= 6; i++) { batch.RecordNotice("note with files", $"n{i}"); }
                batch.RecordNotice("note for all");
                batch.TimestampWarningCount = 3;
                break;
        }

        var outcome = SdCardImportReport.DescribeImportAll(batch);

        Assert.Equal((title, message), (outcome.Title, outcome.Message));
        Assert.Equal(title == "Import Stopped", outcome.IsWarning);
        Assert.Equal(title != "Import Complete", outcome.IsIncomplete);
        Assert.Equal(title == "Import Cancelled", outcome.IsCancelled);
        Assert.False(outcome.IsFailure);
    }

    private static readonly SdCardFailure Failure = new(
        SdCardState.Error, StatusMessage: "status", Guidance: "advice", IsExpectedDeviceCondition: true, IsCardUnavailable: true);

    private static SdCardImportResult? Result(string log) => log switch
    {
        "1 sample" => Import(samples: 1, channels: 1),
        "many samples" => Import(samples: 1234, channels: 3),
        "channels not known" => Import(samples: 1234),
        "guidance" => Import(samples: 1234, channels: 3, guidance: "advice"),
        "everything" => Import(samples: 1234, channels: 3, guidance: "advice", cut: true, rowsSkipped: 1200, noTime: true),
        "1 row skipped" => Import(samples: 1234, channels: 3, rowsSkipped: 1),
        "not run" => null,
        "empty" => Import(samples: 0, guidance: "advice"),
        "all incomplete" => Import(samples: 0, guidance: "advice", cut: true, rowsSkipped: 1200),
        "all not a number" => Import(samples: 0, guidance: "advice", dropped: 5),
        "all not scaled" => Import(samples: 0, guidance: "advice", dropped: 5, notScaled: 5),
        "some not scaled" => Import(samples: 1234, channels: 3, guidance: "advice", notScaled: 5),
        "not finished" => Import(samples: 24, channels: 3, guidance: "advice", persisted: false),
        _ => throw new ArgumentOutOfRangeException(nameof(log), log, null),
    };

    private static SdCardImportResult Import(
        long samples, int channels = 0, string guidance = "", bool cut = false, int rowsSkipped = 0,
        int dropped = 0, int notScaled = 0, bool noTime = false, bool? persisted = null)
    {
        var time = new ImportTimestampQuality();
        if (noTime) { time.Observe(new SdCardLogEntry { Timestamp = DateTime.UnixEpoch, AnalogValues = [], DigitalData = 0, AnalogTimestamps = null, HasDeviceTimestamp = false }); }

        return new SdCardImportResult
        {
            Session = new LoggingSession(),
            SessionPersisted = persisted ?? samples > 0,
            SamplesImported = samples,
            ChannelCount = channels,
            OutcomeGuidance = guidance,
            TruncatedFinalRow = cut,
            RowsSkipped = rowsSkipped,
            ReadingsDropped = dropped,
            ReadingsNotScaled = notScaled,
            TimestampQuality = time,
        };
    }
}
