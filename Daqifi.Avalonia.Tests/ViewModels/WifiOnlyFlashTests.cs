using Avalonia.Controls;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Core.Firmware;
using Daqifi.Desktop;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// What FLASH WIFI tells the user at each end of a run: a success, a cancel, an image that is
/// installed on a board that did not come back, and a failure. The flash itself is in the coordinator,
/// which has its own tests.
/// </summary>
/// <remarks>
/// In <see cref="AppHostCollection"/> because the command writes
/// <c>ConnectionManager.Instance.DeviceBeingUpdated</c>.
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class WifiOnlyFlashTests : IDisposable
{
    private const string FailedText =
        "WiFi firmware flash failed. " + CoreFlashFailures.RestartText + " After that, start the update again.";

    private readonly TestUiThread _ui = new() { IsThisThread = true };
    private readonly RecordingDialogs _dialogs = new();
    private readonly FakeFirmwareDownloadService _downloads = new();
    private readonly CapturingTransport _transport = new();
    private readonly TestCoreDevice _core;
    private readonly SerialStreamingDevice _device;
    private DaqifiViewModel? _shell;

    public WifiOnlyFlashTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _device = new SerialStreamingDevice("COM-TEST-WIFI", _core) { DeviceSerialNo = "SN-WIFI", IsWifiFirmwareOutdated = true };
        _device.Metadata = _device.Metadata with
        {
            Capabilities = _device.Metadata.Capabilities with { HasWincWifiModule = true }
        };
    }

    public void Dispose()
    {
        ConnectionManager.Instance.DeviceBeingUpdated = null;
        _shell?.Dispose();
        _core.Dispose();
        _transport.Dispose();
    }

    [Fact]
    public async Task ASuccess_SaysSo_AndTheModuleIsNoLongerOutOfDate()
    {
        // On a computer that cannot flash, the coordinator returns with no error: the shortest run
        // that ends well.
        var shell = AShell(canFlashWifiModule: false);

        await shell.Firmware.UpdateWifiFirmwareOnlyCommand.ExecuteAsync(null);

        Assert.Equal(["Success: WiFi firmware update completed successfully."], _dialogs.Shown);
        Assert.True(shell.Firmware.IsUploadComplete);
        Assert.False(shell.Firmware.SelectedDeviceFirmwareUpdateFailed);
        Assert.False(_device.IsWifiFirmwareOutdated);
        AssertTheRunEnded(shell);
    }

    /// <summary>
    /// The user can open the drawer of another board while the flash runs. The flash then took the
    /// notice off that board, and the board with the new firmware kept its own.
    /// </summary>
    [Fact]
    public async Task ASuccess_ClearsTheNoticeOfTheFlashedBoard_NotOfTheOneSelectedMeanwhile()
    {
        var shell = AShell(canFlashWifiModule: false);
        var other = new SerialStreamingDevice("COM-TEST-OTHER") { DeviceSerialNo = "SN-OTHER", IsWifiFirmwareOutdated = true };
        shell.Firmware.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(shell.Firmware.IsFirmwareUploading) && shell.Firmware.IsFirmwareUploading)
            {
                shell.SelectedDevice = other;
            }
        };

        await shell.Firmware.UpdateWifiFirmwareOnlyCommand.ExecuteAsync(null);

        Assert.Same(other, shell.SelectedDevice);
        Assert.Equal(["Success: WiFi firmware update completed successfully."], _dialogs.Shown);
        Assert.False(_device.IsWifiFirmwareOutdated);
        Assert.True(other.IsWifiFirmwareOutdated);
    }

    [Fact]
    public async Task ACancel_ShowsNoDialog_AndIsNoFailure()
    {
        var shell = AShell();
        _downloads.OnWifiDownload = () =>
        {
            Assert.Same(_device, ConnectionManager.Instance.DeviceBeingUpdated);
            Assert.True(shell.Firmware.CancelFirmwareUploadCommand.CanExecute(null));
            shell.Firmware.CancelFirmwareUploadCommand.Execute(null);
            Assert.Equal("Canceling firmware update...", shell.Firmware.FirmwareUpdateStatusText);
            throw new OperationCanceledException();
        };

        await shell.Firmware.UpdateWifiFirmwareOnlyCommand.ExecuteAsync(null);

        Assert.Empty(_dialogs.Shown);
        Assert.False(shell.Firmware.IsUploadComplete);
        Assert.False(shell.Firmware.SelectedDeviceFirmwareUpdateFailed);
        AssertTheRunEnded(shell);
    }

    /// <summary>
    /// The image is on the module, and only the return of the board timed out. The dialog says that it
    /// is installed, and the drawer does not say that the update failed.
    /// </summary>
    [Fact]
    public async Task AnInstalledImage_OnABoardThatDidNotComeBack_IsNoFailure()
    {
        var shell = AShell();
        _downloads.OnWifiDownload = () => throw Failure(FirmwareUpdateState.ReconnectingAfterFlash);

        await shell.Firmware.UpdateWifiFirmwareOnlyCommand.ExecuteAsync(null);

        var text = FirmwareFailureClassifier.BuildInstalledButNotReconnectedMessage(FirmwareUpdateState.ReconnectingAfterFlash);
        Assert.Equal(["Error: " + text], _dialogs.Shown);
        Assert.False(shell.Firmware.IsUploadComplete);
        Assert.False(shell.Firmware.SelectedDeviceFirmwareUpdateFailed);
        AssertTheRunEnded(shell);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailure_SaysWhatToDo_AndTheDrawerKeepsIt(bool fromCore)
    {
        var shell = AShell();
        _downloads.OnWifiDownload = () => throw (fromCore
            ? Failure(FirmwareUpdateState.Programming)
            : new InvalidOperationException("no network"));

        await shell.Firmware.UpdateWifiFirmwareOnlyCommand.ExecuteAsync(null);

        Assert.Equal(["Error: " + FailedText], _dialogs.Shown);
        Assert.False(shell.Firmware.IsUploadComplete);
        Assert.True(shell.Firmware.SelectedDeviceFirmwareUpdateFailed);
        Assert.True(_device.IsWifiFirmwareOutdated);
        AssertTheRunEnded(shell);
    }

    [Fact]
    public async Task ABoardThatIsNotConnected_GetsANotice_AndNoRun()
    {
        var shell = AShell(connect: false);

        await shell.Firmware.UpdateWifiFirmwareOnlyCommand.ExecuteAsync(null);

        Assert.Contains(shell.NotificationList, notice => notice.Message.EndsWith("before attempting a WiFi firmware update."));
        Assert.Equal(0, _downloads.WifiDownloads);
        Assert.Empty(_dialogs.Shown);
        AssertTheRunEnded(shell);
    }

    /// <summary>
    /// A worker thread does not wait for the UI thread to show its result. When the app closed at the
    /// end of an update, that wait threw, and the log said that the user canceled a good update.
    /// </summary>
    [Fact]
    public void AResultFromAWorkerThread_DoesNotWaitForTheUiThread()
    {
        var shell = AShell();
        var ui = new TestUiThread();
        shell.Firmware.UiThread = ui;

        ((IFirmwareUpdateHost)shell.Firmware).ShowFirmwareError("The flash failed.");

        Assert.Empty(_dialogs.Shown);
        ui.RunPosted();
        Assert.Equal(["Error: The flash failed."], _dialogs.Shown);
    }

    private DaqifiViewModel AShell(bool canFlashWifiModule = true, bool connect = true)
    {
        if (connect) { _core.Connect(); }
        _shell = new DaqifiViewModel(
            _dialogs, new FakeFirmwareUpdateService(), _downloads, canFlashWifiModule: canFlashWifiModule);
        _shell.Firmware.UiThread = _ui;
        _shell.ConnectedDevices.Add(_device);
        _shell.SelectedDevice = _device;
        return _shell;
    }

    private static void AssertTheRunEnded(DaqifiViewModel shell)
    {
        Assert.False(shell.Firmware.IsFirmwareUploading);
        Assert.False(shell.Firmware.CancelFirmwareUploadCommand.CanExecute(null));
        Assert.Null(ConnectionManager.Instance.DeviceBeingUpdated);
    }

    private static FirmwareUpdateException Failure(FirmwareUpdateState state) =>
        new(state, "Flash", "The tool stopped.");

    private sealed class RecordingDialogs : IDialogService
    {
        public List<string> Shown { get; } = [];

        public void Register(Control view) { }

        public void Unregister(Control view) { }

        public Task<bool?> ShowDialogAsync<T>(object ownerViewModel, object viewModel) where T : Window
        {
            Assert.IsType<DaqifiViewModel>(ownerViewModel);
            Shown.Add(viewModel switch
            {
                ErrorDialogViewModel error => "Error: " + error.ErrorMessage,
                SuccessDialogViewModel success => "Success: " + success.SuccessMessage,
                _ => viewModel.GetType().Name,
            });
            return Task.FromResult<bool?>(true);
        }
    }
}
