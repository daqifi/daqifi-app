using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter.SharedPage;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// The export dialog with the file type "Web page": what it says before the export, and what it writes.
/// </summary>
public sealed class ExportDialogSharedPageTests : IDisposable
{
    private const string SERIAL = "9090539562006014104";
    private const string SHOWN_SERIAL = "7E2815916200E898";
    private const string HOST_NAME = "NYQUIST-7E31";
    private const string LABEL = "Bench 4 left";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "daqifi-shared-page-dialog-" + Guid.NewGuid().ToString("N"));
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private int _nextSessionId;

    public ExportDialogSharedPageTests()
    {
        Directory.CreateDirectory(_root);
        _contexts = TestDatabase.Contexts(Path.Combine(_root, "db", "DAQiFiDatabase.db"));
        Directory.CreateDirectory(Path.Combine(_root, "db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private string[] Files => Directory.GetFiles(_root).Select(f => Path.GetFileName(f)!).ToArray();

    [Fact]
    public async Task The_board_is_not_in_the_file_unless_the_user_asks()
    {
        using var dialog = await OpenAsync(Seed("Pump test"));

        Assert.False(dialog.PageIncludesBoard);
        // The user sees what the box would give away.
        Assert.Contains(SHOWN_SERIAL, dialog.PageBoardChoice);
        Assert.Contains(LABEL, dialog.PageBoardChoice);

        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.True(dialog.ExportSucceeded, dialog.ExportResultMessage);
        Assert.Equal(["Pump test.html"], Files);
        var text = new PageFile(await File.ReadAllTextAsync(dialog.ExportFilePath)).Everything();
        Assert.Contains("Pump test", text);
        Assert.Contains("left out by the sender", text);
        Assert.DoesNotContain(SERIAL, text);
        Assert.DoesNotContain(SHOWN_SERIAL, text);
        Assert.DoesNotContain(LABEL, text);
        Assert.DoesNotContain(HOST_NAME, text);
    }

    [Fact]
    public async Task With_the_box_checked_the_file_has_the_name_and_the_serial_number_but_not_the_host_name()
    {
        using var dialog = await OpenAsync(Seed("Pump test"));
        dialog.PageIncludesBoard = true;

        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);

        var text = new PageFile(await File.ReadAllTextAsync(dialog.ExportFilePath)).Everything();
        Assert.Contains(SHOWN_SERIAL, text);
        Assert.Contains(LABEL, text);
        Assert.DoesNotContain(HOST_NAME, text);
    }

    /// <summary>The name of the original file stays private: it can name a board or a person.</summary>
    [Fact]
    public async Task The_page_says_that_an_import_left_data_out_and_not_from_which_file()
    {
        var session = Seed("Pump test");
        using (var context = _contexts.CreateDbContext())
        {
            context.Sessions.ExecuteUpdate(set => set.SetProperty(s => s.PartialSourceLogPath, "original.csv"));
        }

        using var dialog = await OpenAsync(session);
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);

        var text = new PageFile(await File.ReadAllTextAsync(dialog.ExportFilePath)).Everything();
        Assert.Contains("Some data of the original file is not in this recording", text);
        Assert.DoesNotContain("original.csv", text);
    }

    [Theory]
    [InlineData("Pump test", false)]
    [InlineData("Pump test " + SERIAL, true)]
    [InlineData("Pump test 7e2815916200e898", true)]
    [InlineData("bench 4 LEFT, second run", true)]
    public async Task The_dialog_says_when_a_name_gives_the_board_away(string name, bool warns)
    {
        using var dialog = await OpenAsync(Seed(name));

        Assert.Equal(warns, dialog.PageNameWarning != null);
        Assert.Equal(!warns, dialog.PageLeavesOut.Contains("serial number", StringComparison.Ordinal));

        // Nothing to warn about when the user gives the board on purpose.
        dialog.PageIncludesBoard = true;
        Assert.Null(dialog.PageNameWarning);
    }

    [Fact]
    public async Task A_recording_that_is_too_long_cannot_be_exported_as_a_page()
    {
        var session = Seed("Long");
        using var dialog = await OpenAsync(session, maxBytes: 20_000);

        Assert.True(dialog.IsPageTooLong);
        Assert.Contains("CSV", dialog.PageTooLong);
        Assert.False(dialog.ExportLoggingSessionsCommand.CanExecute(null));

        dialog.ExportAsPage = false;
        Assert.True(dialog.ExportLoggingSessionsCommand.CanExecute(null));
    }

    /// <summary>The estimate knows only the first part, so near the limit the user can try.</summary>
    [Fact]
    public async Task A_page_that_is_only_estimated_over_the_limit_can_be_tried_and_leaves_no_file()
    {
        using var dialog = await OpenAsync(Seed("Long"), maxBytes: 60_000);

        Assert.False(dialog.IsPageTooLong);
        Assert.Contains("over the limit", dialog.PageSize);
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.False(dialog.ExportSucceeded);
        Assert.Contains("too long for one page", dialog.ExportResultMessage);
        Assert.Empty(Files);
    }

    /// <summary>Before the recording is read, nobody knows what a name gives away or how large the file is.</summary>
    [Fact]
    public async Task The_page_cannot_be_exported_before_its_contents_show()
    {
        var session = Seed("Pump test " + SERIAL);
        using var gate = new ManualResetEventSlim();
        using var dialog = new ExportDialogViewModel(new BlockedContexts(_contexts, gate.Wait), session.ID, _ => session.Name)
        {
            ExportFilePath = Path.Combine(_root, "a.csv"), ExportAsPage = true,
        };

        Assert.False(dialog.ExportLoggingSessionsCommand.CanExecute(null));
        Assert.Empty(dialog.PageLeavesOut);
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.Empty(Files);

        dialog.ExportAsPage = false;
        Assert.True(dialog.ExportLoggingSessionsCommand.CanExecute(null));
        dialog.ExportAsPage = true;
        gate.Set();
        await dialog.PageContentsTask;
        Assert.True(dialog.ExportLoggingSessionsCommand.CanExecute(null));
        Assert.NotNull(dialog.PageNameWarning);
    }

    [Fact]
    public async Task A_page_whose_contents_cannot_be_read_is_not_exported_and_promises_nothing()
    {
        var session = Seed("Pump test");
        var broken = true;
        using var dialog = new ExportDialogViewModel(
            new BlockedContexts(_contexts, () => { if (broken) { throw new IOException("no disk"); } }), session.ID, _ => session.Name)
        {
            ExportFilePath = Path.Combine(_root, "a.csv"), ExportAsPage = true,
        };
        await dialog.PageContentsTask;

        Assert.False(dialog.ExportLoggingSessionsCommand.CanExecute(null));
        Assert.Contains("Could not read", dialog.PageContents);
        Assert.Empty(dialog.PageLeavesOut);

        broken = false;
        dialog.ExportAsPage = false;
        dialog.ExportAsPage = true;
        await dialog.PageContentsTask;
        Assert.True(dialog.ExportLoggingSessionsCommand.CanExecute(null));
    }

    /// <summary>
    /// The session lists only AI0, and a row has another channel whose name is the serial number. In the first part of
    /// the recording the dialog finds it. After that, the export finds it, and must not write before the user saw it.
    /// </summary>
    [Theory]
    [InlineData(100)]
    [InlineData(3 * SharedPageEncoder.ROWS_PER_PART)]
    public async Task A_channel_that_the_session_does_not_list_shows_before_a_file_is_written(int row)
    {
        var session = Seed("Pump test", samples: 1);
        using (var context = _contexts.CreateDbContext())
        {
            context.SessionDeviceMetadata.Single().Channels = SessionDeviceMetadata.SerializeChannels([new RecordedChannel("AI0", "AI0", false)]);
            context.SaveChanges();
            await context.Database.ExecuteSqlRawAsync(
                "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {0}) "
                + "INSERT INTO Samples (LoggingSessionID, Value, TimestampTicks, DeviceName, ChannelName, DeviceSerialNo, Color, Type) "
                + "SELECT LoggingSessionID, 1, TimestampTicks + i * 100000, DeviceName, CASE i WHEN {0} THEN {1} ELSE ChannelName END, DeviceSerialNo, Color, Type "
                + "FROM Samples, n", row, "Spare " + SERIAL);
        }

        using var dialog = await OpenAsync(session);
        Assert.Equal(row == 100, dialog.PageNameWarning != null);
        if (dialog.PageNameWarning == null)
        {
            await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
            Assert.False(dialog.ExportSucceeded);
            Assert.Contains("did not show", dialog.ExportResultMessage);
            Assert.Empty(Files);

            dialog.RetryExportCommand.Execute(null);
            await dialog.PageContentsTask;
        }

        Assert.Contains("Spare " + SERIAL, dialog.PageContents);
        Assert.Contains("Spare " + SERIAL, dialog.PageNameWarning);
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.True(dialog.ExportSucceeded, dialog.ExportResultMessage);
    }

    [Fact]
    public async Task The_file_type_moves_the_path_and_never_onto_a_file_that_exists()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "Pump test.html"), "keep me");
        using var dialog = await OpenAsync(Seed("Pump test"));
        Assert.Equal(Path.Combine(_root, "Pump test (2).html"), dialog.ExportFilePath);
        Assert.Equal("Pump test (2).html", dialog.ExportFilePickerOptions(dialog.ExportFilePath).SuggestedFileName);

        // A name typed without an extension is a page too.
        dialog.ExportFilePath = Path.Combine(_root, "run 1.5");
        Assert.Equal(Path.Combine(_root, "run 1.5.html"), await dialog.DestinationAsync());

        dialog.ExportFilePath = Path.Combine(_root, "Other.html");
        dialog.ExportAsPage = false;
        Assert.Equal(Path.Combine(_root, "Other.csv"), dialog.ExportFilePath);
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(_root, "Pump test.html")));
    }

    /// <summary>The page always has all samples, so the averaging of the CSV form must not stop it.</summary>
    [Fact]
    public async Task A_bad_averaging_window_does_not_stop_the_page()
    {
        using var dialog = await OpenAsync(Seed("Pump test"));
        dialog.ExportAverageSelected = true;
        dialog.ExportAllSelected = false;
        dialog.AverageQuantityText = "";

        Assert.True(dialog.ExportLoggingSessionsCommand.CanExecute(null));
    }

    /// <summary>The size in the dialog comes from the first part of the recording, so it must be near the real one.</summary>
    [Fact]
    public async Task The_dialog_says_what_the_file_has_and_how_large_it_is()
    {
        using var dialog = await OpenAsync(Seed("Pump test", utcOffsetMinutes: 345));

        Assert.Contains("Pump test", dialog.PageContents);
        Assert.Contains("2026-06-01 09:00, UTC+05:45", dialog.PageContents);
        Assert.Contains("AI0", dialog.PageContents);
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
        var bytes = new FileInfo(dialog.ExportFilePath).Length;
        Assert.Contains($"About {bytes / 1000} kB", dialog.PageSize);
    }

    [Fact]
    public async Task A_recording_with_no_samples_does_not_stay_at_reading()
    {
        using var dialog = await OpenAsync(Seed("Empty", samples: 0));

        Assert.Equal("This recording has no samples.", dialog.PageContents);
    }

    [Fact]
    public void Export_all_writes_csv_files_only()
    {
        using var dialog = new ExportDialogViewModel(_contexts, [Seed("One"), Seed("Two")]);
        Assert.False(dialog.CanExportAsPage);
    }

    private async Task<ExportDialogViewModel> OpenAsync(LoggingSession session, long maxBytes = SharedPageOptions.DEFAULT_MAX_BYTES)
    {
        var dialog = new ExportDialogViewModel(_contexts, session.ID, _ => session.Name)
        {
            MaxPageBytes = maxBytes,
            ExportFilePath = Path.Combine(_root, session.Name + ".csv"),
        };
        dialog.ExportAsPage = true;
        await dialog.PageContentsTask;
        return dialog;
    }

    private sealed class BlockedContexts(IDbContextFactory<LoggingContext> inner, Action before) : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext()
        {
            before();
            return inner.CreateDbContext();
        }
    }

    private LoggingSession Seed(string name, int samples = 500, int? utcOffsetMinutes = null)
    {
        var start = new DateTime(2026, 6, 1, 9, 0, 0);
        using var context = _contexts.CreateDbContext();
        var session = new LoggingSession { ID = ++_nextSessionId, Name = name, SessionStart = start, SampleCount = samples, UtcOffsetMinutes = utcOffsetMinutes };
        context.Sessions.Add(session);
        context.SaveChanges();
        context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
        {
            LoggingSessionID = session.ID, DeviceSerialNo = SERIAL, DeviceName = HOST_NAME, DeviceLabel = LABEL, SamplingFrequencyHz = 100,
        });
        for (var i = 0; i < samples; i++)
        {
            context.Samples.Add(new DataSample
            {
                LoggingSessionID = session.ID, DeviceName = HOST_NAME, DeviceSerialNo = SERIAL, ChannelName = "AI0", Color = "#FFD32F2F",
                Type = ChannelType.Analog, TimestampTicks = start.AddMilliseconds(i * 10).Ticks, Value = Math.Sin(i),
            });
        }

        context.SaveChanges();
        return new LoggingSession { ID = session.ID, Name = name };
    }
}
