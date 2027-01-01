using System.Text;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The SD card list marks the logs that the app has a complete imported session of, and Import All leaves them
/// out (#1286). A wrong mark is worse than none: the user can then delete the only copy of a log. These use the
/// real importer and the app's own database.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ImportedLogMarkTests : IDisposable
{
    private const string Serial = "nq-1286";
    private const string FileA = "log_20261224_101500.csv";
    private const string FileB = "log_20261224_111500.csv";
    private const string FileC = "log_20261224_121500.csv";
    private const string NoTime = "data.csv";
    private static readonly DateTime StartA = new(2026, 12, 24, 10, 15, 0);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "imported-mark-" + Guid.NewGuid().ToString("N"));

    private readonly MessageBoxes _messages = new();
    private readonly RecordingAppLogger _log = new();
    private readonly HashSet<int> _before;
    private readonly List<string> _downloads = [];
    private readonly HashSet<string> _damaged = [];
    private readonly HashSet<string> _cut = [];
    private readonly HashSet<string> _longer = [];
    private readonly HashSet<string> _unreadable = [];
    private Func<string, Exception> _error = name => new SdCardFileNotFoundException(name, -256, [], null);
    private bool _listsSizes = true;
    private RecordingStreamingDevice? _device;
    private DeviceLogsViewModel? _pane;

    public ImportedLogMarkTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        Directory.CreateDirectory(_directory);
        _before = [.. Stored().Select(s => s.ID)];
    }

    public void Dispose()
    {
        _pane?.Dispose();
        if (_device != null) { ConnectionManager.Instance.UnregisterConnectedDevice(_device); }

        // The app's own database is the store here, so a test takes its sessions out again.
        foreach (var session in Stored()) { Delete(session); }
        foreach (var session in LoggingManager.Instance.LoggingSessions.Where(s => !_before.Contains(s.ID)).ToList())
        {
            LoggingManager.Instance.LoggingSessions.Remove(session);
        }

        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Theory]
    [InlineData("complete", true)]
    [InlineData("serial in capitals", true)]
    [InlineData("failed", false)]
    [InlineData("importing", false)]
    [InlineData("another device", false)]
    [InlineData("another folder", false)]
    [InlineData("another start", false)]
    [InlineData("from before the log was kept", false)]
    [InlineData("raw counts", false)]
    [InlineData("another size", false)]
    [InlineData("from before the size was kept", false)]
    public async Task Only_a_complete_session_of_the_same_log_marks_the_row(string kind, bool marked)
    {
        Store(new LoggingSession
        {
            Name = "SD Import",
            SessionStart = kind == "another start" ? StartA.AddSeconds(1) : StartA,
            AnalogValuesAreRawCounts = kind == "raw counts",
            Status = kind switch
            {
                "failed" => SessionStatus.ImportFailed,
                "importing" => SessionStatus.Importing,
                _ => SessionStatus.Complete,
            },
            SourceDeviceSerial = kind switch
            {
                "serial in capitals" => Serial.ToUpperInvariant(),
                "another device" => "335",
                "from before the log was kept" => null,
                _ => Serial,
            },
            SourceLogBytes = kind switch
            {
                "another size" => LogBytes - 1,
                "from before the size was kept" => null,
                _ => LogBytes,
            },
            SourceLogPath = kind switch
            {
                "another folder" => "P002/" + FileA,
                "from before the log was kept" => null,
                _ => "P001/" + FileA,
            },
        });

        var vm = await Pane("P001/" + FileA, FileB);

        Assert.Equal([marked, false], vm.DeviceFiles.Select(f => f.IsImported));
    }

    /// <summary>Two boards that state no serial can both have a log of this name.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(DeviceSerials.NotStated)]
    public void A_device_with_no_serial_has_no_known_logs(string serial)
    {
        Store(new LoggingSession { Name = "SD Import", SessionStart = StartA, SourceDeviceSerial = serial, SourceLogPath = FileA, SourceLogBytes = LogBytes });

        Assert.Empty(new ImportedSessionStore(Contexts, _log).CompleteImportsFrom(serial));
    }

    [Fact]
    public async Task The_mark_comes_with_the_import_and_goes_with_the_session()
    {
        var vm = await Pane(FileA, FileB);
        Assert.DoesNotContain(vm.DeviceFiles, f => f.IsImported);

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        Assert.Equal([true, false], vm.DeviceFiles.Select(f => f.IsImported));

        // The user deletes the session in the other half of the pane and comes back.
        vm.SetViewVisible(false);
        Delete(Assert.Single(Stored()));
        vm.SetViewVisible(true);
        await vm.MarkImportedTask!;
        Assert.DoesNotContain(vm.DeviceFiles, f => f.IsImported);
    }

    [Fact]
    public async Task A_refresh_reads_the_marks_again()
    {
        var vm = await Pane(FileA);
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        Delete(Assert.Single(Stored()));

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.False(Assert.Single(vm.DeviceFiles).IsImported);
    }

    /// <summary>
    /// Review of PR #1599: the card can have more of a log than the app, under the same name and so with the same start. A user
    /// who trusts the mark deletes the only copy of the new readings.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_log_that_got_another_size_after_the_import_loses_its_mark_and_Import_all_imports_it(bool changes)
    {
        var vm = await Pane(FileA);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(vm.DeviceFiles).IsImported);
        Assert.Equal(LogBytes, Assert.Single(Stored()).SourceLogBytes);
        _downloads.Clear();

        if (changes) { _longer.Add(FileA); }
        _device!.SdCardFiles = Listing(FileA);
        await vm.RefreshFilesCommand.ExecuteAsync(null);
        Assert.Equal(!changes, Assert.Single(vm.DeviceFiles).IsImported);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        Assert.Equal(changes ? [FileA] : [], _downloads);
        Assert.Equal(changes ? [2000L, 2002L] : [2000L], Stored().Select(s => s.SampleCount!.Value).Order());
        Assert.True(Assert.Single(vm.DeviceFiles).IsImported);
    }

    /// <summary>Some firmware lists no sizes. The app then cannot know that the log is the one it has.</summary>
    [Fact]
    public async Task A_log_with_no_size_in_the_list_is_never_marked()
    {
        _listsSizes = false;
        var vm = await Pane(FileA);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal(SessionStatus.Complete, Assert.Single(Stored()).Status);
        Assert.False(vm.DeviceFiles[0].IsImported);
    }

    [Fact]
    public async Task Import_all_leaves_out_the_imported_logs_and_says_how_many()
    {
        var vm = await Pane(FileA, FileB, FileC);
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[1]);
        _downloads.Clear();

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, FileC], _downloads);
        Assert.Equal(3, Stored().Count);
        Assert.Equal(("Import Complete", "Imported 2 of 2 files. Skipped 1 file that is already imported."), _messages.Shown[^1]);
        Assert.All(vm.DeviceFiles, f => Assert.True(f.IsImported));
    }

    [Fact]
    public async Task Import_all_with_nothing_left_downloads_nothing_and_says_so()
    {
        var vm = await Pane(FileA, FileB);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        _downloads.Clear();

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Empty(_downloads);
        Assert.Equal(2, Stored().Count);
        Assert.Equal(
            ("Nothing to Import", "All 2 files are already imported. To import a file again, use the Import button on its row."),
            _messages.Shown[^1]);
        Assert.Equal(_messages.Shown[^1].Text, vm.ImportOutcomeMessage);
        Assert.False(vm.ImportOutcomeIsFailure);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Import_on_the_row_of_an_imported_log_imports_it_again()
    {
        var vm = await Pane(FileA);
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        Assert.Equal([FileA, FileA], _downloads);
        Assert.Equal(2, Stored().Count);
        Assert.Equal("Import Complete", _messages.Shown[^1].Title);
    }

    /// <summary>The mark on the screen can be older than the delete of the session.</summary>
    [Fact]
    public async Task Import_all_asks_the_database_and_not_the_mark_on_the_screen()
    {
        var vm = await Pane(FileA);
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        Delete(Assert.Single(Stored()));
        Assert.True(vm.DeviceFiles[0].IsImported);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, FileA], _downloads);
        Assert.Single(Stored());
    }

    [Fact]
    public async Task A_failed_import_is_not_marked_and_Import_all_tries_it_again()
    {
        _damaged.Add(FileA);
        var vm = await Pane(FileA);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        Assert.Equal(SessionStatus.ImportFailed, Assert.Single(Stored()).Status);
        Assert.False(vm.DeviceFiles[0].IsImported);

        _damaged.Clear();
        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, FileA], _downloads);
        Assert.Equal(SessionStatus.Complete, Assert.Single(Stored()).Status);
        Assert.True(vm.DeviceFiles[0].IsImported);
    }

    /// <summary>The app tells the user to keep this log, so it must not look like one that can be deleted.</summary>
    [Fact]
    public async Task A_log_that_was_not_imported_completely_is_not_marked()
    {
        _cut.Add(FileA);
        var vm = await Pane(FileA, FileB);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.All(Stored(), s => Assert.Equal(SessionStatus.Complete, s.Status));
        Assert.Equal([false, true], vm.DeviceFiles.Select(f => f.IsImported));
        Assert.Contains("incomplete", string.Join(' ', _messages.Shown.Select(m => m.Title + m.Text)), StringComparison.OrdinalIgnoreCase);
        Assert.Equal([null, FileB], Stored().OrderBy(s => s.SessionStart).Select(s => s.SourceLogPath));
        Assert.Equal([true, false], Stored().OrderBy(s => s.SessionStart).Select(s => s.IsPartialImport));
    }

    /// <summary>A card with cut recordings gave one more copy of each with every IMPORT ALL.</summary>
    [Fact]
    public async Task A_cut_log_is_imported_one_time_and_its_row_can_import_it_again()
    {
        _cut.Add(FileA);
        var vm = await Pane(FileA, FileB);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, FileB], _downloads.Order());
        var (title, text) = _messages.Shown[^1];
        Assert.Equal("Nothing to Import", title);
        Assert.StartsWith("1 file is already imported.\n\n1 file is only partially imported", text, StringComparison.Ordinal);
        Assert.Contains("Keep the original file. To try again, use the Import button on the row.\n  • " + FileA, text, StringComparison.Ordinal);
        Assert.False(vm.DeviceFiles.Single(f => f.FileName == FileA).IsImported);

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles.Single(f => f.FileName == FileA));
        Assert.Equal(3, _downloads.Count);
    }

    /// <summary>
    /// Two folders can hold a log of one name, time and size. The folder of the import can be off the list, such as after a
    /// change of the card.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cut_log_does_not_hide_the_log_of_the_same_name_in_another_folder(bool bothAreListed)
    {
        const string First = "P001/" + FileA, Second = "P002/" + FileA;
        _cut.UnionWith([First, Second]);
        var vm = await Pane(First);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        SdCardFile[] listed = [Listing(First)[0], Listing(Second)[0]];
        _device!.SdCardFiles = [.. listed.Where(file => bothAreListed || file.RelativePath == Second)];
        await vm.RefreshFilesCommand.ExecuteAsync(null);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([First, Second], _downloads);
    }

    /// <summary>An import by an earlier version does not say from which folder it is, so the log is imported again.</summary>
    [Fact]
    public async Task A_cut_log_of_an_import_with_no_path_is_imported_again()
    {
        _cut.Add(FileA);
        Store(new LoggingSession
        {
            Name = "SD Import - " + Path.GetFileNameWithoutExtension(FileA), SessionStart = StartA,
            SourceDeviceSerial = Serial, SourceLogBytes = LogBytes - 6,
        });
        var vm = await Pane(FileA);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA], _downloads);
    }

    /// <summary>Parts of one recording have one start, and can have one size. The name tells them apart.</summary>
    [Fact]
    public async Task A_cut_log_does_not_hide_a_later_part_of_its_recording()
    {
        var part = Path.ChangeExtension(FileA, null) + "-1.csv";
        _cut.Add(FileA);
        var vm = await Pane(FileA);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        _device!.SdCardFiles = AbstractStreamingDevice.MapSdCardFiles(
            [new SdCardFileInfo(FileA, StartA, LogBytes - 6), new SdCardFileInfo(part, null, LogBytes - 6)]);
        await vm.RefreshFilesCommand.ExecuteAsync(null);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, part], _downloads);
    }

    /// <summary>
    /// #1638: the board goes on in <c>-1</c> after a write error. IMPORT ALL imported each such part again every time.
    /// The rows come from the listing as Core gives it: with no time for a part.
    /// </summary>
    [Fact]
    public async Task The_parts_of_a_recording_are_imported_one_time()
    {
        var part = Path.ChangeExtension(FileA, null) + "-1.csv";
        var vm = await Pane(FileA);
        _device!.SdCardFiles = AbstractStreamingDevice.MapSdCardFiles(
            [new SdCardFileInfo(FileA, StartA, LogBytes), new SdCardFileInfo(part, null, LogBytes)]);
        await vm.RefreshFilesCommand.ExecuteAsync(null);
        Assert.Equal([StartA, StartA], vm.DeviceFiles.Select(f => f.CreatedDate));

        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, part], _downloads);
        Assert.Equal("Nothing to Import", _messages.Shown[^1].Title);
        Assert.All(vm.DeviceFiles, f => Assert.True(f.IsImported));
        var session = Assert.Single(Stored());
        Assert.Equal("SD Import - log_20261224_101500", session.Name);
        Assert.Equal(4000, session.SampleCount);
    }

    /// <summary>The app had three recordings with one start, and the user had to put them together.</summary>
    [Fact]
    public async Task An_import_of_the_first_log_takes_the_later_parts_with_it()
    {
        var vm = await PaneWithParts(3);

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles.Single(f => f.FileName == FileA));

        Assert.Equal([FileA, Part(1), Part(2)], _downloads);
        var (title, text) = _messages.Shown[^1];
        Assert.Equal("Import Complete", title);
        Assert.StartsWith($"Imported {FileA} — {6000:N0} samples from 2 channels.", text, StringComparison.Ordinal);
        Assert.Contains(SdCardImportGuidance.PartsJoined(3), text, StringComparison.Ordinal);
        Assert.Equal(6000, Assert.Single(Stored()).SampleCount);
        Assert.All(vm.DeviceFiles, file => Assert.True(file.IsImported));
    }

    [Fact]
    public async Task An_import_of_a_later_part_names_the_log_that_brings_all_of_them()
    {
        var vm = await PaneWithParts(3);

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles.Single(f => f.FileName == Part(1)));

        Assert.Equal([Part(1)], _downloads);
        Assert.Equal("More Logs to Import", _messages.Shown[^1].Title);
        Assert.EndsWith(
            $"This recording has 2 more logs on the SD card. To have all of it in one recording, import {FileA}. Not in the app now:\n  • {FileA}\n  • {Part(2)}",
            _messages.Shown[^1].Text, StringComparison.Ordinal);
    }

    /// <summary>Firmware 3.10.0 often leaves an empty log, and mostly as the first one. It does not count as a log that is missing.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task An_empty_log_does_not_change_which_import_brings_all(int empty)
    {
        var vm = await Pane(FileA);
        _device!.SdCardFiles = AbstractStreamingDevice.MapSdCardFiles([.. Enumerable.Range(0, 4).Reverse().Select(n =>
            new SdCardFileInfo(n == 0 ? FileA : Part(n), n == 0 ? StartA : null, n == empty ? 0 : LogBytes))]);
        await vm.RefreshFilesCommand.ExecuteAsync(null);

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles.Single(f => f.FileName == Part(3)));

        Assert.EndsWith(
            $"This recording has 2 more logs on the SD card. To have all of it in one recording, import {FileA}. Not in the app now:\n" +
            string.Join("\n", new[] { FileA, Part(1), Part(2) }.Where((_, n) => n != empty).Select(name => $"  • {name}")),
            _messages.Shown[^1].Text, StringComparison.Ordinal);
    }

    /// <summary>One bad log must not cost the ones before it, and nothing says when the one after it began.</summary>
    [Fact]
    public async Task A_part_that_cannot_be_downloaded_ends_the_join_and_is_named()
    {
        var vm = await PaneWithParts(4);
        _unreadable.Add(Part(2));

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles.Single(f => f.FileName == FileA));

        var (title, text) = _messages.Shown[^1];
        Assert.Equal("More Logs to Import", title);
        Assert.Contains($"The app could not get {Part(2)}. ", text, StringComparison.Ordinal);
        Assert.EndsWith($"import these logs too:\n  • {Part(2)}\n  • {Part(3)}", text, StringComparison.Ordinal);
        Assert.Equal(4000, Assert.Single(Stored()).SampleCount);
        Assert.Equal([FileA, Part(1)], vm.DeviceFiles.Where(f => f.IsImported).Select(f => f.FileName).Order(StringComparer.Ordinal).Reverse());
    }

    /// <summary>IMPORT ALL goes on with the logs after the bad one, and a second one tries only what is missing.</summary>
    [Fact]
    public async Task Import_all_imports_the_parts_after_a_bad_one_on_their_own()
    {
        var vm = await PaneWithParts(4);
        _unreadable.Add(Part(2));

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, Part(1), Part(2), Part(2), Part(3)], _downloads);
        Assert.Equal("Partial Import", _messages.Shown[^1].Title);
        Assert.StartsWith("Imported 3 of 4 files.", _messages.Shown[^1].Text, StringComparison.Ordinal);
        Assert.Equal([2000L, 4000L], Stored().Select(s => s.SampleCount!.Value).Order());

        _unreadable.Clear();
        _downloads.Clear();
        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([Part(2)], _downloads);
    }

    /// <summary>A card that does not answer does so for each log: a second request would only wait again.</summary>
    [Fact]
    public async Task Import_all_stops_at_a_part_when_the_card_fails_and_keeps_the_parts_before_it()
    {
        var vm = await PaneWithParts(4);
        _unreadable.Add(Part(2));
        _error = name => new SdCardTransferStalledException(name, bytesReceived: 0, SdCardTransferStallReason.TransferTimeout, TimeSpan.FromSeconds(90));

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, Part(1), Part(2)], _downloads);
        Assert.Equal("Import Stopped", _messages.Shown[^1].Title);
        Assert.Contains($"Import stopped at {Part(2)}: ", _messages.Shown[^1].Text, StringComparison.Ordinal);
        Assert.Equal(4000, Assert.Single(Stored()).SampleCount);
    }

    /// <summary>An earlier version imported the first log alone. IMPORT ALL must not import it a second time.</summary>
    [Fact]
    public async Task Import_all_imports_only_the_parts_that_are_new()
    {
        var vm = await Pane(FileA);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        _device!.SdCardFiles = Parts(3);
        await vm.RefreshFilesCommand.ExecuteAsync(null);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, Part(2), Part(1)], _downloads); // in the order of the list
        Assert.Equal(3, Stored().Count);
    }

    /// <summary>A part that grew on the card has readings that the app has not.</summary>
    [Fact]
    public async Task A_later_part_that_changed_loses_its_mark()
    {
        var vm = await PaneWithParts(2);
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles.Single(f => f.FileName == FileA));

        _device!.SdCardFiles = AbstractStreamingDevice.MapSdCardFiles(
            [new SdCardFileInfo(FileA, StartA, LogBytes), new SdCardFileInfo(Part(1), null, LogBytes + 20)]);
        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.True(vm.DeviceFiles.Single(f => f.FileName == FileA).IsImported);
        Assert.False(vm.DeviceFiles.Single(f => f.FileName == Part(1)).IsImported);
    }

    private static string Part(int number) => $"{Path.ChangeExtension(FileA, null)}-{number}.csv";

    /// <summary>A recording in <paramref name="logs"/> logs, as Core lists it: a later part has no time. The last one comes first.</summary>
    private static List<SdCardFile> Parts(int logs) => [.. AbstractStreamingDevice.MapSdCardFiles(
        [.. Enumerable.Range(1, logs - 1).Reverse().Select(n => new SdCardFileInfo(Part(n), null, LogBytes)), new SdCardFileInfo(FileA, StartA, LogBytes)])];

    private async Task<DeviceLogsViewModel> PaneWithParts(int logs)
    {
        var vm = await Pane(FileA);
        _device!.SdCardFiles = Parts(logs);
        await vm.RefreshFilesCommand.ExecuteAsync(null);
        return vm;
    }

    /// <summary>The person decides on this text whether to erase what can be the only copy.</summary>
    [Theory]
    [InlineData("whole", "The app has all of this log, in Logged Data.")]
    [InlineData("cut", "The app has only a part of this log. The rest is only on the card.")]
    [InlineData("session deleted", "The app does not show this log as imported. If you need the data, import the log first.")]
    [InlineData("not imported", "The app does not show this log as imported. If you need the data, import the log first.")]
    public async Task The_question_before_a_delete_says_if_the_app_has_the_log(string kind, string expected)
    {
        if (kind == "cut") { _cut.Add(FileA); }
        var vm = await Pane(FileA);
        if (kind != "not imported") { await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]); }
        if (kind == "session deleted") { Delete(Assert.Single(Stored())); }

        var delete = vm.DeleteFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        await Eventually.True(() => vm.ConfirmOverlay.IsOpen);

        Assert.EndsWith("You cannot undo this. " + expected, vm.ConfirmOverlay.Message, StringComparison.Ordinal);
        vm.ConfirmOverlay.NegativeCommand.Execute(null);
        await delete;
    }

    /// <summary>Review of PR #1833: the user can delete the session while the pane is hidden, and the question then told the old state.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_hidden_pane_takes_back_a_delete_question_that_is_not_open_yet(bool returns)
    {
        var database = new DatabaseThatCanFail();
        var vm = await Pane(database, FileA);
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        database.Gate.Reset();

        var delete = vm.DeleteFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        vm.SetViewVisible(false);
        if (returns) { vm.SetViewVisible(true); }
        database.Gate.Set();
        await delete.WaitAsync(TimeSpan.FromSeconds(30));
        if (returns) { await vm.MarkImportedTask!; }

        Assert.False(vm.ConfirmOverlay.IsOpen);
    }

    /// <summary>A board split a recording of 90 s, and the import of its first log said "Import Complete".</summary>
    [Fact]
    public async Task An_import_of_one_part_names_the_parts_that_the_app_does_not_have()
    {
        string Part(int number) => $"{Path.ChangeExtension(FileA, null)}-{number}.csv";
        var vm = await Pane(FileA);
        _device!.SdCardFiles = AbstractStreamingDevice.MapSdCardFiles(
        [
            new SdCardFileInfo(Part(10), null, LogBytes), new SdCardFileInfo(Part(2), null, LogBytes), new SdCardFileInfo(FileA, StartA, LogBytes),
            new SdCardFileInfo(Part(3), null, 0), new SdCardFileInfo(FileB, StartA.AddHours(1), LogBytes),
        ]);
        await vm.RefreshFilesCommand.ExecuteAsync(null);
        Task Import(string name) => vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles.Single(f => f.FileName == name));

        await Import(FileA);
        Assert.Equal("More Logs to Import", _messages.Shown[^1].Title);
        Assert.EndsWith(
            $"This recording has 2 more logs on the SD card. To have all of it, import these logs too:\n  • {Part(2)}\n  • {Part(10)}",
            _messages.Shown[^1].Text, StringComparison.Ordinal);
        Assert.True(vm.ImportOutcomeIsWarning);

        await Import(Part(10));
        Assert.EndsWith(
            $"This recording has 1 more log on the SD card. To have all of it, import this log too:\n  • {Part(2)}",
            _messages.Shown[^1].Text, StringComparison.Ordinal);

        await Import(Part(2));
        Assert.Equal("Import Complete", _messages.Shown[^1].Title);
        Assert.DoesNotContain("more log", _messages.Shown[^1].Text, StringComparison.Ordinal);
        Assert.False(vm.ImportOutcomeIsWarning);
    }

    /// <summary>Review of PR #1831: the card has the only copy of the rest of the cut log.</summary>
    [Fact]
    public async Task An_import_of_one_part_names_a_part_that_the_app_has_only_partly()
    {
        var part = Path.ChangeExtension(FileA, null) + "-1.csv";
        _cut.Add(FileA);
        var vm = await Pane(FileA);
        _device!.SdCardFiles = AbstractStreamingDevice.MapSdCardFiles(
            [new SdCardFileInfo(FileA, StartA, LogBytes - 6), new SdCardFileInfo(part, null, LogBytes)]);
        await vm.RefreshFilesCommand.ExecuteAsync(null);
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles.Single(f => f.FileName == FileA));

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles.Single(f => f.FileName == part));

        var (title, text) = _messages.Shown[^1];
        Assert.Equal("Partial Import", title);
        Assert.EndsWith(
            "Of the same recording, 1 file is only partially imported, because some of its readings cannot be used. Keep the original file. "
            + "To try again, use the Import button on the row.\n  • " + FileA, text, StringComparison.Ordinal);
        Assert.True(vm.ImportOutcomeIsWarning);
    }

    /// <summary>A later log can have the same name, so the app cannot know that it is imported.</summary>
    [Fact]
    public async Task A_log_with_no_time_in_its_name_is_never_marked()
    {
        var vm = await Pane(NoTime);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        Assert.Equal(SessionStatus.Complete, Assert.Single(Stored()).Status);
        Assert.False(vm.DeviceFiles[0].IsImported);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([NoTime, NoTime], _downloads);
    }

    [Fact]
    public async Task The_list_shows_also_when_the_marks_cannot_be_read()
    {
        var vm = await Pane(new BrokenDatabase(), FileA);

        Assert.Equal(SdCardState.Ok, vm.SdCardState);
        Assert.False(vm.DeviceFiles[0].IsImported);
        Assert.Contains(_log.Warnings, w => w.Contains("already imported", StringComparison.Ordinal));
        Assert.Empty(_log.Errors);
    }

    /// <summary>The session is deleted, and the mark on the screen is old. Its log on the card is the only copy.</summary>
    [Fact]
    public async Task Import_all_imports_a_marked_log_when_the_marks_cannot_be_read()
    {
        var database = new DatabaseThatCanFail();
        var vm = await Pane(database, FileA);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        Assert.True(vm.DeviceFiles[0].IsImported);
        Delete(Assert.Single(Stored()));

        database.Fails = 1;
        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, FileA], _downloads);
        Assert.Single(Stored());
    }

    private static IDbContextFactory<LoggingContext> Contexts =>
        Daqifi.Desktop.App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>();

    /// <summary>The sessions of this test in the database.</summary>
    private List<LoggingSession> Stored()
    {
        using var context = Contexts.CreateDbContext();
        return [.. context.Sessions.AsNoTracking().AsEnumerable().Where(s => _before?.Contains(s.ID) != true)];
    }

    private static void Store(LoggingSession session)
    {
        using var context = Contexts.CreateDbContext();
        session.ID = SessionIdAllocator.NextSessionId(context);
        context.Sessions.Add(session);
        context.SaveChanges();
    }

    private static void Delete(LoggingSession session) =>
        new SessionDataRepository(Contexts, new RecordingAppLogger()).DeleteSession(session);

    private Task<DeviceLogsViewModel> Pane(params string[] paths) => Pane(Contexts, paths);

    /// <summary>The device logs of a board that holds the logs <paramref name="paths"/>, on the desktop and on the phone.</summary>
    private async Task<DeviceLogsViewModel> Pane(IDbContextFactory<LoggingContext> database, params string[] paths)
    {
        _device = new RecordingStreamingDevice(Serial)
        {
            SdCardFiles = Listing(paths),
            SdCardConfiguration = new SdCardDeviceConfiguration
            {
                AnalogPortCount = 2,
                DigitalPortCount = 0,
                TimestampFrequencyHz = 50_000_000,
                DeviceSerialNumber = Serial,
                DevicePartNumber = "Nq1",
                FirmwareVersion = "3.9.1",
                CalibrationValues = Enumerable.Repeat((1.0, 0.0), 2).ToArray(),
                FullScaleCount = 4096,
                PortRange = Enumerable.Repeat(10.0, 2).ToArray(),
                InternalScaleM = Enumerable.Repeat(1.0, 2).ToArray(),
            },
            OnDownload = (name, _) =>
            {
                _downloads.Add(name);
                if (_unreadable.Contains(name)) { throw _error(name); }
                var file = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".csv");
                File.WriteAllText(file, Log(damaged: _damaged.Contains(name), longer: _longer.Contains(name))[..^(_cut.Contains(name) ? 6 : 0)], Encoding.ASCII);
                return Task.FromResult(new SdCardDownloadResult
                {
                    FileName = name, SizeInBytes = new FileInfo(file).Length, Duration = TimeSpan.Zero, FilePath = file,
                });
            },
        };
        ConnectionManager.Instance.RegisterConnectedDevice(_device);
        var vm = _pane = new DeviceLogsViewModel(_log, importer: null, _messages) { Database = database };
        vm.SetViewVisible(true);
        if (vm.InitialRefreshTask != null) { await vm.InitialRefreshTask; }

        // The order of the test, not newest first.
        vm.DeviceFiles = [.. vm.DeviceFiles.OrderBy(f => f.CreatedDate)];
        Assert.Equal(paths, vm.DeviceFiles.Select(f => f.RelativePath));
        return vm;
    }

    /// <summary>What the board lists: the sizes that its files have.</summary>
    private List<SdCardFile> Listing(params string[] paths) => [.. paths.Select((path, i) => new SdCardFile
    {
        FileName = Path.GetFileName(path),
        RelativePath = path,
        // Core reads it from the name.
        CreatedDate = path == NoTime ? DateTime.MinValue : StartA.AddHours(i),
        SizeInBytes = _listsSizes ? Log(damaged: false, _longer.Contains(path)).Length - (_cut.Contains(path) ? 6 : 0) : null,
    })];

    /// <summary>The size of a whole log.</summary>
    private static long LogBytes { get; } = Log(damaged: false).Length;

    /// <summary>
    /// A log of 2 channels. A damaged one has a row that no board writes, after the first stored batch. A longer one has one row more.
    /// </summary>
    private static string Log(bool damaged, bool longer = false)
    {
        var csv = new StringBuilder("# Device: Nyquist 1\n# Timestamp Tick Rate: 50000000 Hz\nain0_ts,ain0_val,ain1_ts,ain1_val\n");
        for (var i = 0; i < (longer ? 1001 : 1000); i++)
        {
            var ticks = (i + 1) * 4_200_000L;
            csv.Append(ticks).Append(damaged && i == 700 ? ",0.123," : $",{i},").Append(ticks).Append(',').Append(i + 1).Append('\n');
        }

        return csv.ToString();
    }

    private sealed class BrokenDatabase : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext() => throw new InvalidOperationException("The database cannot be opened.");
    }

    private sealed class DatabaseThatCanFail : IDbContextFactory<LoggingContext>
    {
        /// <summary>How many of the next reads fail.</summary>
        internal int Fails { get; set; }

        /// <summary>A read waits for it.</summary>
        internal ManualResetEventSlim Gate { get; } = new(true);

        public LoggingContext CreateDbContext()
        {
            Assert.True(Gate.Wait(TimeSpan.FromSeconds(30)));
            return Fails-- > 0 ? throw new InvalidOperationException("The database is busy.") : Contexts.CreateDbContext();
        }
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
