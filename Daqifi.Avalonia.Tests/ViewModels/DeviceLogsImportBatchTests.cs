using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// What <c>DeviceLogsViewModel</c> decides while an SD card import is running: which files it asks
/// the importer for, when it stops asking, and when a failure is allowed to paint the card-wide
/// error panel.
///
/// <para>
/// <see cref="ImportAllSummaryTests"/> covers the other half — how a finished
/// <c>ImportAllOutcome</c> is worded — but it builds the outcome by hand, so nothing until now
/// exercised the loop that FILLS it. That loop holds the decision
/// <see cref="Daqifi.Desktop.ViewModels.SdCardFailure.IsCardUnavailable"/> exists for: a failure
/// that might be about one file is skipped and the batch carries on, while a failure that is about
/// the card stops it. Getting that backwards is silent and expensive — the file list comes back in
/// the same order every time, so aborting on a per-file fault makes every file listed after it
/// permanently unreachable through IMPORT ALL, and carrying on past a card-wide one grinds the user
/// through one multi-second failure per remaining file.
/// </para>
///
/// <para>
/// These drive the view model through <c>ISdCardSessionImporter</c>, the injection seam on its
/// internal constructor. The success path is deliberately absent: a persisted import calls
/// <c>AddImportedSession</c>, which reaches <c>LoggingManager.Instance</c> — a singleton whose
/// constructor resolves off <c>App.ServiceProvider</c>, null outside the app host — through
/// <c>Dispatcher.UIThread.Invoke</c>, which never returns in a process with no pumped dispatcher.
/// Both are global, neither is injectable here, and this project builds no application lifetime
/// (see its csproj). So everything below keeps the importer on a path that does not persist a
/// session: a skip, or a throw.
/// </para>
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DeviceLogsImportBatchTests : IDisposable
{
    private const string FileA = "LOG_0001.bin";
    private const string FileB = "LOG_0002.bin";
    private const string FileC = "LOG_0003.bin";

    private readonly List<IStreamingDevice> _registered = [];
    private readonly RecordingMessageBox _dialogs = new();

    /// <summary>Every pane this test opened, disposed on teardown so it ignores later tests' devices (#833).</summary>
    private readonly List<DeviceLogsViewModel> _panes = [];

    public void Dispose()
    {
        foreach (var pane in _panes)
        {
            pane.Dispose();
        }

        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
        }
    }

    #region Which files the batch asks for
    [Fact]
    public async Task Import_all_asks_the_importer_for_every_listed_file_in_order()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, FileB, FileC], importer.Requested);
    }

    /// <summary>
    /// The reason <c>IsCardUnavailable</c> is documented as "deliberately narrow": a fault the
    /// device attributes to one file must not cost the user the files listed after it.
    /// </summary>
    [Fact]
    public async Task A_failure_that_may_be_this_one_file_skips_it_and_the_batch_carries_on()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        importer.Failures[FileB] = new SdCardTransferErrorException(FileB, bytesReceived: 4096);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, FileB, FileC], importer.Requested);

        // And the failed file is named in the summary so the user can retry it on its own: B went
        // through the catch's skip, A and C through the no-session skip, so all three are counted.
        var summary = ImportAllSummary();
        Assert.Contains("Skipped 3 file(s).", summary);
        Assert.Contains($"• {FileB}", summary);
        Assert.DoesNotContain("Import stopped", summary);
    }

    /// <summary>#1307: the busy overlay stayed behind the summary although the batch was over.</summary>
    [Fact]
    public async Task The_busy_overlay_is_gone_when_the_summary_opens()
    {
        var (vm, _, _) = await PaneWithThreeFiles();
        bool? busy = null;
        _dialogs.OnShow = () => busy = vm.IsBusy;

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.False(busy);
    }

    /// <summary>
    /// And the other side of it: with no card in the slot every remaining file would fail the same
    /// way, so the batch stops instead of re-proving it once per file.
    /// </summary>
    [Fact]
    public async Task A_card_wide_failure_stops_the_batch_instead_of_re_failing_every_file()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        importer.Failures[FileB] = new SdCardNotPresentException(rawDeviceResponse: []);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, FileB], importer.Requested);
        Assert.DoesNotContain(FileC, importer.Requested);

        // Reported as where the run stopped, not as one more skipped file, and never as complete (#1346).
        var summary = ImportStoppedSummary(vm);
        Assert.StartsWith($"Imported 0 of 3 files.\n\nImport stopped at {FileB}:", summary);
        Assert.Contains("Skipped 1 file(s).", summary);
        Assert.DoesNotContain($"• {FileB}", summary);
    }

    /// <summary>A full disk takes no later log either. Before, IMPORT ALL downloaded each of them and failed again.</summary>
    [Theory]
    [InlineData(13, true)] // full
    [InlineData(8, true)] // read-only
    [InlineData(19, false)] // a constraint: can be about one log
    public async Task A_database_that_takes_no_data_stops_the_batch_and_the_card_stays_good(int sqliteCode, bool stops)
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        importer.Failures[FileB] = new SqliteException("SQLite Error", sqliteCode);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal(stops ? [FileA, FileB] : [FileA, FileB, FileC], importer.Requested);
        Assert.Equal(SdCardState.Ok, vm.SdCardState);
        if (stops)
        {
            var guidance = sqliteCode == 13 ? SdCardFailureClassifier.LOCAL_DISK_FULL_GUIDANCE : SdCardFailureClassifier.LOCAL_DATABASE_GUIDANCE;
            Assert.StartsWith($"Imported 0 of 3 files.\n\nImport stopped at {FileB}: {guidance}", ImportStoppedSummary(vm));
        }
    }

    /// <summary>
    /// A stall is the case where the same exception type has to fall on both sides of that line.
    /// The per-read stall fires on a momentary gap on a healthy device, so it costs one file; the
    /// whole-transfer deadline and a closed transport are statements about the device, so they end
    /// the run. The classifier decides which (<see cref="SdCardFailureClassifierTests"/>); this
    /// pins that the loop acts on the answer.
    /// </summary>
    [Theory]
    [InlineData(SdCardTransferStallReason.NoDataReceived, true)]
    [InlineData(SdCardTransferStallReason.TransferTimeout, false)]
    [InlineData(SdCardTransferStallReason.TransportClosed, false)]
    public async Task A_stall_ends_the_batch_only_when_it_is_evidence_about_the_device(
        SdCardTransferStallReason reason, bool laterFilesStillTried)
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        importer.Failures[FileB] =
            new SdCardTransferStalledException(FileB, bytesReceived: 0, reason, TimeSpan.FromSeconds(90));

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal(laterFilesStillTried, importer.Requested.Contains(FileC));
    }

    /// <summary>
    /// Nothing threw — the importer simply produced no finished session, which is what an empty log
    /// left by an interrupted logging session does. That is a skip, not a stop.
    /// </summary>
    [Fact]
    public async Task A_file_that_produced_no_session_is_skipped_and_the_batch_carries_on()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        // Every response this fake gives is a non-persisted one, so all three took the skip path.
        Assert.Equal([FileA, FileB, FileC], importer.Requested);

        // Carrying on is only half of it: each empty log must be COUNTED as skipped, not dropped
        // from the summary and not counted as imported, and the importer's guidance read out once.
        var summary = ImportAllSummary();
        Assert.StartsWith("Imported 0 of 3 files.", summary);
        Assert.Contains("Skipped 3 file(s).", summary);
        Assert.Contains($"• {FileA}", summary);
        Assert.Contains($"• {FileB}", summary);
        Assert.Contains($"• {FileC}", summary);
        Assert.Equal(2, summary.Split(RecordingSessionImporter.NoSamplesGuidance).Length); // exactly once
    }

    /// <summary>
    /// The connectivity re-check at the top of each iteration. Without it the loop would keep
    /// issuing downloads against a dead transport — <c>CoreDevice</c> stays non-null, so the
    /// downstream null-guard still passes.
    /// </summary>
    [Fact]
    public async Task A_device_that_goes_away_mid_batch_stops_the_run()
    {
        var (vm, device, importer) = await PaneWithThreeFiles();
        importer.OnImport = file =>
        {
            if (file == FileA)
            {
                device.IsConnected = false;
            }
        };

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA], importer.Requested);
        Assert.StartsWith(
            "Imported 0 of 3 files.\n\nImport stopped early: the device disconnected.", ImportStoppedSummary(vm));
    }
    #endregion

    #region When a failure is allowed to paint the card-wide panel
    /// <summary>
    /// <c>HasFiles</c> requires <c>SdCardState == Ok</c>, so painting the card-wide Error panel for
    /// a single bad file would hide the whole list while the batch was still importing the rest of
    /// it — a sticky panel contradicting the summary the run ends with.
    /// </summary>
    [Fact]
    public async Task A_per_file_failure_leaves_the_card_panel_alone()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        importer.Failures[FileB] = new SdCardTransferErrorException(FileB, bytesReceived: 4096);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal(SdCardState.Ok, vm.SdCardState);
    }

    [Fact]
    public async Task A_card_wide_failure_paints_the_card_panel()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        importer.Failures[FileB] = new SdCardNotPresentException(rawDeviceResponse: []);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal(SdCardState.NotPresent, vm.SdCardState);
    }

    /// <summary>
    /// #815: after a card-wide failure the old rows are still in <c>DeviceFiles</c>, under the error
    /// panel. A second Import All would only fail the same way, so the command asks for nothing.
    /// The button is disabled too (<c>IsEnabled</c> binds <c>HasFiles</c>, pinned by the view tests).
    /// </summary>
    [Fact]
    public async Task Import_all_asks_for_nothing_while_the_card_panel_shows_an_error()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        importer.Failures[FileB] = new TransportNotConnectedException();
        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        Assert.Equal(SdCardState.Error, vm.SdCardState);
        Assert.NotEmpty(vm.DeviceFiles);
        var before = importer.Requested.Count;

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal(before, importer.Requested.Count);
        Assert.False(vm.HasFiles);
    }

    /// <summary>
    /// A single import snapshots the device it started on, so a selection change while it runs can
    /// neither retarget the download nor misattribute its failure. Reading <c>SelectedDevice</c>
    /// again in the failure path instead would satisfy the "still the selected device" guard and
    /// paint the card-wide panel over a second device whose card is fine.
    /// </summary>
    [Fact]
    public async Task A_failure_is_not_painted_onto_a_device_the_user_moved_to_mid_import()
    {
        var a = Device("AAAA0001", FileA);
        var b = Device("BBBB0002", FileB);
        Register(a);
        Register(b);

        var importer = new RecordingSessionImporter();
        var vm = OpenPane(importer);
        await Settle(vm);
        Assert.Same(a, vm.SelectedDevice);
        Assert.Equal(SdCardState.Ok, vm.SdCardState);

        importer.Failures[FileA] = new SdCardNotPresentException(rawDeviceResponse: []);
        // The user moves to B during A's download. B's automatic listing now waits for
        // the import to end. Catch even a transient failure painted over B before it lists.
        var statesOnB = new List<SdCardState>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.SdCardState) && ReferenceEquals(vm.SelectedDevice, b))
            {
                statesOnB.Add(vm.SdCardState);
            }
        };
        importer.OnImport = _ => vm.SelectedDevice = b;

        await vm.ImportFileCommand.ExecuteAsync(new SdCardFile { FileName = FileA });
        await Settle(vm);

        Assert.DoesNotContain(SdCardState.NotPresent, statesOnB);
        Assert.Same(a, Assert.Single(importer.Devices));
        Assert.Same(b, vm.SelectedDevice);
        Assert.Equal(SdCardState.Ok, vm.SdCardState);
    }
    #endregion

    #region DELETE ALL and imports never overlap (#682)
    /// <summary>
    /// #682 review: DELETE ALL holds the shell's store while it replaces the database. An import
    /// started then would write into the file being replaced, or into the new one just before the
    /// purge deletes it. Neither command asks the importer for anything, and the user is told why.
    /// </summary>
    [Fact]
    public async Task Import_all_and_import_file_while_delete_all_holds_the_store_ask_for_nothing_and_say_why()
    {
        var store = new SessionStoreGate();
        var (vm, _, importer) = await PaneWithThreeFiles(store);
        using var purge = store.TryBeginPurge();
        Assert.NotNull(purge);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        await vm.ImportFileCommand.ExecuteAsync(new SdCardFile { FileName = FileA });

        Assert.Empty(importer.Requested);
        Assert.Equal(2, _dialogs.Shown.Count(d => d.Caption == "Cannot Import" && d.Text == SessionStoreGate.WaitForDeleteAll));
        Assert.False(vm.IsBusy);
    }

    /// <summary>
    /// The other order: an import holds the store from its first file to its end, so DELETE ALL
    /// cannot claim it meanwhile; when the import ends (here with every file skipped, and with a
    /// card-wide failure) the store is free.
    /// </summary>
    [Fact]
    public async Task An_import_holds_the_store_until_it_ends()
    {
        var store = new SessionStoreGate();
        var (vm, _, importer) = await PaneWithThreeFiles(store);
        var purgeDuringImport = new List<string>();
        importer.OnImport = _ =>
        {
            using var claim = store.TryBeginPurge();
            purgeDuringImport.Add(claim is null ? "refused" : "claimed");
        };

        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        using (var afterBatch = store.TryBeginPurge()) { Assert.NotNull(afterBatch); }

        importer.Failures[FileA] = new SdCardNotPresentException(rawDeviceResponse: []);
        await vm.ImportFileCommand.ExecuteAsync(new SdCardFile { FileName = FileA });
        using (var afterFailure = store.TryBeginPurge()) { Assert.NotNull(afterFailure); }

        Assert.Equal(["refused", "refused", "refused", "refused"], purgeDuringImport);
    }
    #endregion

    #region Cancel (#1252)
    /// <summary>
    /// Only stops a hang. The stalled import waits on its token and on nothing else, so one that a
    /// Cancel does not reach never ends. The limit was 2 s, but on a busy runner a cancel can wait
    /// longer than that for a pool thread (#1315).
    /// </summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The defect: a download from a card that sends nothing held the pane for the 90 s stall
    /// timeout, with no way out. Cancel ends it at once. The user gets no message about what they did
    /// themselves: Core puts the board back (daqifi-core#1221).
    /// </summary>
    [Fact]
    public async Task Cancel_ends_a_stalled_download_at_once_and_says_nothing()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        importer.StallsOn = FileA;

        var import = vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        await importer.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(vm.IsBusy);
        Assert.True(vm.CanCancelBusyOperation);
        Assert.True(vm.CancelBusyOperationCommand.CanExecute(null));

        vm.CancelBusyOperationCommand.Execute(null);
        await import.WaitAsync(HangGuard);

        Assert.False(vm.IsBusy);
        Assert.False(vm.CanCancelBusyOperation);
        Assert.Empty(_dialogs.Shown);
        Assert.Equal(string.Empty, vm.ImportOutcomeMessage);
    }

    /// <summary>
    /// An import took minutes and did not keep the computer awake, so a phone locked its screen and iOS
    /// suspended the app. It holds one request until the import ends, however it ends, and none
    /// while the outcome waits for the user.
    /// </summary>
    [Theory]
    [InlineData("complete", false)]
    [InlineData("complete", true)]
    [InlineData("failure", false)]
    [InlineData("failure", true)]
    [InlineData("connection lost", false)]
    [InlineData("connection lost", true)]
    [InlineData("cancel", false)]
    [InlineData("cancel", true)]
    public async Task An_import_keeps_the_computer_awake_until_it_ends(string end, bool all)
    {
        var (vm, device, importer) = await PaneWithThreeFiles();
        var keepAwake = new RecordingKeepAwake();
        vm.KeepAwake = keepAwake;
        var during = new List<int>();
        var behindDialog = new List<int>();
        _dialogs.OnShow = () => behindDialog.Add(keepAwake.Held);
        importer.OnImport = _ =>
        {
            during.Add(keepAwake.Held);
            if (end == "connection lost") { device.IsConnected = false; }
        };
        if (end == "failure") { importer.Failures[FileA] = new SdCardNotPresentException(rawDeviceResponse: []); }
        if (end == "connection lost")
        {
            importer.Failures[FileA] = new SdCardTransferStalledException(
                FileA, bytesReceived: 0, SdCardTransferStallReason.TransportClosed, TimeSpan.FromSeconds(1));
        }

        if (end == "cancel") { importer.StallsOn = FileA; }

        var import = all ? vm.ImportAllFilesCommand.ExecuteAsync(null) : vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        if (end == "cancel")
        {
            await importer.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(15));
            vm.CancelBusyOperationCommand.Execute(null);
        }

        await import.WaitAsync(HangGuard);

        Assert.NotEmpty(during);
        Assert.All(during, held => Assert.Equal(1, held));
        Assert.All(behindDialog, held => Assert.Equal(0, held));
        Assert.Equal(0, keepAwake.Held);
    }

    /// <summary>
    /// After a cancel the pane is usable: the next import gets a token that is not cancelled, so
    /// it runs to its end.
    /// </summary>
    [Fact]
    public async Task An_import_after_a_cancel_runs_to_its_end()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        importer.StallsOn = FileA;
        var import = vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        await importer.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(15));
        vm.CancelBusyOperationCommand.Execute(null);
        await import.WaitAsync(HangGuard);

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[1]);

        Assert.Equal([FileA, FileB], importer.Requested);
        Assert.Equal([false, false], importer.ArrivedCancelled);
        Assert.Contains(RecordingSessionImporter.NoSamplesGuidance, Assert.Single(_dialogs.Shown).Text);
    }

    /// <summary>
    /// IMPORT ALL stops at the file it was on and asks for no more. The file it stopped is not a
    /// skip, and the summary says that the user cancelled.
    /// </summary>
    [Fact]
    public async Task Cancel_stops_import_all_at_the_file_it_is_on()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        importer.StallsOn = FileB;

        var batch = vm.ImportAllFilesCommand.ExecuteAsync(null);
        await importer.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(15));
        vm.CancelBusyOperationCommand.Execute(null);
        await batch.WaitAsync(HangGuard);

        Assert.Equal([FileA, FileB], importer.Requested);
        Assert.False(vm.IsBusy);
        var summary = Assert.Single(_dialogs.Shown, d => d.Caption == "Import Cancelled").Text;
        Assert.Equal("Import Cancelled", vm.ImportOutcomeTitle);
        Assert.True(vm.ImportOutcomeIsWarning);
        Assert.StartsWith("Imported 0 of 3 files.", summary);
        Assert.Contains("you cancelled it", summary);
        Assert.Contains($"• {FileA}", summary);
        Assert.DoesNotContain($"• {FileB}", summary);
    }

    /// <summary>
    /// Bytes that arrive after a Cancel do not write over "Cancelling...", and the bar does not stay
    /// filled. Before the Cancel the bar shows the part that arrived.
    /// </summary>
    [Fact]
    public async Task Bytes_after_a_cancel_do_not_replace_the_cancelling_text()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        var clock = new Views.ManualClock();
        vm.BusyClock = clock;
        importer.StallsOn = FileA;
        var import = vm.ImportFileCommand.ExecuteAsync(new SdCardFile { FileName = FileA, SizeInBytes = 1000 });
        await importer.Stalled.Task.WaitAsync(HangGuard);
        importer.Progress!.Report(ImportProgress.Downloading(250));
        clock.FireTimers();
        Assert.Equal($"Downloading {FileA}...\n250 of 1000 B", vm.BusyMessage);
        Assert.Equal(25, vm.BusyPercent);
        Assert.False(vm.IsBusyBarMoving);

        // Read in the same step as the Cancel: the import ends soon after it, on another thread.
        var after = new List<(string, int?, bool)>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(vm.BusyMessage) || !vm.BusyMessage.StartsWith("Cancelling")) { return; }
            importer.Progress!.Report(ImportProgress.Downloading(500));
            clock.FireTimers();
            after.Add((vm.BusyMessage, vm.BusyPercent, vm.IsBusyBarMoving));
        };
        vm.CancelBusyOperationCommand.Execute(null);
        await import.WaitAsync(HangGuard);

        Assert.Equal([("Cancelling...", (int?)null, true)], after);
        Assert.Empty(_dialogs.Shown);
        Assert.Equal(string.Empty, vm.BusyMessage);
        Assert.Equal(0, clock.LiveTimers);
    }

    /// <summary>The bytes arrive on Core's thread many times a second. The text changes on the UI thread only.</summary>
    [Fact]
    public async Task The_progress_waits_for_the_ui_thread()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        var ui = new TestUiThread();
        vm.UiThread = ui;
        var clock = new Views.ManualClock();
        vm.BusyClock = clock;
        importer.StallsOn = FileA;
        var import = vm.ImportFileCommand.ExecuteAsync(new SdCardFile { FileName = FileA, SizeInBytes = 1000 });
        await importer.Stalled.Task.WaitAsync(HangGuard);

        importer.Progress!.Report(ImportProgress.Downloading(250));
        clock.FireTimers();
        Assert.NotEqual(25, vm.BusyPercent);
        ui.RunPosted();
        Assert.Equal(25, vm.BusyPercent);

        vm.CancelBusyOperationCommand.Execute(null);
        await import.WaitAsync(HangGuard);
    }

    /// <summary>IMPORT ALL says which file of how many arrives, and each file starts at its own zero.</summary>
    [Fact]
    public async Task Import_all_shows_which_file_arrives_and_how_much_of_it()
    {
        var (vm, _, importer) = await PaneWithThreeFiles();
        var clock = new Views.ManualClock();
        vm.BusyClock = clock;
        vm.DeviceFiles = [.. new[] { FileA, FileB, FileC }.Select(name => new SdCardFile { FileName = name, SizeInBytes = 1000 })];
        var seen = new List<(string, int?)>();
        importer.OnImport = _ =>
        {
            seen.Add((vm.BusyMessage, vm.BusyPercent));
            importer.Progress!.Report(ImportProgress.Downloading(400));
            clock.FireTimers();
            seen.Add((vm.BusyMessage, vm.BusyPercent));
        };

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal(
            new[] { FileA, FileB, FileC }.SelectMany((name, i) => new (string, int?)[]
            {
                ($"Downloading file {i + 1} of 3: {name}...\n0 of 1000 B", null),
                ($"Downloading file {i + 1} of 3: {name}...\n400 of 1000 B", 40),
            }),
            seen);
        Assert.Equal(0, clock.LiveTimers);
    }

    /// <summary>
    /// Cancel is shown only for an operation that it can stop: a file listing is not one, so the
    /// button must not offer a stop that does nothing.
    /// </summary>
    [Fact]
    public void Cancel_is_not_offered_for_an_operation_it_cannot_stop()
    {
        var vm = OpenPane(new RecordingSessionImporter());

        vm.BeginBusy();

        Assert.True(vm.IsBusy);
        Assert.False(vm.CanCancelBusyOperation);
        Assert.False(vm.CancelBusyOperationCommand.CanExecute(null));
        vm.EndBusy();
    }
    #endregion

    #region Bucket folders (#1085)
    private const string Bucketed = "log_20261212_102426.bin";

    /// <summary>
    /// A card past about 65 logs: an older log at the top, and two folders that each hold a log of
    /// the same name. Each import asks for the path the device finds the log by, never the bare
    /// name, which is "could not find this file" for a bucket log and ambiguous for these two.
    /// </summary>
    [Fact]
    public async Task Import_all_asks_for_each_log_by_its_device_path()
    {
        var (vm, importer) = await PaneWithBucketFiles();

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal([FileA, "P001/" + Bucketed, "P002/" + Bucketed], importer.Requested);

        // The summary names the two same-named logs apart, by their display names.
        var summary = ImportAllSummary();
        Assert.Contains($"• {Bucketed} (P001)", summary);
        Assert.Contains($"• {Bucketed} (P002)", summary);
    }

    /// <summary>
    /// One log on its own, and a retry after a failure: the second IMPORT of the same row asks for
    /// the same path again, and the failure dialog names the log as the row shows it.
    /// </summary>
    [Fact]
    public async Task A_single_bucket_import_asks_by_path_and_a_retry_asks_again()
    {
        var (vm, importer) = await PaneWithBucketFiles();
        var file = vm.DeviceFiles.Single(f => f.RelativePath == "P002/" + Bucketed);
        importer.Failures[file.RelativePath] = new SdCardTransferErrorException(file.RelativePath, bytesReceived: 4096);

        await vm.ImportFileCommand.ExecuteAsync(file);

        var failed = Assert.Single(_dialogs.Shown, d => d.Caption == "Import Failed");
        Assert.StartsWith($"Could not import {Bucketed} (P002).", failed.Text);

        importer.Failures.Clear();
        await vm.ImportFileCommand.ExecuteAsync(file);

        Assert.Equal(["P002/" + Bucketed, "P002/" + Bucketed], importer.Requested);
        Assert.False(vm.IsBusy);
    }

    /// <summary>
    /// Review of PR #1189: on the bench, one download of a 1.5 MB bucket log in ten came short
    /// (1,415,869 of 1,500,218 bytes), and Core refused it. The dialog then said the card may be
    /// corrupt and to reformat it, which erases every log on the card. A short download now says
    /// that only part of the file came and to try again, alone and in a batch, and the next try
    /// asks for the same path and gives no failure.
    /// </summary>
    [Fact]
    public async Task A_short_download_says_try_again_and_never_reformat()
    {
        var (vm, importer) = await PaneWithBucketFiles();
        var file = vm.DeviceFiles.Single(f => f.RelativePath == "P001/" + Bucketed);
        importer.Failures[file.RelativePath] = new SdCardTruncatedTransferException(file.RelativePath, 1_500_218L, 1_415_869L);

        await vm.ImportFileCommand.ExecuteAsync(file);

        var failed = Assert.Single(_dialogs.Shown, d => d.Caption == "Import Failed");
        Assert.StartsWith($"Could not import {Bucketed} (P001).", failed.Text);
        Assert.Contains(SdCardFailureClassifier.SHORT_TRANSFER_GUIDANCE, failed.Text);
        Assert.DoesNotContain("format", failed.Text, StringComparison.OrdinalIgnoreCase);

        _dialogs.Shown.Clear();
        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        var summary = ImportAllSummary();
        Assert.Contains($"• {Bucketed} (P001)", summary);
        Assert.Contains(SdCardFailureClassifier.SHORT_TRANSFER_GUIDANCE, summary);
        Assert.DoesNotContain("format", summary, StringComparison.OrdinalIgnoreCase);
        // Per file: the batch went on to the log after it.
        Assert.Equal("P002/" + Bucketed, importer.Requested[^1]);

        importer.Failures.Clear();
        _dialogs.Shown.Clear();
        await vm.ImportFileCommand.ExecuteAsync(file);

        Assert.Equal("P001/" + Bucketed, importer.Requested[^1]);
        Assert.DoesNotContain(_dialogs.Shown, d => d.Caption == "Import Failed");
    }

    private async Task<(DeviceLogsViewModel Vm, RecordingSessionImporter Importer)> PaneWithBucketFiles()
    {
        var device = new RecordingStreamingDevice("AAAA1085")
        {
            SdCardFiles =
            [
                new SdCardFile { FileName = FileA },
                new SdCardFile { FileName = Bucketed, RelativePath = "P001/" + Bucketed },
                new SdCardFile { FileName = Bucketed, RelativePath = "P002/" + Bucketed },
            ],
        };
        Register(device);

        var importer = new RecordingSessionImporter();
        var vm = OpenPane(importer);
        await Settle(vm);
        Assert.Same(device, vm.SelectedDevice);
        Assert.Equal(3, vm.DeviceFiles.Count);
        return (vm, importer);
    }
    #endregion

    #region Helpers
    /// <summary>One connected device listing three log files, with the pane settled on it.</summary>
    private async Task<(DeviceLogsViewModel Vm, RecordingStreamingDevice Device, RecordingSessionImporter Importer)>
        PaneWithThreeFiles(SessionStoreGate? store = null)
    {
        var device = Device("AAAA0001", FileA, FileB, FileC);
        Register(device);

        var importer = new RecordingSessionImporter();
        var vm = OpenPane(importer, store);
        await Settle(vm);

        Assert.Same(device, vm.SelectedDevice);
        Assert.Equal([FileA, FileB, FileC], vm.DeviceFiles.Select(f => f.FileName));
        Assert.Equal(SdCardState.Ok, vm.SdCardState);

        return (vm, device, importer);
    }

    private static RecordingStreamingDevice Device(string serial, params string[] files) =>
        new(serial) { SdCardFiles = [.. files.Select(f => new SdCardFile { FileName = f })] };

    private DeviceLogsViewModel OpenPane(RecordingSessionImporter importer, SessionStoreGate? store = null)
    {
        // Marshal inline. Disposed on teardown, so it ignores later tests' devices.
        var vm = new DeviceLogsViewModel(new RecordingAppLogger(), importer, _dialogs, store)
        {
            // The progress shows at once.
            UiThread = new TestUiThread { PostTo = static action => action() },
        };
        _panes.Add(vm);
        vm.SetViewVisible(true);
        return vm;
    }

    /// <summary>The body of the one dialog that a batch ended with. Each batch here skips a file.</summary>
    private string ImportAllSummary()
    {
        var dialog = Assert.Single(_dialogs.Shown, d => d.Caption is "Import Complete" or "Partial Import" or "No Files Imported");
        Assert.Equal(dialog.Text.StartsWith("Imported 0 of", StringComparison.Ordinal) ? "No Files Imported" : "Partial Import", dialog.Caption);
        return dialog.Text;
    }

    /// <summary>
    /// The body of the one dialog of a batch that stopped (#1346): "Import Stopped" as a warning, and
    /// the phone's notice has the same title, text and look.
    /// </summary>
    private string ImportStoppedSummary(DeviceLogsViewModel vm)
    {
        var (caption, text) = Assert.Single(_dialogs.Shown);
        Assert.Equal("Import Stopped", caption);
        Assert.Equal(MessageBoxImage.Warning, _dialogs.LastIcon);
        Assert.Equal(caption, vm.ImportOutcomeTitle);
        Assert.Equal(text, vm.ImportOutcomeMessage);
        Assert.True(vm.ImportOutcomeIsWarning);
        Assert.False(vm.ImportOutcomeIsFailure);
        return text;
    }

    /// <summary>Waits out the SD listing the current selection started.</summary>
    private static async Task Settle(DeviceLogsViewModel vm)
    {
        if (vm.InitialRefreshTask != null)
        {
            await vm.InitialRefreshTask;
        }
    }

    private void Register(IStreamingDevice device)
    {
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
    }

    /// <summary>
    /// An importer that records what it was asked to import and can be told to fail a named file.
    /// Every request it does not fail answers with a result carrying no persisted session, which is
    /// the batch's skip path — see this class's remarks for why the persisted path is out of reach.
    /// </summary>
    private sealed class RecordingSessionImporter : ISdCardSessionImporter
    {
        internal const string NoSamplesGuidance = "The log held no samples.";

        /// <summary>File names this importer was asked for, in order.</summary>
        internal List<string> Requested { get; } = [];

        /// <summary>The device each request named, in the same order.</summary>
        internal List<IStreamingDevice> Devices { get; } = [];

        /// <summary>When set, the named file throws this instead of returning a result.</summary>
        internal Dictionary<string, Exception> Failures { get; } = [];

        /// <summary>Runs when a request arrives, after it is recorded and before it fails.</summary>
        internal Action<string>? OnImport { get; set; }

        /// <summary>
        /// When set, the named file waits for its token as a card that sends nothing would, and
        /// <see cref="Stalled"/> completes when it starts to wait.
        /// </summary>
        internal string? StallsOn { get; set; }

        internal TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>What the last request reports its progress to.</summary>
        internal IProgress<ImportProgress>? Progress { get; private set; }

        /// <summary>Whether each request's token was already cancelled when it arrived, in order.</summary>
        internal List<bool> ArrivedCancelled { get; } = [];

        public Task<SdCardImportResult> ImportFromDeviceAsync(
            IStreamingDevice device,
            string fileName,
            IProgress<ImportProgress>? progress = null,
            CancellationToken ct = default, IReadOnlyList<string>? laterParts = null)
        {
            Requested.Add(fileName);
            Devices.Add(device);
            ArrivedCancelled.Add(ct.IsCancellationRequested);
            Progress = progress;
            OnImport?.Invoke(fileName);

            if (fileName == StallsOn)
            {
                return StallUntilCancelled(ct);
            }

            if (Failures.TryGetValue(fileName, out var failure))
            {
                return Task.FromException<SdCardImportResult>(failure);
            }

            return Task.FromResult(new SdCardImportResult
            {
                Session = new LoggingSession(),
                SamplesImported = 0,
                SessionPersisted = false,
                OutcomeGuidance = NoSamplesGuidance,
                TimestampQuality = new ImportTimestampQuality(),
            });
        }

        private async Task<SdCardImportResult> StallUntilCancelled(CancellationToken ct)
        {
            Stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    /// <summary>Records every dialog instead of showing it.</summary>
    private sealed class RecordingMessageBox : IMessageBoxService
    {
        internal List<(string Caption, string Text)> Shown { get; } = [];

        /// <summary>Runs when a dialog opens, so a test can read what the pane shows behind it.</summary>
        internal Action? OnShow { get; set; }

        public Task<MessageBoxResult> ShowAsync(
            string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            OnShow?.Invoke();
            Shown.Add((caption, messageBoxText));
            LastIcon = icon;
            return Task.FromResult(MessageBoxResult.OK);
        }

        /// <summary>The icon of the last dialog.</summary>
        internal MessageBoxImage LastIcon { get; private set; }
    }
    #endregion
}
