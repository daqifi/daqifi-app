using System.Text;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Loggers;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The import of a file from the disk into Logged Data: what the list holds after it, and what the
/// user is told. The file picker needs a window, so these start at the path it gives.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class SdCardLogFileImportTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "file-import-" + Guid.NewGuid().ToString("N"));

    private readonly DaqifiViewModel _shell;
    private readonly MessageBoxes _messages = new();

    public SdCardLogFileImportTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        Directory.CreateDirectory(_directory);
        _shell = new DaqifiViewModel(new NullDialogService()) { MessageBox = _messages };
    }

    public void Dispose()
    {
        _shell.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>A real file through the real importer: stored, listed once, and told with its count.</summary>
    [Fact]
    public async Task AFile_IsStoredAndListed_AndTheUserReadsHowMuchItHeld()
    {
        var path = WriteLog("log_20261222_101500.csv", samples: 3);

        await _shell.LoggedData.ImportLogFileAsync(path);

        var session = Assert.Single(_shell.LoggedData.LoggingSessions, s => s.Name.Contains("log_20261222_101500", StringComparison.Ordinal));
        try
        {
            // The row, not the listed object: that one gets its count on the UI thread.
            using (var context = Contexts.CreateDbContext())
            {
                Assert.Equal(3, context.Sessions.Single(s => s.ID == session.ID).SampleCount);
                Assert.Equal(3, context.SamplesOf(session.ID).Count);
            }

            var (title, text) = Assert.Single(_messages.Shown);
            Assert.Equal("Import Complete", title);
            Assert.StartsWith("Imported log_20261222_101500.csv — 3 samples from 1 channel.", text, StringComparison.Ordinal);
            AssertIdle();
        }
        finally
        {
            await RemoveImportsAsync("log_20261222_101500");
        }
    }

    /// <summary>
    /// The connected board gives the session its name, also when an earlier session of the board has
    /// another one: the owner gave it a new name (#1424).
    /// </summary>
    [Fact]
    public async Task AFileOfAConnectedBoard_GetsTheNameTheBoardHasNow()
    {
        var board = new RecordingStreamingDevice("7E2815914104") { FriendlyName = "Old name" }; // As in WriteLog.
        ConnectionManager.Instance.RegisterConnectedDevice(board);
        try
        {
            await _shell.LoggedData.ImportLogFileAsync(WriteLog("log_20261222_121500.csv", samples: 1));
            board.FriendlyName = "Kiln rig";
            await _shell.LoggedData.ImportLogFileAsync(WriteLog("log_20261222_131500.csv", samples: 1));

            Assert.Equal("Old name", StoredLabelOf("log_20261222_121500"));
            Assert.Equal("Kiln rig", StoredLabelOf("log_20261222_131500"));
        }
        finally
        {
            ConnectionManager.Instance.UnregisterConnectedDevice(board);
            await RemoveImportsAsync("log_20261222_121500", "log_20261222_131500");
        }
    }

    /// <summary>
    /// The list is in the order of the recording times, so the box offers to open the new session,
    /// as after an import from the SD card. A recording that is open stays open otherwise.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheBoxOffersToOpenTheNewSession(bool open)
    {
        _messages.PickAction = open;
        try
        {
            await _shell.LoggedData.ImportLogFileAsync(WriteLog("log_20261222_141500.csv", samples: 3));

            Assert.Equal("Open session", _messages.Action);
            Assert.Equal(open, _shell.LoggedData.SelectedLoggingSession?.Name.Contains("log_20261222_141500", StringComparison.Ordinal) ?? false);
        }
        finally
        {
            await RemoveImportsAsync("log_20261222_141500");
        }
    }

    /// <summary>Another CSV file, picked by mistake, is not called an incomplete recording.</summary>
    [Fact]
    public async Task AFileThatIsNoRecording_IsNotCalledIncomplete()
    {
        var path = Path.Combine(_directory, "shopping.csv");
        File.WriteAllText(path, "item,price\nmilk,2\n");

        await _shell.LoggedData.ImportLogFileAsync(path);

        var (title, text) = Assert.Single(_messages.Shown);
        Assert.Equal("No Readings Found", title);
        Assert.Contains(SdCardImportReport.NotARecording, text, StringComparison.Ordinal);
        Assert.Null(_messages.Action);
    }

    /// <summary>A log with nothing in it is no failure, and it adds no session.</summary>
    [Fact]
    public async Task AnEmptyLog_AddsNoSession_AndSaysWhy()
    {
        var before = _shell.LoggedData.LoggingSessions.Count;
        _shell.LoggedData.FileImport.ImportFile = (_, _, _, _) => Task.FromResult(EmptyLog());

        await _shell.LoggedData.ImportLogFileAsync(Path.Combine(_directory, "empty.bin"));

        Assert.Equal(before, _shell.LoggedData.LoggingSessions.Count);
        Assert.Equal(
            ("Nothing to Import", "empty.bin: The log contained no samples, so no session was created."),
            Assert.Single(_messages.Shown));
        AssertIdle();
    }

    /// <summary>While it runs, the pane is busy and names the file. The import runs off the calling thread.</summary>
    [Fact]
    public async Task WhileItRuns_ThePaneIsBusy_AndDeleteAllCannotStart()
    {
        var store = ((ILoggingSessionListHost)_shell.LoggedData).SessionStore;
        var finish = new TaskCompletionSource<SdCardImportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _shell.LoggedData.FileImport.ImportFile = (_, _, _, _) => finish.Task;
        var keepAwake = new RecordingKeepAwake();
        _shell.LoggedData.FileImport.KeepAwake = keepAwake;

        var import = _shell.LoggedData.ImportLogFileAsync(Path.Combine(_directory, "long.bin"));

        Assert.Equal(1, keepAwake.Held);
        Assert.True(_shell.LoggedData.IsLoggedDataBusy);
        Assert.Equal("Importing long.bin...\n0 samples", _shell.LoggedData.LoggedDataBusyReason);
        Assert.True(store.IsImportRunning);
        Assert.Null(store.TryBeginPurge());

        finish.SetException(new IOException("the end of the test"));
        await import;

        AssertIdle();
        Assert.Equal(0, keepAwake.Held);
        Assert.False(store.IsImportRunning);
    }

    /// <summary>The pane shows how far the import is. A report that comes after the end changes nothing.</summary>
    [Fact]
    public async Task ThePercentageShows_AndALateReportDoesNotMakeThePaneBusyAgain()
    {
        IProgress<ImportProgress>? progress = null;
        var finish = new TaskCompletionSource<SdCardImportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _shell.LoggedData.FileImport.UiThread = new TestUiThread { PostTo = update => update() };
        _shell.LoggedData.FileImport.ImportFile = (_, report, _, _) =>
        {
            progress = report;
            report.Report(new ImportProgress(2000, null) { PercentRead = 45 });
            return finish.Task;
        };

        var import = _shell.LoggedData.ImportLogFileAsync(Path.Combine(_directory, "log.bin"));
        await Eventually.True(() => _shell.LoggedData.LoggedDataBusyPercent == 45);

        Assert.Equal($"Importing log.bin...\n45%, {2000:N0} samples", _shell.LoggedData.LoggedDataBusyReason);
        Assert.False(_shell.LoggedData.IsLoggedDataBusyBarMoving);

        finish.SetException(new InvalidOperationException("the end of the test"));
        await import;
        progress!.Report(new ImportProgress(3000, null) { PercentRead = 50 });

        AssertIdle();
    }

    /// <summary>A log of a day takes minutes, so Cancel ends the import. It leaves no session, and no box says that it failed.
    /// When the database refuses the removal, the user must learn that a part is there, and find it in the list.</summary>
    [Theory]
    [InlineData("log_20261222_121500.csv", "")]
    [InlineData("export.csv", "")]
    [InlineData("log_20261222_121500.csv", "DELETE")]
    [InlineData("export.csv", "DELETE")]
    [InlineData("log_20261222_121500.csv", "DELETE,UPDATE")]
    public async Task Cancel_StopsTheImport_AndLeavesNothing(string name, string refused)
    {
        var path = name == "export.csv" ? Path.Combine(_directory, name) : WriteLog(name, samples: 5000);
        if (name == "export.csv")
        {
            File.WriteAllLines(path,
                ["Time,AI0 (V)", .. Enumerable.Range(0, 5000).Select(i => $"{new DateTime(2026, 12, 22).AddMilliseconds(i):yyyy-MM-ddTHH:mm:ss.fffffff}+00:00,{i}")]);
        }

        var loggedData = _shell.LoggedData;
        var before = loggedData.LoggingSessions.Count;
        var real = loggedData.FileImport.ImportFile;
        ImportProgress? first = null;
        loggedData.FileImport.ImportFile = (file, _, connected, ct) => real(file, new Inline(at =>
        {
            if (first != null) { return; }
            first = at;
            foreach (var action in refused.Split(',', StringSplitOptions.RemoveEmptyEntries)) { Sql($"CREATE TRIGGER Refuse{action} BEFORE {action} ON Sessions BEGIN SELECT RAISE(ABORT, 'refused'); END"); }
            loggedData.CancelImportCommand.Execute(null);
            Assert.True(ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)));
        }), connected, ct);

        Assert.False(loggedData.CancelImportCommand.CanExecute(null));
        await loggedData.ImportLogFileAsync(path);

        Assert.InRange(first!.PercentRead!.Value, 1, 100);
        Assert.False(loggedData.CanCancelImport);
        AssertIdle();
        if (refused.Length > 0)
        {
            foreach (var action in refused.Split(',')) { Sql($"DROP TRIGGER Refuse{action}"); }
            Assert.Equal(before + 1, loggedData.LoggingSessions.Count);
            var (title, text) = Assert.Single(_messages.Shown);
            Assert.Equal("Import Cancelled", title);
            Assert.StartsWith($"The app could not remove the part of {name} that was already imported (", text, StringComparison.Ordinal);
            Assert.EndsWith("It is in Logged Data, where you can delete it.", text, StringComparison.Ordinal);
            await RemoveImportsAsync(Path.GetFileNameWithoutExtension(name));
            Assert.Equal(before, loggedData.LoggingSessions.Count);
            return;
        }

        Assert.Empty(_messages.Shown);
        Assert.Equal(before, loggedData.LoggingSessions.Count);
        using (var context = Daqifi.Desktop.App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>().CreateDbContext())
        {
            Assert.DoesNotContain(context.Sessions.AsEnumerable(), s => s.Name.Contains(Path.GetFileNameWithoutExtension(name), StringComparison.Ordinal));
        }

        static void Sql(string sql)
        {
            using var context = Daqifi.Desktop.App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>().CreateDbContext();
            context.Database.ExecuteSqlRaw(sql);
        }
    }

    private sealed class Inline(Action<ImportProgress> report) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => report(value);
    }

    /// <summary>DELETE ALL replaces the database file, so no import can start while it runs.</summary>
    [Fact]
    public async Task DuringDeleteAll_TheImportIsRefused()
    {
        var imports = 0;
        _shell.LoggedData.FileImport.ImportFile = (_, _, _, _) => { imports++; throw new InvalidOperationException(); };
        using var purge = ((ILoggingSessionListHost)_shell.LoggedData).SessionStore.TryBeginPurge();
        Assert.NotNull(purge);

        await _shell.LoggedData.ImportLogFileAsync(Path.Combine(_directory, "log.bin"));

        Assert.Equal(0, imports);
        Assert.Equal(("Cannot Import", SessionStoreGate.WaitForDeleteAll), Assert.Single(_messages.Shown));
    }

    /// <summary>
    /// The File menu of macOS can start an import while Logged Data is busy with a delete. An import
    /// that does not run, because DELETE ALL does or because no file was picked, must leave that busy
    /// state: it covers the pane and holds back an app update.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnImportThatDoesNotRun_LeavesTheBusyStateOfTheDelete(bool filePicked)
    {
        using var purge = ((ILoggingSessionListHost)_shell.LoggedData).SessionStore.TryBeginPurge();
        _shell.LoggedData.IsLoggedDataBusy = true;
        _shell.LoggedData.LoggedDataBusyReason = "Deleting All Logged Data";

        // With no window there is no picker, which ends as a picker that the user cancels does.
        await (filePicked
            ? _shell.LoggedData.ImportLogFileAsync(Path.Combine(_directory, "log.bin"))
            : _shell.LoggedData.ImportSdCardLogFileCommand.ExecuteAsync(null));

        Assert.True(_shell.LoggedData.IsLoggedDataBusy);
        Assert.Equal("Deleting All Logged Data", _shell.LoggedData.LoggedDataBusyReason);
    }

    /// <summary>
    /// A second operation would end the busy state of the first: an import that ends while a session
    /// is still being deleted. The overlay covers the button, but not the File menu of macOS.
    /// </summary>
    [Fact]
    public void WhileThePaneIsBusy_NoImportCanStart()
    {
        var changes = 0;
        _shell.LoggedData.ImportSdCardLogFileCommand.CanExecuteChanged += (_, _) => changes++;

        _shell.LoggedData.IsLoggedDataBusy = true;
        Assert.False(_shell.LoggedData.ImportSdCardLogFileCommand.CanExecute(null));

        _shell.LoggedData.IsLoggedDataBusy = false;
        Assert.True(_shell.LoggedData.ImportSdCardLogFileCommand.CanExecute(null));
        Assert.Equal(2, changes);
    }

    /// <summary>
    /// A file that is gone, or that another program holds open (a spreadsheet program does that to a
    /// CSV file), says nothing about what is in it. It is no defect either, so it is no Error in the
    /// log, which would report it to Sentry. The file can also go away after the import started.
    /// </summary>
    [Theory]
    [InlineData("gone", false)]
    [InlineData("in use", false)]
    [InlineData("gone", true)]
    [InlineData("in use", true)]
    public async Task AFileThatCannotBeRead_IsNotCalledAnInvalidLog(string fault, bool afterTheFirstOpen)
    {
        var path = WriteLog("log_20261222_111500.csv", samples: 3);
        FileStream? other = null;
        void TakeAway()
        {
            if (fault == "gone") { File.Delete(path); }
            else { other = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        }

        var log = new RecordingAppLogger();
        var import = new SdCardLogFileImport(new SessionStoreGate(), (_, _) => { }, log);
        if (afterTheFirstOpen)
        {
            var real = import.ImportFile;
            import.ImportFile = (file, progress, connected, ct) =>
            {
                File.OpenRead(file).Dispose();
                TakeAway();
                return real(file, progress, connected, ct);
            };
        }
        else
        {
            TakeAway();
        }

        var outcome = await import.ImportAsync(path);
        other?.Dispose();

        Assert.Equal(new SdCardOutcome("Import Failed", SdCardLogFileImport.CannotReadFile, IsFailure: true), outcome);
        Assert.Empty(log.Errors);
        Assert.Single(log.Warnings);
    }

    /// <summary>"Importing ..." must not stay behind the box that says how the import ended, as #1307 for a device.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePaneIsFree_WhenTheResultShows(bool fails)
    {
        _shell.LoggedData.FileImport.ImportFile = (_, _, _, _) => fails
            ? Task.FromException<SdCardImportResult>(new InvalidOperationException())
            : Task.FromResult(EmptyLog());
        bool? busy = null;
        _messages.OnShow = () => busy = _shell.LoggedData.IsLoggedDataBusy;

        await _shell.LoggedData.ImportLogFileAsync(Path.Combine(_directory, "log.bin"));

        Assert.False(busy);
    }

    /// <summary>Each failure ends the busy state, lists nothing, and has its own sentence.</summary>
    [Theory]
    [InlineData("refused")]
    [InlineData("full disk")]
    [InlineData("database")]
    [InlineData("other")]
    public async Task AFailure_IsToldOnce_AndLeavesThePaneReady(string kind)
    {
        const string refusal = "SD card log row '2000,x' cannot be read.";
        Exception failure = kind switch
        {
            "refused" => new InvalidDataException(refusal),
            "full disk" => SdCardFailureClassifierTests.RealSqliteFull(),
            "database" => new SqliteException("SQLite Error 10: 'disk I/O error'.", 10),
            _ => new InvalidOperationException("a defect"),
        };
        var expected = kind switch
        {
            "refused" => refusal,
            "full disk" => SdCardFailureClassifier.LOCAL_DISK_FULL_GUIDANCE,
            "database" => SdCardFailureClassifier.LOCAL_DATABASE_GUIDANCE,
            _ => "Failed to import the selected file.",
        };
        var before = _shell.LoggedData.LoggingSessions.Count;
        _shell.LoggedData.FileImport.ImportFile = (_, _, _, _) => Task.FromException<SdCardImportResult>(failure);

        await _shell.LoggedData.ImportLogFileAsync(Path.Combine(_directory, "log.bin"));

        var (title, text) = Assert.Single(_messages.Shown);
        Assert.Equal("Import Failed", title);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain("a defect", text, StringComparison.Ordinal);
        Assert.Equal(before, _shell.LoggedData.LoggingSessions.Count);
        AssertIdle();
    }

    private static SdCardImportResult EmptyLog() => new()
    {
        Session = new LoggingSession(91_300, "SD Import - empty"),
        SamplesImported = 0,
        SessionPersisted = false,
        OutcomeGuidance = "The log contained no samples, so no session was created.",
        TimestampQuality = new ImportTimestampQuality(),
    };

    private static IDbContextFactory<LoggingContext> Contexts =>
        Daqifi.Desktop.App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>();

    private static string? StoredLabelOf(string log)
    {
        using var context = Contexts.CreateDbContext();
        return context.Sessions.Where(s => s.Name.Contains(log)).SelectMany(s => s.DeviceMetadata).Single().DeviceLabel;
    }

    /// <summary>The app's own database is the store here, so a test takes its sessions out again.</summary>
    private async Task RemoveImportsAsync(params string[] logs)
    {
        var repository = new SessionDataRepository(Contexts, new RecordingAppLogger());
        foreach (var session in _shell.LoggedData.LoggingSessions.Where(s => logs.Any(s.Name.Contains)).ToList())
        {
            _shell.LoggedData.LoggingSessions.Remove(session);
            repository.DeleteSession(session);
        }

        await repository.WhenDeletedSamplesRemoved();
    }

    private void AssertIdle()
    {
        Assert.False(_shell.LoggedData.IsLoggedDataBusy);
        Assert.Equal(string.Empty, _shell.LoggedData.LoggedDataBusyReason);
    }

    private string WriteLog(string name, int samples)
    {
        var csv = new StringBuilder(
            "# Device: Nyquist 1\n# Serial Number: 7E2815914104\n# Timestamp Tick Rate: 50000000 Hz\nain0_ts,ain0_val\n");
        for (var i = 0; i < samples; i++) { csv.Append(1000 * (i + 1)).Append(',').Append(100 + i).Append('\n'); }
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, csv.ToString(), Encoding.ASCII);
        return path;
    }

    /// <summary>Records each message box instead of a window.</summary>
    private sealed class MessageBoxes : IMessageBoxService
    {
        internal List<(string Title, string Text)> Shown { get; } = [];

        /// <summary>Runs when a box opens, so a test can read what the pane shows behind it.</summary>
        internal Action? OnShow { get; set; }

        public Task<MessageBoxResult> ShowAsync(
            string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            OnShow?.Invoke();
            Shown.Add((caption, messageBoxText));
            return Task.FromResult(MessageBoxResult.OK);
        }

        /// <summary>The label of the second button of the last box that had one.</summary>
        internal string? Action { get; private set; }

        /// <summary>Whether the user picks that button.</summary>
        internal bool PickAction { get; set; }

        public async Task<MessageBoxResult> ShowWithActionAsync(
            string messageBoxText, string caption, string actionLabel, MessageBoxImage icon)
        {
            Action = actionLabel;
            await ShowAsync(messageBoxText, caption, MessageBoxButton.OK, icon);
            return PickAction ? MessageBoxResult.Yes : MessageBoxResult.OK;
        }
    }
}
