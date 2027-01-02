using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #539: the Firmware Settings window could close during an upload, and the upload went on
/// with no progress, no cancel and no result. The window now asks
/// <see cref="FirmwareDialogViewModel.RefuseCloseDuringUpload"/> before it closes. These facts pin the
/// answer for each phase of an upload, with a download and a write that never complete on their own,
/// so no test reaches a real device.
///
/// <para>
/// The window half — that <c>FirmwareDialog.OnClosing</c> really cancels the close — needs a real
/// window and is gated by the capture harness screen <c>dialog-firmware-close-refused</c>, which calls
/// <c>Close()</c> on an uploading dialog and fails if the window goes away.
/// </para>
/// </summary>
public sealed class FirmwareDialogCloseDuringUploadTests : IDisposable
{
    private readonly ParkedDownloadService _downloads = new() { RefuseDownloads = true };
    private readonly FakeFirmwareUpdateService _updates = new() { ParkUntilCancelled = true, RefuseWifiFlash = true };
    private readonly RecordingKeepAwake _awake = new();
    private readonly string _hexFile = Path.Combine(Path.GetTempPath(), $"daqifi-539-{Guid.NewGuid():N}.hex");

    public FirmwareDialogCloseDuringUploadTests()
    {
        File.WriteAllText(_hexFile, ":00000001FF\n");
    }

    public void Dispose()
    {
        File.Delete(_hexFile);
    }

    private FirmwareDialogViewModel CreateViewModel() =>
        new(hidDeviceName: "DAQiFi Bootloader",
            firmwareDownloadService: _downloads,
            firmwareUpdateService: _updates)
        {
            KeepAwake = _awake,
        };

    [Fact]
    public void An_idle_window_may_close()
    {
        var viewModel = CreateViewModel();

        Assert.False(viewModel.RefuseCloseDuringUpload());
        Assert.False(viewModel.CloseRefusedDuringUpload);
    }

    /// <summary>Result B in the issue: the close arrives while the firmware is being written.</summary>
    [Fact]
    public async Task A_close_during_the_write_is_refused_and_the_reason_is_shown()
    {
        var viewModel = CreateViewModel();
        viewModel.FirmwareFilePath = _hexFile;

        var upload = viewModel.UploadFirmwareCommand.ExecuteAsync(null);
        await _updates.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(viewModel.RefuseCloseDuringUpload());
        Assert.True(viewModel.CloseRefusedDuringUpload);

        viewModel.CancelUploadFirmwareCommand.Execute(null);
        await upload.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(viewModel.IsFirmwareUploading);
        Assert.False(viewModel.RefuseCloseDuringUpload());
    }

    /// <summary>A computer that falls asleep during the write leaves a board without firmware.</summary>
    [Fact]
    public async Task The_computer_stays_awake_during_the_write()
    {
        var viewModel = CreateViewModel();
        viewModel.FirmwareFilePath = _hexFile;

        var upload = viewModel.UploadFirmwareCommand.ExecuteAsync(null);
        await _updates.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, _awake.Held);

        viewModel.CancelUploadFirmwareCommand.Execute(null);
        await upload.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, _awake.Held);
    }

    /// <summary>
    /// Result A in the issue: the close arrives while the firmware file downloads, before the write
    /// lease exists. This is the gap that let discovery restart under the write that followed.
    /// </summary>
    [Fact]
    public async Task A_close_during_the_download_is_refused()
    {
        var viewModel = CreateViewModel();
        viewModel.SelectedFirmware = new FirmwareOption { DeviceModel = "DAQiFi", Version = "3.8.0" };

        var upload = viewModel.UploadFirmwareCommand.ExecuteAsync(null);
        await _downloads.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(viewModel.RefuseCloseDuringUpload());

        viewModel.CancelUploadFirmwareCommand.Execute(null);
        await upload.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(_updates.Started.Task.IsCompleted, "The write must not start after a cancelled download.");
        Assert.False(viewModel.RefuseCloseDuringUpload());
    }

    /// <summary>The reason belongs to the upload that refused the close, not to the next one.</summary>
    [Fact]
    public async Task A_new_upload_starts_without_the_previous_reason()
    {
        var viewModel = CreateViewModel();
        viewModel.FirmwareFilePath = _hexFile;

        var first = viewModel.UploadFirmwareCommand.ExecuteAsync(null);
        await _updates.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        viewModel.RefuseCloseDuringUpload();
        viewModel.CancelUploadFirmwareCommand.Execute(null);
        await first.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(viewModel.CloseRefusedDuringUpload);

        _updates.ResetStarted();
        var second = viewModel.UploadFirmwareCommand.ExecuteAsync(null);
        await _updates.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(viewModel.CloseRefusedDuringUpload);

        viewModel.CancelUploadFirmwareCommand.Execute(null);
        await second.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// Issue #1122: the overlay showed "Upload Progress: 42%" under the progress bar. The line now
    /// gives only the number, as the export dialog does.
    /// </summary>
    [Fact]
    public void The_progress_line_shows_only_the_percentage()
    {
        var viewModel = CreateViewModel();

        viewModel.UploadFirmwareProgress = 42;

        Assert.Equal("42%", viewModel.UploadFirmwareProgressText);
    }

    #region Fakes
    /// <summary>A firmware download that runs until it is cancelled. The release feed reports nothing.</summary>
    private sealed class ParkedDownloadService : FakeFirmwareDownloadService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<string?> DownloadLatestFirmwareAsync(
            string destinationDirectory,
            bool includePreRelease = false,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        }
    }
    #endregion
}
