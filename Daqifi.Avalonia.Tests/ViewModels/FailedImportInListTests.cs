using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Text;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// An import that fails after it stored a part of the log puts that part in the list at once, and says how much
/// it is (#1478). These use the real importer, the app's own database and a real log that is damaged in the middle.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class FailedImportInListTests : IDisposable
{
    private const string FileA = "log_20261223_101500.csv";
    private const string FileB = "log_20261223_111500.csv";
    private const string FileC = "log_20261223_121500.csv";

    /// <summary>The damaged log up to the damage: 700 readings of 2 channels, 84 ms apart.</summary>
    private const string Stored = "0:59, 1,400 samples";

    /// <summary>One batch, when the database refuses the next one.</summary>
    private const string OneBatch = "0:42, 1,000 samples";
    private const string PartIsSaved = $"A part of this log is saved ({Stored}). It is in Logged Data, marked as an incomplete import.";
    private const string OneBatchIsSaved = $"A part of this log is saved ({OneBatch}). It is in Logged Data, marked as an incomplete import.";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "failed-import-" + Guid.NewGuid().ToString("N"));

    private readonly MessageBoxes _messages = new();
    private readonly HashSet<int> _before;
    private readonly List<IDisposable> _open = [];

    /// <summary>
    /// A new name for each test. A pooled connection can still know the trigger that an earlier test dropped on another
    /// connection, and SQLite then refuses a new one of that name ("already exists").
    /// </summary>
    private readonly string _trigger = "test_fault_" + Guid.NewGuid().ToString("N");
    private IStreamingDevice? _device;

    public FailedImportInListTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        Directory.CreateDirectory(_directory);
        _before = [.. Stores().Select(s => s.ID)];
    }

    public void Dispose()
    {
        foreach (var pane in _open) { pane.Dispose(); }
        if (_device != null) { ConnectionManager.Instance.UnregisterConnectedDevice(_device); }
        Execute($"DROP TRIGGER IF EXISTS {_trigger}");

        // The app's own database is the store here, so a test takes its sessions out again.
        var repository = new SessionDataRepository(Contexts, new RecordingAppLogger());
        foreach (var session in Stores()) { repository.DeleteSession(session); }
        foreach (var session in Listed()) { LoggingManager.Instance.LoggingSessions.Remove(session); }
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public async Task Import_lists_the_part_of_a_damaged_log_and_offers_to_open_it()
    {
        var vm = await Pane((FileA, Damaged));

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        var session = Assert.Single(Listed());
        AssertIncomplete(session);
        var (title, text) = Assert.Single(_messages.Shown);
        Assert.Equal("Import Failed", title);
        Assert.Equal(
            $"Could not import all of {FileA}.\n\n{PartIsSaved}\n\n{SdCardLogParseFailureClassifier.MALFORMED_LOG_GUIDANCE}", text);
        Assert.Equal(text, vm.ImportOutcomeMessage);
        Assert.True(vm.ImportOutcomeIsFailure);
        Assert.Same(session, vm.ImportedSession);
    }

    /// <summary>The import is over when the row shows, so the user can delete it, and no cleanup is held back.</summary>
    [Fact]
    public async Task The_import_has_let_go_of_the_session_when_the_row_shows()
    {
        var vm = await Pane((FileA, Damaged));
        string databasePath;
        using (var context = Contexts.CreateDbContext()) { databasePath = context.Database.GetDbConnection().DataSource; }
        var stored = new List<SessionStatus>();
        var free = new List<bool>();
        void OnAdded(object? sender, NotifyCollectionChangedEventArgs e)
        {
            stored.Add(Assert.Single(Stores()).Status);
            using var reclaim = ImportLease.TryReclaim(databasePath);
            free.Add(reclaim is not null);
        }

        LoggingManager.Instance.LoggingSessions.CollectionChanged += OnAdded;
        try { await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]); }
        finally { LoggingManager.Instance.LoggingSessions.CollectionChanged -= OnAdded; }

        Assert.Equal([SessionStatus.ImportFailed], stored);
        Assert.Equal([true], free);
        new SessionDataRepository(Contexts, new RecordingAppLogger()).DeleteSession(Assert.Single(Listed()));
        Assert.Empty(Stores());
    }

    /// <summary>The phone reads its list from the database on each visit.</summary>
    [Fact]
    public async Task The_phone_lists_the_part_and_finds_it_for_Open_session()
    {
        var vm = await Pane((FileA, Damaged));
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        var phone = new LoggedSessionsMobileViewModel(
            () => LoggingManager.Instance.GetLoggingSessionsSnapshot(), action => { action(); return Task.CompletedTask; });
        for (var i = 0; i < 400 && !phone.Loaded; i++) { await Task.Delay(25); }

        AssertIncomplete(Assert.Single(phone.Sessions, s => !_before.Contains(s.ID)));
        Assert.NotNull(phone.FindListed(vm.ImportedSession!));
    }

    [Fact]
    public async Task Import_all_lists_each_part_and_the_summary_names_them()
    {
        var vm = await Pane((FileA, Damaged), (FileB, Good), (FileC, Damaged));

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([true, false, true], Listed().Select(s => s.IsIncompleteImport));
        Assert.Equal(
            "Imported 1 of 3 files.\n\n" +
            $"Skipped 2 file(s). You can retry any of them on their own from the file list.\n  • {FileA}\n  • {FileC}\n\n" +
            $"{SdCardLogParseFailureClassifier.MALFORMED_LOG_GUIDANCE}\n\n" +
            "A part of each of these logs is saved. It is in Logged Data, marked as an incomplete import." +
            $"\n  • {FileA} — {Stored}\n  • {FileC} — {Stored}",
            Assert.Single(_messages.Shown).Text);
        Assert.Null(vm.ImportedSession);
    }

    [Fact]
    public async Task Import_file_lists_the_part_of_a_damaged_log()
    {
        var path = Write(FileA, Damaged);
        var shell = new DaqifiViewModel(new NullDialogService()) { MessageBox = _messages };
        _open.Add(shell);

        await shell.LoggedData.ImportLogFileAsync(path);

        AssertIncomplete(Assert.Single(shell.LoggedData.LoggingSessions, s => !_before.Contains(s.ID)));
        var (title, text) = Assert.Single(_messages.Shown);
        Assert.Equal("Import Failed", title);
        Assert.StartsWith($"{PartIsSaved}\n\n{SdCardLogParseFailureClassifier.EXPLANATION}", text, StringComparison.Ordinal);
    }

    /// <summary>A CSV export of the app has an import of its own. Here the database refuses the second batch.</summary>
    [Fact]
    public async Task Import_file_lists_the_part_of_a_CSV_export()
    {
        var path = Path.Combine(_directory, "Kiln.csv");
        var start = new DateTime(2026, 12, 23, 10, 15, 0);
        File.WriteAllLines(path,
            ["Time,AI0 (V)", .. Enumerable.Range(0, 1500).Select(i => $"{start.AddMilliseconds(i * 42):yyyy-MM-ddTHH:mm:ss.fffffff}+00:00,{i}")]);
        RefuseSamplesAfterTheFirstBatch();

        var outcome = await new SdCardLogFileImport(new SessionStoreGate(), (_, _) => { }, new RecordingAppLogger()).ImportAsync(path);

        AssertOneBatch(Assert.Single(Listed()));
        Assert.StartsWith(OneBatchIsSaved, outcome!.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The text of a storage fault says that samples "may" be saved. Next to a text that says which are, that is a
    /// second, less sure answer to the same question.
    /// </summary>
    [Theory]
    [InlineData(true, SdCardFailureClassifier.LOCAL_DISK_FULL_GUIDANCE)]
    [InlineData(false, SdCardFailureClassifier.LOCAL_DATABASE_GUIDANCE)]
    public async Task A_fault_of_this_computer_says_what_is_saved_and_not_what_may_be(bool diskFull, string guidance)
    {
        var importer = new Importer
        {
            Import = (real, _, name, progress, ct) => real.ImportSessionAsync(
                new SdCardLogSession(name, new DateTime(2026, 12, 23), null,
                    Entries(1500, stopsAt: diskFull ? SdCardSessionImporter.BatchSize : null, SdCardFailureClassifierTests.RealSqliteFull)),
                progress, ct),
        };
        if (!diskFull) { RefuseSamplesAfterTheFirstBatch(); }
        var vm = await Pane(importer, (FileA, Damaged));

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        AssertOneBatch(Assert.Single(Listed()));
        var text = Assert.Single(_messages.Shown).Text;
        Assert.StartsWith($"Could not import all of {FileA}.\n\n{OneBatchIsSaved}\n\n{guidance[..40]}", text, StringComparison.Ordinal);
        Assert.EndsWith("then import the file again.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("may remain", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// The database refuses to mark the session as failed. The app then cannot be sure of what is stored, so it does
    /// not say that a part is saved. The next start of the app lists it.
    /// </summary>
    [Fact]
    public async Task A_part_that_the_database_did_not_confirm_is_not_called_saved()
    {
        Execute($"CREATE TRIGGER {_trigger} BEFORE UPDATE OF Status ON Sessions BEGIN SELECT RAISE(ABORT, 'refused by the test'); END;");
        var vm = await Pane((FileA, Damaged));

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        Assert.Empty(Listed());
        Assert.Null(vm.ImportedSession);
        Assert.Equal(
            $"Could not import {FileA}.\n\n{SdCardLogParseFailureClassifier.MALFORMED_LOG_GUIDANCE}", Assert.Single(_messages.Shown).Text);
    }

    [Fact]
    public async Task A_failure_before_the_first_stored_sample_lists_nothing()
    {
        var vm = await Pane((FileA, DamagedAtTheStart));

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Empty(Stores());
        Assert.Empty(Listed());
        Assert.Equal(2, _messages.Shown.Count);
        Assert.All(_messages.Shown, message => Assert.DoesNotContain("saved", message.Text, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancel_after_the_first_batch_lists_nothing(bool all)
    {
        DeviceLogsViewModel? vm = null;
        var written = 0L;
        var importer = new Importer
        {
            Import = (real, device, name, _, ct) => real.ImportFromDeviceAsync(device, name, new Inline(p =>
            {
                written = Math.Max(written, p.SamplesProcessed);
                if (p.SamplesProcessed > 0) { vm!.CancelBusyOperationCommand.Execute(null); }
            }), ct),
        };
        vm = await Pane(importer, (FileA, Good));

        await (all ? vm.ImportAllFilesCommand.ExecuteAsync(null) : vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]));

        Assert.Equal(SdCardSessionImporter.BatchSize, written);
        Assert.Empty(Stores());
        Assert.Empty(Listed());
        Assert.DoesNotContain(_messages.Shown, message => message.Text.Contains("A part of", StringComparison.Ordinal));
    }

    /// <summary>The row that a failure listed is the one that a complete import takes out of the list again (#1209).</summary>
    [Fact]
    public async Task A_complete_import_replaces_the_listed_part()
    {
        var content = Damaged;
        var vm = await Pane((FileA, () => content()));
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        Assert.True(Assert.Single(Listed()).IsIncompleteImport);

        content = Good;
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        Assert.False(Assert.Single(Listed()).IsIncompleteImport);
    }

    /// <summary>With no row in the list, the user is not told to look there.</summary>
    [Fact]
    public void A_part_that_the_list_did_not_take_is_not_reported()
    {
        var failure = new InvalidDataException();
        KeptImport.Record(failure, new LoggingSession(91_478, "x"), samples: 1000);
        var log = new RecordingAppLogger();

        var kept = KeptImport.AddToList(failure, new TestUiThread { BeforeInvoke = () => throw new InvalidOperationException() }, log);

        Assert.Null(kept);
        Assert.Single(log.Errors);
    }

    /// <summary>The length can be unknown, or too short to show as a time.</summary>
    [Theory]
    [InlineData(null, 1000, "1,000 samples")]
    [InlineData(0.0, 1, "1 sample")]
    [InlineData(0.0, 1000, "1,000 samples")]
    [InlineData(0.4, 1000, "1,000 samples")]
    [InlineData(0.5, 1000, "0:01, 1,000 samples")]
    [InlineData(3723.0, 2_000_000, "1:02:03, 2,000,000 samples")]
    public void The_amount_has_a_time_only_when_there_is_one(double? seconds, long samples, string expected) =>
        Assert.Equal(expected, new KeptImport(
            new LoggingSession { Duration = seconds is { } s ? TimeSpan.FromSeconds(s) : null }, samples).Amount);

    private static void AssertIncomplete(LoggingSession session) => AssertIncomplete(session, "0:59", 1400);

    private static void AssertOneBatch(LoggingSession session) =>
        AssertIncomplete(session, "0:42", SdCardSessionImporter.BatchSize);

    private static void AssertIncomplete(LoggingSession session, string duration, long samples)
    {
        Assert.True(session.IsIncompleteImport);
        Assert.Equal(duration, session.DurationDisplay);
        using var context = Contexts.CreateDbContext();
        Assert.Equal(samples, context.Samples.Count(s => s.LoggingSessionID == session.ID));
        var row = context.Sessions.AsNoTracking().Single(s => s.ID == session.ID);
        Assert.Equal((SessionStatus.ImportFailed, session.RecordingId, samples), (row.Status, row.RecordingId, row.SampleCount));
    }

    private static IDbContextFactory<LoggingContext> Contexts =>
        Daqifi.Desktop.App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>();

    /// <summary>The sessions of this test in the database.</summary>
    private List<LoggingSession> Stores()
    {
        using var context = Contexts.CreateDbContext();
        return [.. context.Sessions.AsNoTracking().AsEnumerable().Where(s => _before?.Contains(s.ID) != true)];
    }

    /// <summary>The sessions of this test in the list, in the order they came.</summary>
    private List<LoggingSession> Listed() =>
        [.. LoggingManager.Instance.LoggingSessions.Where(s => !_before.Contains(s.ID)).OrderBy(s => s.ID)];

    private static void Execute(string sql)
    {
        using var context = Contexts.CreateDbContext();
        context.Database.ExecuteSqlRaw(sql);
    }

    private void RefuseSamplesAfterTheFirstBatch() => Execute(
        $"CREATE TRIGGER {_trigger} BEFORE INSERT ON Samples " +
        $"WHEN (SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = NEW.LoggingSessionID) >= {SdCardSessionImporter.BatchSize} " +
        "BEGIN SELECT RAISE(ABORT, 'refused by the test'); END;");

    private Task<DeviceLogsViewModel> Pane(params (string Name, Func<string> Content)[] files) => Pane(null, files);

    /// <summary>The device logs of a board that holds <paramref name="files"/>, on the desktop and on the phone.</summary>
    private async Task<DeviceLogsViewModel> Pane(Importer? importer, params (string Name, Func<string> Content)[] files)
    {
        var device = new RecordingStreamingDevice("1478")
        {
            SdCardFiles = [.. files.Select(f => new SdCardFile { FileName = f.Name })],
            SdCardConfiguration = new SdCardDeviceConfiguration
            {
                AnalogPortCount = 2,
                DigitalPortCount = 0,
                TimestampFrequencyHz = 50_000_000,
                DeviceSerialNumber = "1478",
                DevicePartNumber = "Nq1",
                FirmwareVersion = "3.9.1",
                CalibrationValues = Enumerable.Repeat((1.0, 0.0), 2).ToArray(),
                FullScaleCount = 4096,
                PortRange = Enumerable.Repeat(10.0, 2).ToArray(),
                InternalScaleM = Enumerable.Repeat(1.0, 2).ToArray(),
            },
            OnDownload = (name, _) =>
            {
                var path = Write(Guid.NewGuid().ToString("N") + ".csv", files.Single(f => f.Name == name).Content);
                return Task.FromResult(new SdCardDownloadResult
                {
                    FileName = name, SizeInBytes = new FileInfo(path).Length, Duration = TimeSpan.Zero, FilePath = path,
                });
            },
        };
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _device = device;
        var vm = new DeviceLogsViewModel(new RecordingAppLogger(), importer, _messages);
        _open.Add(vm);
        vm.SetViewVisible(true);
        if (vm.InitialRefreshTask != null) { await vm.InitialRefreshTask; }
        Assert.Equal(files.Select(f => f.Name), vm.DeviceFiles.Select(f => f.FileName));
        return vm;
    }

    private string Write(string name, Func<string> content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content(), Encoding.ASCII);
        return path;
    }

    private static string Good() => Log(damagedAt: null);

    private static string Damaged() => Log(damagedAt: 700);

    private static string DamagedAtTheStart() => Log(damagedAt: 0);

    /// <summary>A log of 2 channels. A row with volts and whole numbers is one that no board writes, and Core refuses it.</summary>
    private static string Log(int? damagedAt)
    {
        var csv = new StringBuilder("# Device: Nyquist 1\n# Timestamp Tick Rate: 50000000 Hz\nain0_ts,ain0_val,ain1_ts,ain1_val\n");
        for (var i = 0; i < 1000; i++)
        {
            var ticks = (i + 1) * 4_200_000L;
            csv.Append(ticks).Append(i == damagedAt ? ",0.123," : $",{i},").Append(ticks).Append(',').Append(i + 1).Append('\n');
        }

        return csv.ToString();
    }

    private static async IAsyncEnumerable<SdCardLogEntry> Entries(
        int count, int? stopsAt, Func<Exception> failure, [EnumeratorCancellation] CancellationToken ct = default)
    {
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i == stopsAt) { throw failure(); }
            yield return new SdCardLogEntry
            {
                Timestamp = new DateTime(2026, 12, 23).AddMilliseconds(i * 42), AnalogValues = [i], DigitalData = 0u,
                AnalogTimestamps = null, SourceAnalogValueUnit = SdCardAnalogValueUnit.Volts,
            };
            await Task.Yield();
        }
    }

    /// <summary>The real importer, with a step of the test around it.</summary>
    private sealed class Importer : ISdCardSessionImporter
    {
        internal required Func<SdCardSessionImporter, IStreamingDevice, string, IProgress<ImportProgress>?, CancellationToken, Task<SdCardImportResult>>
            Import { get; init; }

        public Task<SdCardImportResult> ImportFromDeviceAsync(
            IStreamingDevice device, string fileName, IProgress<ImportProgress>? progress = null, CancellationToken ct = default, IReadOnlyList<string>? laterParts = null) =>
            Import(new SdCardSessionImporter(Contexts), device, fileName, progress, ct);
    }

    private sealed class Inline(Action<ImportProgress> report) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => report(value);
    }

    /// <summary>Records each message box instead of a window.</summary>
    private sealed class MessageBoxes : IMessageBoxService
    {
        internal List<(string Title, string Text)> Shown { get; } = [];

        public Task<MessageBoxResult> ShowAsync(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            Shown.Add((caption, messageBoxText));
            return Task.FromResult(MessageBoxResult.OK);
        }

        public Task<MessageBoxResult> ShowWithActionAsync(string messageBoxText, string caption, string actionLabel, MessageBoxImage icon) =>
            ShowAsync(messageBoxText, caption, MessageBoxButton.OK, icon);
    }
}
