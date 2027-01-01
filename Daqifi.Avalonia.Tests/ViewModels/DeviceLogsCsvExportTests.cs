using Avalonia.Platform.Storage;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Exporter;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #334 in the Device Logs pane: a log row's CSV button writes the log to a picked file, with
/// the same gate and the same failure reporting as its IMPORT button.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DeviceLogsCsvExportTests : IDisposable
{
    private const string TheFile = "log_20261207_101500.bin";
    private const string Serial = "334";

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-csv-pane-334-" + Guid.NewGuid().ToString("N"));

    private readonly List<IStreamingDevice> _registered = [];
    private readonly List<DeviceLogsViewModel> _panes = [];
    private readonly RecordingMessageBox _dialogs = new();
    private readonly List<string> _picked = [];
    private int _downloads;

    public DeviceLogsCsvExportTests() => Directory.CreateDirectory(_directory);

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

        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// The user's path on a phone (a picked file with no usable path): CSV, a picked file, and the
    /// file holds the log; the notice and the dialog say what was written, as an export.
    /// </summary>
    [Fact]
    public async Task The_CSV_button_writes_the_log_to_the_picked_file()
    {
        var device = Usb();
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "picked.csv");
        File.WriteAllText(destination, string.Empty); // what the Android and iOS pickers leave
        vm.PickCsvFile = name => Pick(name, destination);
        vm.LocalPathOf = _ => null;
        bool? busyBehindDialog = null;
        _dialogs.OnShow = () => busyBehindDialog = vm.IsBusy;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.False(busyBehindDialog); // #1307
        Assert.Equal(["log_20261207_101500"], _picked);
        var lines = File.ReadLines(destination).Where(line => line.Length > 0).ToList();
        Assert.Equal(13, lines.Count);
        Assert.Contains(",AI0 (V)", lines[0]);
        Assert.False(vm.ImportOutcomeIsFailure);
        Assert.StartsWith($"Exported {TheFile} to picked.csv — 12 samples from 1 channel.", vm.ImportOutcomeMessage);
        Assert.Equal([("Export Complete", vm.ImportOutcomeMessage)], _dialogs.Shown);
        Assert.False(vm.IsBusy);
        Assert.Same(device, vm.SelectedDevice);
    }

    /// <summary>A board split the recording: the CSV of its first log is not all of it.</summary>
    [Fact]
    public async Task The_CSV_of_one_part_names_the_other_logs_of_the_recording()
    {
        // Not "-1": a log between them is missing, so nothing says when this one began.
        var part = $"{Path.GetFileNameWithoutExtension(TheFile)}-2{Path.GetExtension(TheFile)}";
        Usb();
        var vm = await OpenPane();
        vm.DeviceFiles.Add(new SdCardFile { FileName = part, RelativePath = "P001/" + part });
        var destination = Path.Combine(_directory, "picked.csv");
        File.WriteAllText(destination, string.Empty);
        vm.PickCsvFile = name => Pick(name, destination);
        vm.LocalPathOf = _ => null;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single(f => f.FileName == TheFile));

        Assert.EndsWith(
            $"This recording has 1 more log on the SD card. Each log needs its own CSV:\n  • {part} (P001)",
            vm.ImportOutcomeMessage, StringComparison.Ordinal);
        Assert.Equal("Export Complete", Assert.Single(_dialogs.Shown).Caption);
    }

    /// <summary>Review of PR #1850: a CSV of only the first log must not replace one that has all of the recording.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_CSV_with_all_logs_stays_when_a_later_log_fails(bool phone)
    {
        var part = $"{Path.GetFileNameWithoutExtension(TheFile)}-1{Path.GetExtension(TheFile)}";
        var device = Usb();
        var download = device.OnDownload!;
        device.OnDownload = (name, ct) => name == part ? throw new IOException("The port said no.") : download(name, ct);
        var vm = await OpenPane(onPhone: phone);
        vm.DeviceFiles.Add(new SdCardFile { FileName = part, RelativePath = part, SizeInBytes = 9 });
        var destination = Path.Combine(_directory, "earlier.csv");
        File.WriteAllText(destination, PreviousCsv);
        vm.PickCsvFile = name => Pick(name, destination);
        vm.LocalPathOf = _ => phone ? null : destination;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single(f => f.FileName == TheFile));

        Assert.Equal(1, _downloads);
        Assert.Equal(PreviousCsv, File.ReadAllText(destination));
        Assert.True(vm.ImportOutcomeIsFailure);
        Assert.StartsWith(
            $"Could not export all of {TheFile}, so no CSV was saved.\n\nThe app could not get {part}. ", vm.ImportOutcomeMessage, StringComparison.Ordinal);
        Assert.Equal("Export Failed", Assert.Single(_dialogs.Shown).Caption);
    }

    /// <summary>
    /// Review of PR #1416: the list goes stale while the save dialog is open. The listing waits for the
    /// export, so the two do not share the busy cover. It also runs when the user picks no file.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_automatic_listing_waits_for_the_save_dialog_and_the_export(bool picksFile)
    {
        var device = Usb();
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "picked.csv");
        vm.LocalPathOf = _ => destination;
        var before = device.SdCardListings;
        vm.PickCsvFile = name =>
        {
            vm.MarkFilesStale();
            Assert.False(vm.IsBusy);
            return picksFile ? Pick(name, destination) : Task.FromResult<IStorageFile?>(null);
        };

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());
        await vm.StaleRefreshTask!;

        Assert.Equal(picksFile ? 1 : 0, _downloads);
        Assert.Equal(before + 1, device.SdCardListings);
        Assert.False(vm.IsBusy);
    }

    /// <summary>Review of PR #1416: the user starts a listing behind a save dialog that does not hold
    /// the window. The export is refused, and the listing keeps its text and shows no Cancel.</summary>
    [Fact]
    public async Task An_export_does_not_start_on_top_of_a_listing()
    {
        var device = Usb();
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "picked.csv");
        using var release = new ManualResetEventSlim();
        device.OnSdListing = () => release.Wait(TimeSpan.FromSeconds(30));
        var listing = Task.CompletedTask;
        vm.PickCsvFile = name =>
        {
            listing = vm.RefreshFilesCommand.ExecuteAsync(null);
            return Pick(name, destination);
        };

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        var during = (vm.IsBusy, vm.CanCancelBusyOperation, vm.BusyMessage);
        release.Set();
        await listing;
        Assert.Equal((true, false, "Refreshing files..."), during);
        Assert.Equal(0, _downloads);
        Assert.Contains("The app is busy with the SD card.", vm.ImportOutcomeMessage);
        Assert.False(vm.IsBusy);
    }

    /// <summary>As an import (#890): the app announces a device that went away, so the export adds only
    /// its inline notice.</summary>
    [Fact]
    public async Task A_failure_from_a_device_that_dropped_shows_no_second_dialog()
    {
        var device = Usb();
        device.OnDownload = (_, _) =>
        {
            device.IsConnected = false;
            throw new SdCardTransferStalledException(
                TheFile, bytesReceived: 0, SdCardTransferStallReason.TransportClosed, TimeSpan.FromSeconds(1));
        };
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "picked.csv");
        vm.PickCsvFile = name => Pick(name, destination);
        vm.LocalPathOf = _ => destination;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.Empty(_dialogs.Shown);
        Assert.True(vm.ImportOutcomeIsFailure);
        Assert.Contains(SdCardFailureClassifier.TRANSPORT_CLOSED_GUIDANCE, vm.ImportOutcomeMessage);
    }

    /// <summary>
    /// #1085: a log in a bucket folder. The download asks for its device path, the picker suggests a
    /// local name made from the file name alone, and the notice names the log as the row shows it.
    /// </summary>
    [Fact]
    public async Task A_bucket_log_is_downloaded_by_its_path_and_named_by_its_file_name()
    {
        var device = Usb(relativePath: "P001/" + TheFile);
        var requested = new List<string>();
        var download = device.OnDownload!;
        device.OnDownload = (name, ct) =>
        {
            requested.Add(name);
            return download(name, ct);
        };
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "picked.csv");
        File.WriteAllText(destination, string.Empty);
        vm.PickCsvFile = name => Pick(name, destination);
        vm.LocalPathOf = _ => null;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.Equal(["P001/" + TheFile], requested);
        Assert.Equal(["log_20261207_101500"], _picked);
        Assert.StartsWith($"Exported {TheFile} (P001) to picked.csv — 12 samples from 1 channel.", vm.ImportOutcomeMessage);
        Assert.Equal(13, File.ReadLines(destination).Count(line => line.Length > 0));
    }

    /// <summary>
    /// On the desktop the CSV replaces a picked file only once it is complete, by the exporter's
    /// rename (#236), never through the picked file's stream, which truncates the file before the
    /// first byte and lost it when a later write failed (review of PR #939). The stream here fails
    /// as a full disk would, on flush.
    /// </summary>
    [Fact]
    public async Task On_the_desktop_the_CSV_replaces_a_picked_file_without_its_stream()
    {
        Usb();
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "earlier.csv");
        File.WriteAllText(destination, PreviousCsv);
        vm.PickCsvFile = _ => Task.FromResult<IStorageFile?>(FailingFlushStorageFile.Create(destination));
        vm.LocalPathOf = _ => destination;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.False(vm.ImportOutcomeIsFailure, vm.ImportOutcomeMessage);
        var lines = File.ReadLines(destination).Where(line => line.Length > 0).ToList();
        Assert.Equal(13, lines.Count);
        Assert.Contains(",AI0 (V)", lines[0]);
        Assert.Empty(Directory.GetFiles(_directory, "daqifi-exporting-*"));
    }

    /// <summary>
    /// On the desktop an export that fails keeps the file the user picked to replace, byte for byte.
    /// Here the folder refuses the staged CSV, as a full or read-only disk would.
    /// </summary>
    [EnforcedReadOnlyDirectoryFact("Needs a folder that refuses a new file, so the export fails after the download.")]
    public async Task On_the_desktop_a_failed_export_keeps_the_picked_file()
    {
        if (OperatingSystem.IsWindows()) { Assert.Fail("No UnixFileMode on Windows."); return; }
        Usb();
        var vm = await OpenPane();
        var folder = Path.Combine(_directory, "locked");
        Directory.CreateDirectory(folder);
        var destination = Path.Combine(folder, "earlier.csv");
        File.WriteAllText(destination, PreviousCsv);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            vm.PickCsvFile = _ => Task.FromResult<IStorageFile?>(FailingFlushStorageFile.Create(destination));
            vm.LocalPathOf = _ => destination;

            await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

            Assert.Equal(1, _downloads);
            Assert.True(vm.ImportOutcomeIsFailure);
            Assert.StartsWith($"Could not export {TheFile}.", vm.ImportOutcomeMessage);
            Assert.Equal(PreviousCsv, File.ReadAllText(destination));
            Assert.Equal([destination], Directory.GetFiles(folder));
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// The phone route (no usable path), Codex's repro on PR #939 and issue #943: the picked file holds
    /// an earlier CSV, and its stream fails on flush. The earlier CSV is put back, and the outcome
    /// says nothing was saved.
    /// </summary>
    [Fact]
    public async Task On_a_phone_a_failed_copy_keeps_the_earlier_CSV()
    {
        Usb();
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "earlier.csv");
        File.WriteAllText(destination, PreviousCsv);
        vm.PickCsvFile = _ => Task.FromResult<IStorageFile?>(FailingFlushStorageFile.Create(destination));
        vm.LocalPathOf = _ => null;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.True(vm.ImportOutcomeIsFailure);
        Assert.StartsWith("Could not write earlier.csv. Nothing was saved.", vm.ImportOutcomeMessage);
        Assert.Equal(PreviousCsv, File.ReadAllText(destination));
    }

    /// <summary>The export holds the computer awake for the download and the CSV, and not while the save
    /// dialog or the outcome waits for the user.</summary>
    [Fact]
    public async Task A_CSV_export_keeps_the_computer_awake_but_not_while_a_dialog_waits()
    {
        var device = Usb();
        var vm = await OpenPane();
        var keepAwake = new RecordingKeepAwake();
        vm.KeepAwake = keepAwake;
        var held = new List<(string, int)>();
        var download = device.OnDownload!;
        device.OnDownload = (name, ct) =>
        {
            held.Add(("download", keepAwake.Held));
            return download(name, ct);
        };
        _dialogs.OnShow = () => held.Add(("outcome", keepAwake.Held));
        var destination = Path.Combine(_directory, "awake.csv");
        vm.LocalPathOf = _ => destination;
        vm.PickCsvFile = name =>
        {
            held.Add(("picker", keepAwake.Held));
            return Pick(name, destination);
        };

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.Equal([("picker", 0), ("download", 1), ("outcome", 0)], held);
    }

    /// <summary>A cancelled picker downloads nothing and says nothing.</summary>
    [Fact]
    public async Task A_cancelled_picker_downloads_nothing()
    {
        Usb();
        var vm = await OpenPane();
        vm.PickCsvFile = _ => Task.FromResult<IStorageFile?>(null);

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.Equal(0, _downloads);
        Assert.False(vm.HasImportOutcome);
        Assert.Empty(_dialogs.Shown);
    }

    /// <summary>
    /// The import's WiFi gate (#857): over WiFi on firmware 3.9.1 no picker opens and nothing is
    /// sent, even when a stale row is still in the list.
    /// </summary>
    [Fact]
    public async Task WiFi_on_an_affected_firmware_opens_no_picker()
    {
        var device = Usb(ConnectionType.Wifi);
        device.DeviceVersion = DeviceLogsWifiFirmwareGateTests.AffectedFirmware;
        device.SupportsSdOverWifi = false;
        var vm = await OpenPane(expectListing: false);
        vm.DeviceFiles.Add(new SdCardFile { FileName = TheFile });
        vm.PickCsvFile = name => Pick(name, Path.Combine(_directory, "never.csv"));

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.Empty(_picked);
        Assert.Equal(0, _downloads);
    }

    /// <summary>
    /// A failed download is classified and reported as an import's is, as an export, and the picked
    /// file is not left behind empty.
    /// </summary>
    [Fact]
    public async Task A_failed_download_is_reported_and_leaves_no_file()
    {
        var device = Usb();
        device.OnDownload = (name, _) =>
        {
            _downloads++;
            throw new SdCardTransferStalledException(name, 0, SdCardTransferStallReason.NoDataReceived, null, null);
        };
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "failed.csv");
        File.WriteAllText(destination, string.Empty); // what the Android and iOS pickers leave
        vm.PickCsvFile = name => Pick(name, destination);
        vm.LocalPathOf = _ => null;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.Equal(1, _downloads);
        Assert.False(File.Exists(destination));
        Assert.True(vm.ImportOutcomeIsFailure);
        Assert.StartsWith($"Could not export {TheFile}.\n\n", vm.ImportOutcomeMessage);
        Assert.Equal("Export Failed", Assert.Single(_dialogs.Shown).Caption);
        Assert.False(vm.IsBusy);
    }

    /// <summary>
    /// #1443: the texts for an SD card failure spoke of an import, also after "Could not export". An
    /// export makes no session, and a file that arrived in part is no reason to format the card.
    /// </summary>
    [Theory]
    [MemberData(nameof(ExportFailures))]
    public async Task A_failed_export_speaks_of_neither_an_import_nor_a_format(Exception error, string reason)
    {
        Usb().OnDownload = (_, _) => throw error;
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "failed.csv");
        vm.PickCsvFile = name => Pick(name, destination);
        vm.LocalPathOf = _ => destination;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.False(File.Exists(destination));
        Assert.StartsWith($"Could not export {TheFile}.\n\n{reason}", vm.ImportOutcomeMessage);
        Assert.DoesNotContain("import", vm.ImportOutcomeMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("format", vm.ImportOutcomeMessage, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>On a phone, the same full storage must not send the user to a computer.</summary>
    [Fact]
    public async Task A_failed_export_on_the_phone_names_the_phone()
    {
        Usb().OnDownload = (_, _) => throw new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);
        var vm = await OpenPane(onPhone: true);
        var destination = Path.Combine(_directory, "failed.csv");
        vm.PickCsvFile = name => Pick(name, destination);
        vm.LocalPathOf = _ => null;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.Equal(
            $"Could not export {TheFile}.\n\nThe storage of this phone is full. Make sure that the phone has free space, and export the file again.",
            vm.ImportOutcomeMessage);
    }

    public static TheoryData<Exception, string> ExportFailures => new()
    {
        { new SdCardAmbiguousTransferException(TheFile, 1024), "The device sent only part of this file." },
        { new SdCardTruncatedTransferException(TheFile, 2048, 1024), "The device sent only part of this file." },
        { new SdCardTransferErrorException(TheFile, 1024), "The device could not finish reading this file" },
        { new SdCardTransferStalledException(TheFile, 1024, SdCardTransferStallReason.NoDataReceived, null, null), "The device stopped sending this file" },
        { new SdCardImportDisconnectedException(TheFile), "The device was disconnected before the file was complete." },
        { new SdCardLogFromAnotherDeviceException(TheFile, "1", "2"), "Put the SD card back in the device that recorded this log" },
        {
            new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28),
            "The disk on this computer is full. Make sure that the disk has free space"
        },
    };

    /// <summary>
    /// #1252: Cancel on a CSV export whose download stalls. The export ends at once, writes no CSV
    /// and leaves no work folder; on a phone the file the picker made is removed. The
    /// user gets no message about what they did themselves.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_ends_a_stalled_CSV_export_at_once_and_writes_nothing(bool phone)
    {
        var device = Usb();
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.OnDownload = async (_, ct) =>
        {
            downloading.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "cancelled.csv");
        if (phone)
        {
            File.WriteAllText(destination, string.Empty); // what the Android and iOS pickers leave
        }

        vm.PickCsvFile = name => Pick(name, destination);
        vm.LocalPathOf = phone ? _ => null : _ => destination;

        var export = vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());
        await downloading.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(vm.CanCancelBusyOperation);
        vm.CancelBusyOperationCommand.Execute(null);
        // Only stops a hang: the download waits on its token and on nothing else (#1315).
        await export.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(vm.IsBusy);
        Assert.False(vm.ImportOutcomeIsFailure);
        Assert.Equal(string.Empty, vm.ImportOutcomeMessage);
        Assert.Empty(_dialogs.Shown);
        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.GetDirectories(_directory, SdCardCsvExporter.WorkFolderPrefix + "*"));
    }

    /// <summary>
    /// Review of PR #1259: on a phone the copy into the picked file does not stop on a cancel, so
    /// Cancel goes away before it. Here the provider pauses before it opens the picked file. While
    /// it waits, Cancel is not offered, a queued tap does nothing, and the copy then completes.
    /// Cancel goes away on the UI thread, where a tap runs, so the two cannot cross.
    /// </summary>
    [Fact]
    public async Task On_a_phone_Cancel_goes_away_before_the_copy_into_the_picked_file()
    {
        Usb();
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "slow.csv");
        File.WriteAllText(destination, string.Empty); // what the Android and iOS pickers leave
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PickCsvFile = _ => Task.FromResult<IStorageFile?>(PausingStorageFile.Create(destination, paused, release));
        vm.LocalPathOf = _ => null;
        var savingOnUiThread = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.BusyMessage) && vm.BusyMessage.StartsWith("Saving", StringComparison.Ordinal))
            {
                savingOnUiThread.Add(vm.UiThread.IsCurrent);
            }
        };

        var export = vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal([true], savingOnUiThread);
        Assert.True(vm.IsBusy);
        Assert.False(vm.CanCancelBusyOperation);
        Assert.False(vm.CancelBusyOperationCommand.CanExecute(null));
        Assert.Equal("Saving slow.csv...", vm.BusyMessage);
        vm.CancelBusyOperationCommand.Execute(null); // a tap queued before the button went away

        release.SetResult();
        await export.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal("Export Complete", Assert.Single(_dialogs.Shown).Caption);
        Assert.Equal(13, File.ReadLines(destination).Count(line => line.Length > 0));
    }

    /// <summary>
    /// #1252, with the real importer and exporter: the bytes of the download reach the bar, and after
    /// the download the bar moves again.
    /// </summary>
    [Fact]
    public async Task A_CSV_export_shows_how_much_of_the_log_arrived()
    {
        var device = Usb(size: 7_864_320);
        var download = device.OnDownload!;
        var clock = new Views.ManualClock();
        DeviceLogsViewModel vm = null!;
        var seen = new List<(string, int?, bool)>();
        device.OnDownload = async (name, ct) =>
        {
            device.DownloadProgress!.Report(new SdCardTransferProgress { FileName = name, BytesReceived = 2_202_010 });
            clock.FireTimers();
            seen.Add((vm.BusyMessage, vm.BusyPercent, vm.IsBusyBarMoving));
            return await download(name, ct);
        };
        vm = await OpenPane();
        vm.BusyClock = clock;
        var destination = Path.Combine(_directory, "bar.csv");
        vm.PickCsvFile = name => Pick(name, destination);
        vm.LocalPathOf = _ =>
        {
            clock.FireTimers(); // after the export
            if (vm.IsBusy) { seen.Add((vm.BusyMessage, vm.BusyPercent, vm.IsBusyBarMoving)); }
            return destination;
        };

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.Contains(($"Downloading {TheFile}...\n{2.1:0.0} of {7.5:0.0} MB", 28, false), seen);
        Assert.Equal(($"Exporting {TheFile}...\n12 samples", (int?)null, true), seen[^1]);
        Assert.Null(vm.BusyPercent);
        Assert.Equal(0, clock.LiveTimers);
    }

    /// <summary>
    /// #1318: the desktop message gives the full path of the CSV, and its Open folder button shows
    /// that file in the file manager. OK does not.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task On_the_desktop_the_message_gives_the_full_path_and_opens_the_folder(bool opens)
    {
        Usb();
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "saved.csv");
        File.WriteAllText(destination, PreviousCsv);
        vm.PickCsvFile = _ => Task.FromResult<IStorageFile?>(FailingFlushStorageFile.Create(destination));
        vm.LocalPathOf = _ => destination;
        var shown = new List<string>();
        vm.ShowInFileManager = shown.Add;
        _dialogs.ActionAnswer = opens ? MessageBoxResult.Yes : MessageBoxResult.OK;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.StartsWith($"Exported {TheFile} to {destination} — 12 samples from 1 channel.", vm.ImportOutcomeMessage);
        Assert.Equal([("Export Complete", vm.ImportOutcomeMessage)], _dialogs.Shown);
        Assert.Equal(["Open folder"], _dialogs.Actions);
        Assert.Equal(opens ? [destination] : [], shown);
    }

    /// <summary>#1318: with no CSV to show, the message has no Open folder button.</summary>
    [Fact]
    public async Task A_failed_CSV_export_offers_no_folder()
    {
        var device = Usb();
        device.OnDownload = (_, _) => throw new IOException("the card did not answer");
        var vm = await OpenPane();
        var destination = Path.Combine(_directory, "never.csv");
        vm.PickCsvFile = _ => Task.FromResult<IStorageFile?>(FailingFlushStorageFile.Create(destination));
        vm.LocalPathOf = _ => destination;

        await vm.ExportFileToCsvCommand.ExecuteAsync(vm.DeviceFiles.Single());

        Assert.True(vm.ImportOutcomeIsFailure);
        Assert.Single(_dialogs.Shown);
        Assert.Empty(_dialogs.Actions);
    }

    /// <summary>The wording of the outcomes that do not throw.</summary>
    [Fact]
    public void The_outcomes_say_what_was_written()
    {
        var empty = SdCardImportReport.DescribeCsvExport(TheFile, "a.csv", written: false, Result(persisted: false, samples: 0));
        Assert.False(empty.IsFailure);
        Assert.Equal($"{TheFile} holds no samples, so no CSV was written.", empty.Message);

        var nan = SdCardImportReport.DescribeCsvExport(TheFile, "a.csv", written: false,
            Result(persisted: false, samples: 0, dropped: 5));
        Assert.False(nan.IsFailure);
        Assert.Equal($"Every reading in {TheFile} was NaN (it had no numeric value), so no CSV was written.", nan.Message);

        // The samples were read but the private session could not be finished: this computer's fault.
        var unfinished = SdCardImportReport.DescribeCsvExport(TheFile, "a.csv", written: false,
            Result(persisted: false, samples: 24, guidance: "The samples were imported, but the session could not be recorded as finished."));
        Assert.True(unfinished.IsFailure);
        Assert.Equal("Export Failed", unfinished.Title);
        Assert.StartsWith($"Could not export {TheFile}. Its samples were read, but this computer could not finish", unfinished.Message);
        Assert.DoesNotContain("session", unfinished.Message);

        var unwritten = SdCardImportReport.DescribeCsvExport(TheFile, "a.csv", written: false, Result(persisted: true, samples: 24));
        Assert.True(unwritten.IsFailure);
        Assert.StartsWith("Could not write a.csv. Nothing was saved.", unwritten.Message);

        var raw = SdCardImportReport.DescribeCsvExport(TheFile, "a.csv", written: true,
            Result(persisted: true, samples: 24, channels: 2, guidance: SdCardImportGuidance.CalibrationUnknownRawCounts));
        Assert.False(raw.IsFailure);
        Assert.Equal(
            $"Exported {TheFile} to a.csv — 24 samples from 2 channels.\n\n{SdCardImportGuidance.CalibrationUnknownRawCounts}",
            raw.Message);

        var lost = SdCardImportReport.DescribeCsvExport(TheFile, "a.csv", written: false,
            Result(persisted: true, samples: 24), earlierContentLost: true);
        Assert.True(lost.IsFailure);
        Assert.StartsWith("Could not write a.csv, and its earlier content could not be put back.", lost.Message);
    }

    #region Helpers

    private const string PreviousCsv = "Local time,AI0 (V)\n2026-12-01 09:00:00,1.25\n";

    /// <summary>
    /// A picked local file whose first write stream truncates the file, as every provider's does, and
    /// then fails on flush, as a full disk does. Later write streams work: the disk recovered.
    /// </summary>
    public class FailingFlushStorageFile : System.Reflection.DispatchProxy
    {
        private string _path = string.Empty;
        private int _opens;

        public static IStorageFile Create(string path)
        {
            var file = Create<IStorageFile, FailingFlushStorageFile>();
            ((FailingFlushStorageFile)(object)file)._path = path;
            return file;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Name" => Path.GetFileName(_path),
            "OpenWriteAsync" => Task.FromResult<Stream>(++_opens == 1
                ? new FailingFlushStream(_path)
                : new FileStream(_path, FileMode.Create, FileAccess.Write)),
            "OpenReadAsync" => Task.FromResult<Stream>(File.OpenRead(_path)),
            "GetBasicPropertiesAsync" => Task.FromResult(new StorageItemProperties(
                File.Exists(_path) ? (ulong)new FileInfo(_path).Length : null)),
            "DeleteAsync" => Task.Run(() => File.Delete(_path)),
            "Dispose" => null,
            _ => throw new NotSupportedException($"The export test double does not implement {targetMethod?.Name}."),
        };

        private sealed class FailingFlushStream(string path) : FileStream(path, FileMode.Create, FileAccess.Write)
        {
            public override Task FlushAsync(CancellationToken cancellationToken) =>
                Task.FromException(new IOException("No space left on device"));
        }
    }

    /// <summary>
    /// A picked file on a slow provider: it reports <c>paused</c> when it is asked to open the file
    /// for writing, and opens it only when <c>release</c> completes.
    /// </summary>
    public class PausingStorageFile : System.Reflection.DispatchProxy
    {
        private string _path = string.Empty;
        private TaskCompletionSource _paused = new();
        private TaskCompletionSource _release = new();

        public static IStorageFile Create(string path, TaskCompletionSource paused, TaskCompletionSource release)
        {
            var file = Create<IStorageFile, PausingStorageFile>();
            var proxy = (PausingStorageFile)(object)file;
            proxy._path = path;
            proxy._paused = paused;
            proxy._release = release;
            return file;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Name" => Path.GetFileName(_path),
            "OpenWriteAsync" => OpenWhenReleased(),
            "OpenReadAsync" => Task.FromResult<Stream>(File.OpenRead(_path)),
            "GetBasicPropertiesAsync" => Task.FromResult(new StorageItemProperties(
                File.Exists(_path) ? (ulong)new FileInfo(_path).Length : null)),
            "DeleteAsync" => Task.Run(() => File.Delete(_path)),
            "Dispose" => null,
            _ => throw new NotSupportedException($"The export test double does not implement {targetMethod?.Name}."),
        };

        private async Task<Stream> OpenWhenReleased()
        {
            _paused.TrySetResult();
            await _release.Task;
            return new FileStream(_path, FileMode.Create, FileAccess.Write);
        }
    }

    private RecordingStreamingDevice Usb(ConnectionType connectionType = ConnectionType.Usb, string? relativePath = null, long? size = null)
    {
        var device = new RecordingStreamingDevice(Serial, connectionType)
        {
            SdCardFiles = [new SdCardFile { FileName = TheFile, RelativePath = relativePath ?? TheFile, SizeInBytes = size }],
            SdCardConfiguration = new SdCardDeviceConfiguration
            {
                AnalogPortCount = 16,
                DigitalPortCount = 16,
                TimestampFrequencyHz = 42_000_000,
                DeviceSerialNumber = Serial,
                DevicePartNumber = "Nq1",
                FirmwareVersion = "3.9.1",
                CalibrationValues = Enumerable.Repeat((1.0, 0.0), 16).ToArray(),
                FullScaleCount = 4096,
                PortRange = Enumerable.Repeat(10.0, 16).ToArray(),
                InternalScaleM = Enumerable.Repeat(1.0, 16).ToArray(),
            },
        };
        device.OnDownload = (name, _) =>
        {
            _downloads++;
            return Task.FromResult(SdCardCsvExportTests.Downloaded(
                name, SdCardCsvExportTests.WriteLog(SdCardCsvExportTests.TempLogPath(), analogPerEntry: 1)));
        };
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        return device;
    }

    private async Task<DeviceLogsViewModel> OpenPane(bool expectListing = true, bool onPhone = false)
    {
        var vm = new DeviceLogsViewModel(
            new RecordingAppLogger(), null, _dialogs,
            csvExporter: new SdCardCsvExporter(
                new RecordingAppLogger(),
                new SdCardLogChannelStore(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME)),
                workRoot: _directory))
        {
            // The progress shows at once.
            UiThread = new TestUiThread { PostTo = static action => action() },
            IsOnPhone = onPhone,
        };
        _panes.Add(vm);
        vm.SetViewVisible(true);

        if (vm.InitialRefreshTask != null)
        {
            await vm.InitialRefreshTask;
        }

        if (expectListing)
        {
            Assert.Single(vm.DeviceFiles);
        }

        return vm;
    }

    private Task<IStorageFile?> Pick(string suggestedName, string path)
    {
        _picked.Add(suggestedName);
        return Task.FromResult<IStorageFile?>(MobileShellRecordTests.LocalStorageFile.Create(path));
    }

    private static SdCardImportResult Result(
        bool persisted, long samples, int channels = 1, string guidance = "", long dropped = 0) => new()
    {
        ReadingsDropped = dropped,
        Session = new Daqifi.Desktop.Logger.LoggingSession(1, "SD Import - x"),
        SamplesImported = samples,
        ChannelCount = channels,
        SessionPersisted = persisted,
        OutcomeGuidance = guidance,
        TimestampQuality = new ImportTimestampQuality(),
    };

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
            return Task.FromResult(MessageBoxResult.OK);
        }

        /// <summary>The labels of the extra buttons that were offered.</summary>
        internal List<string> Actions { get; } = [];

        internal MessageBoxResult ActionAnswer { get; set; } = MessageBoxResult.OK;

        public async Task<MessageBoxResult> ShowWithActionAsync(
            string messageBoxText, string caption, string actionLabel, MessageBoxImage icon)
        {
            Actions.Add(actionLabel);
            await ShowAsync(messageBoxText, caption, MessageBoxButton.OK, icon);
            return ActionAnswer;
        }
    }

    #endregion
}
