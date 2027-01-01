using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Firmware;
using Daqifi.Desktop;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using AnalogChannel = Daqifi.Desktop.Channel.AnalogChannel;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// A firmware update restarts the device, and that ends a transfer from its SD card part way. So the
/// two never run together, whichever comes first. The download of the package leaves the user minutes
/// to go to the SD card pane after the "yes", or to press START or REC.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class SdCardOrFirmwareUpdateTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-sd-or-update-").FullName;
    private readonly HeldDownloads _downloads;
    private readonly FakeFirmwareUpdateService _updates = new();
    private readonly CapturingTransport _transport = new();
    private readonly TestCoreDevice _core;
    private readonly SerialStreamingDevice _device;
    private readonly RecordingStreamingDevice _card;
    private readonly DaqifiViewModel _shell;
    private readonly DeviceLogsViewModel _pane;
    private readonly HeldImporter _importer = new();
    private readonly MessageBoxes _messages = new();

    public SdCardOrFirmwareUpdateTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _downloads = new HeldDownloads(_directory);
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _device = new SerialStreamingDevice("COM-TEST-SD", _core)
        {
            DeviceSerialNo = "SN-SD", DeviceVersion = "3.8.0", DeviceType = Daqifi.Core.Device.DeviceType.Nyquist1
        };
        _device.Metadata = _device.Metadata with
        {
            Capabilities = _device.Metadata.Capabilities with { HasWincWifiModule = true },
        };
        _card = new RecordingStreamingDevice("SN-SD-CARD") { SdCardFiles = [new SdCardFile { FileName = "log_1.bin" }] };
        ConnectionManager.Instance.RegisterConnectedDevice(_card);

        _pane = new DeviceLogsViewModel(new RecordingAppLogger(), _importer, _messages);
        _shell = new DaqifiViewModel(new NullDialogService(), _updates, _downloads, canFlashWifiModule: true)
        {
            SelectedIndex = 3,
            SelectedDevice = _device,
        };
        _shell.MessageBox = _messages;
        _shell.Firmware.UiThread = new TestUiThread { IsThisThread = true };
        // The app creates the pane only in a started host; a test puts one in place.
        typeof(DaqifiViewModel).GetProperty(nameof(DaqifiViewModel.DeviceLogsViewModel))!.SetValue(_shell, _pane);
    }

    public void Dispose()
    {
        ConnectionManager.Instance.DeviceBeingUpdated = null;
        _shell.IsLogging = false;
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        ConnectionManager.Instance.UnregisterConnectedDevice(_card);
        _pane.Dispose();
        _shell.Dispose();
        _core.Dispose();
        _transport.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>The user says yes to UPDATE, and starts IMPORT ALL while the package downloads.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task While_the_package_downloads_no_file_operation_starts(bool wifi, bool cancelled)
    {
        await ListTheCardAsync();
        var file = Assert.Single(_pane.DeviceFiles);
        var run = await StartUntilTheDownloadAsync(wifi);

        var importAll = _pane.ImportAllFilesCommand.ExecuteAsync(null);
        await Eventually.True(() => importAll.IsCompleted || _importer.Starts > 0);
        Assert.Equal(0, _importer.Starts);
        await _pane.ImportFileCommand.ExecuteAsync(file).WaitAsync(HangGuard);
        await _pane.ExportFileToCsvCommand.ExecuteAsync(file).WaitAsync(HangGuard);
        await _pane.DeleteFileCommand.ExecuteAsync(file).WaitAsync(HangGuard);
        await _pane.RefreshFilesCommand.ExecuteAsync(null).WaitAsync(HangGuard);

        Assert.Equal(Enumerable.Repeat(DeviceLogsViewModel.LockedByFirmwareUpdateMessage, 5), _messages.Shown);
        Assert.False(_pane.ConfirmOverlay.IsOpen);
        Assert.False(_pane.IsBusy);
        Assert.Equal(0, _importer.Starts);

        var busyInTheFlash = false;
        _updates.OnPic32Flash = () => busyInTheFlash = _pane.IsBusy;
        // The write itself ends with an error here: a good one waits for the restart of a real board.
        _updates.Pic32Failure = new InvalidOperationException("the end of the test");
        _downloads.End(cancelled ? new OperationCanceledException() : null);
        await run.WaitAsync(HangGuard);

        Assert.Equal(wifi || cancelled ? 0 : 1, _updates.Pic32FlashCount);
        Assert.False(busyInTheFlash);

        // The end of the run, good or not, gives the card back.
        Assert.False(ConnectionManager.Instance.IsFirmwareUpdateInProgress);
        var import = _pane.ImportAllFilesCommand.ExecuteAsync(null);
        // The pane calls the importer on a pool thread.
        await Eventually.True(() => _importer.Starts == 1);
        _importer.End();
        await import.WaitAsync(HangGuard);
    }

    /// <summary>
    /// The pane is busy already when the run takes the device. The first check of UPDATE is before the
    /// prompt, so there is a second one right before the write.
    /// </summary>
    [Fact]
    public async Task An_import_that_runs_before_the_write_stops_the_update()
    {
        var run = await StartUntilTheDownloadAsync(wifi: false);
        _pane.BeginCancellableBusy();

        _downloads.End(null);
        await run.WaitAsync(HangGuard);

        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.Contains(_shell.NotificationList, n => n.Message == FirmwareUpdateViewModel.FirmwareLockedBySdCardTransferMessage);
        Assert.False(_shell.Firmware.IsFirmwareUploading);
        Assert.False(ConnectionManager.Instance.IsFirmwareUpdateInProgress);
        _pane.EndBusy();
    }

    /// <summary>The list that the user opens during the update is read when the update ends, with no click.</summary>
    [Fact]
    public async Task A_listing_waits_for_the_end_of_the_update()
    {
        var run = await StartUntilTheDownloadAsync(wifi: false);

        _pane.SetViewVisible(true);
        Assert.Null(_pane.InitialRefreshTask);
        _downloads.End(new OperationCanceledException());
        await run.WaitAsync(HangGuard);

        await _pane.InitialRefreshTask!.WaitAsync(HangGuard);
        Assert.Single(_pane.DeviceFiles);
    }

    /// <summary>
    /// Core stops a stream before it writes, so a recording that starts during the download ended with
    /// no word, and REC stayed on.
    /// </summary>
    [Theory]
    [InlineData(false, "START")]
    [InlineData(false, "REC")]
    [InlineData(false, "LOG TO DEVICE")]
    [InlineData(true, "START")]
    [InlineData(true, "REC")]
    [InlineData(true, "LOG TO DEVICE")]
    public async Task The_updated_board_starts_no_stream_and_no_log(bool wifi, string start)
    {
        var updated = Connect(_device.DeviceSerialNo, start);
        var run = await StartUntilTheDownloadAsync(wifi);

        Press(start);

        Assert.Empty(updated.Commands);
        Assert.False(_shell.IsLogging);
        Assert.False(_shell.IsRecording);
        Assert.Contains(LoggingFleet.FirmwareUpdateRunsMessage, Assert.Single(_messages.Shown), StringComparison.Ordinal);

        _downloads.End(new OperationCanceledException());
        await run.WaitAsync(HangGuard);
        Press(start);

        Assert.Equal([StartCommandOf(start)], updated.Commands);
        Assert.True(_shell.IsLogging);
    }

    /// <summary>The run of a second board goes on through the write, and its stop does not reach the updated board.</summary>
    [Theory]
    [InlineData("START")]
    [InlineData("REC")]
    [InlineData("LOG TO DEVICE")]
    public async Task Another_board_starts_and_goes_on_through_the_update(string start)
    {
        var updated = Connect(_device.DeviceSerialNo, start);
        var other = Connect("SN-OTHER", start);
        var run = await StartUntilTheDownloadAsync(wifi: false);

        Press(start);

        Assert.Empty(updated.Commands);
        Assert.Equal([StartCommandOf(start)], other.Commands);
        Assert.Contains(LoggingFleet.FirmwareUpdateRunsMessage, Assert.Single(_messages.Shown), StringComparison.Ordinal);

        var ranInTheFlash = false;
        _updates.OnPic32Flash = () =>
        {
            ranInTheFlash = _shell.IsLogging;
            _shell.IsLogging = false;
        };
        _updates.Pic32Failure = new InvalidOperationException("the end of the test");
        _downloads.End(null);
        await run.WaitAsync(HangGuard);

        Assert.Equal(1, _updates.Pic32FlashCount);
        Assert.True(ranInTheFlash);
        Assert.Empty(updated.Commands);
        Assert.Equal(2, other.Commands.Count);
    }

    /// <summary>
    /// The update ends before the run does. The board was in no run, so the stop does not go to it:
    /// Core would send the stop of an SD card log also to a board that logs nothing. The next run has
    /// both boards again.
    /// </summary>
    [Theory]
    [InlineData(false, "START")]
    [InlineData(false, "REC")]
    [InlineData(false, "LOG TO DEVICE")]
    [InlineData(true, "START")]
    [InlineData(true, "REC")]
    [InlineData(true, "LOG TO DEVICE")]
    public async Task The_stop_does_not_reach_a_board_whose_update_ended_during_the_run(bool wifi, string start)
    {
        var updated = Connect(_device.DeviceSerialNo, start);
        var other = Connect("SN-OTHER", start);
        var run = await StartUntilTheDownloadAsync(wifi);
        Press(start);

        _downloads.End(new OperationCanceledException());
        await run.WaitAsync(HangGuard);
        Assert.False(ConnectionManager.Instance.IsDeviceBeingUpdated(updated));
        Press(start);

        Assert.False(_shell.IsLogging);
        Assert.Empty(updated.Commands);
        Assert.Equal([StartCommandOf(start), StopCommandOf(start)], other.Commands);

        Press(start);
        Press(start);

        Assert.False(_shell.IsLogging);
        Assert.Equal([StartCommandOf(start), StopCommandOf(start)], updated.Commands);
    }

    /// <summary>The left-out board is unplugged and plugged in again during the run, so it has a new device object.</summary>
    [Theory]
    [InlineData(false, "LOG TO DEVICE")]
    [InlineData(true, "LOG TO DEVICE")]
    [InlineData(false, "REC")]
    public async Task The_stop_does_not_reach_a_left_out_board_that_was_plugged_in_again(bool wifi, string start)
    {
        Connect(_device.DeviceSerialNo, start);
        var other = Connect("SN-OTHER", start);
        var run = await StartUntilTheDownloadAsync(wifi);
        Press(start);
        _downloads.End(new OperationCanceledException());
        await run.WaitAsync(HangGuard);

        var replugged = new RecordingStreamingDevice(_device.DeviceSerialNo);
        ConnectionManager.Instance.UnregisterConnectedDevice(_card);
        ConnectionManager.Instance.RegisterConnectedDevice(other);
        ConnectionManager.Instance.RegisterConnectedDevice(replugged);
        try
        {
            _shell.UpdateUi(ConnectionManager.Instance, new(nameof(ConnectionManager.ConnectedDevices)));
            await Eventually.True(() => _shell.ConnectedDevices.Contains(replugged));
            Assert.True(_shell.IsLogging);
            replugged.Commands.Clear();
            other.Commands.Clear();

            Press(start);

            Assert.False(_shell.IsLogging);
            Assert.Empty(replugged.Commands);
            Assert.Equal([StopCommandOf(start)], other.Commands);
        }
        finally
        {
            ConnectionManager.Instance.UnregisterConnectedDevice(other);
            ConnectionManager.Instance.UnregisterConnectedDevice(replugged);
        }
    }

    /// <summary>
    /// The update ends during a preview, and REC then starts the board too. It is in the run now, so
    /// the stop goes to it.
    /// </summary>
    [Fact]
    public async Task A_left_out_board_that_REC_starts_later_gets_the_stop()
    {
        var updated = Connect(_device.DeviceSerialNo, "START");
        var channel = new AnalogChannel(updated, new CoreAnalogChannel(0, 4096)) { Name = "AI0" };
        updated.DataChannels.Add(channel);
        LoggingManager.Instance.Subscribe(channel);
        try
        {
            Connect("SN-OTHER", "START");
            var run = await StartUntilTheDownloadAsync(wifi: false);
            Press("START");
            _downloads.End(new OperationCanceledException());
            await run.WaitAsync(HangGuard);

            Press("REC");
            Assert.Equal(["InitializeStreaming"], updated.Commands);
            _shell.IsLogging = false;

            Assert.Equal(["InitializeStreaming", "StopStreaming"], updated.Commands);
        }
        finally
        {
            LoggingManager.Instance.Unsubscribe(channel);
        }
    }

    /// <summary>
    /// A connected board that keeps the commands it gets. With the serial number of the board that is
    /// updated, the app takes it for that board.
    /// </summary>
    private RecordingStreamingDevice Connect(string serial, string start)
    {
        var device = new RecordingStreamingDevice(serial);
        _shell.ConnectedDevices.Add(device);
        _shell.SelectedLoggingMode = start == "LOG TO DEVICE" ? "Log to Device" : "Stream to App";
        device.SwitchMode(start == "LOG TO DEVICE" ? DeviceMode.LogToDevice : DeviceMode.StreamToApp);
        device.Commands.Clear();
        return device;
    }

    private void Press(string start) =>
        (start == "START" ? _shell.ToggleStreamCommand : _shell.ToggleRecordingCommand).Execute(null);

    private static string StartCommandOf(string start) =>
        start == "LOG TO DEVICE" ? "StartSdCardLogging" : "InitializeStreaming";

    private static string StopCommandOf(string start) =>
        start == "LOG TO DEVICE" ? "StopSdCardLogging" : "StopStreaming";

    private async Task ListTheCardAsync()
    {
        _pane.SetViewVisible(true);
        await _pane.InitialRefreshTask!.WaitAsync(HangGuard);
        Assert.Equal(SdCardState.Ok, _pane.SdCardState);
    }

    private async Task<Task> StartUntilTheDownloadAsync(bool wifi)
    {
        Task run;
        if (wifi)
        {
            run = _shell.Firmware.UpdateWifiFirmwareOnlyCommand.ExecuteAsync(null);
        }
        else
        {
            _downloads.LatestRelease = FakeFirmwareDownloadService.Release("3.9.0");
            run = _shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
            await Eventually.True(() => _shell.Firmware.FirmwareUpdateConfirm.IsOpen);
            _shell.Firmware.FirmwareUpdateConfirm.AffirmativeCommand.Execute(null);
        }

        await _downloads.Started.WaitAsync(HangGuard);
        return run;
    }

    /// <summary>Each package download waits until the test ends it.</summary>
    private sealed class HeldDownloads(string directory) : FakeFirmwareDownloadService
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void End(Exception? failure)
        {
            if (failure is null) { _end.SetResult(); } else { _end.SetException(failure); }
        }

        public override async Task<string?> DownloadFirmwareByTagAsync(
            string tagName, string destinationDirectory, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await _end.Task;
            var path = Path.Combine(directory, "firmware.hex");
            await File.WriteAllTextAsync(path, ":00000001FF\n", cancellationToken);
            return path;
        }

        public override async Task<WifiFirmwareDownloadResult?> DownloadWifiFirmwareAsync(
            string destinationDirectory, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await _end.Task;
            return null;
        }
    }

    /// <summary>An import that waits until the test ends it.</summary>
    private sealed class HeldImporter : ISdCardSessionImporter
    {
        private readonly TaskCompletionSource<SdCardImportResult> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _starts;

        public int Starts => Volatile.Read(ref _starts);

        public void End() => _end.TrySetException(new IOException("the end of the test"));

        public Task<SdCardImportResult> ImportFromDeviceAsync(
            IStreamingDevice device, string fileName, IProgress<ImportProgress>? progress = null, CancellationToken ct = default, IReadOnlyList<string>? laterParts = null)
        {
            Interlocked.Increment(ref _starts);
            return _end.Task;
        }
    }

    private sealed class MessageBoxes : IMessageBoxService
    {
        internal List<string> Shown { get; } = [];

        public Task<MessageBoxResult> ShowAsync(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            Shown.Add(messageBoxText);
            return Task.FromResult(MessageBoxResult.OK);
        }
    }
}
