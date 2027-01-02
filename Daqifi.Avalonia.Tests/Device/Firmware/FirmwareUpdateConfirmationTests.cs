using Daqifi.Core.Device;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Models;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device.Firmware;

/// <summary>
/// Pins issue #564: one click on UPDATE in the device drawer started a firmware write, with no
/// prompt, and nothing told the user that the update can erase the device's WiFi settings.
/// <para>
/// The coordinator now asks the host to confirm after its guards and before anything touches the
/// device, and adds a "set the WiFi settings again" notification after a successful write. The
/// device here is the app's real <see cref="SerialStreamingDevice"/> over a connected Core device on
/// a <see cref="CapturingTransport"/>, so a confirmed run really reaches
/// <see cref="IFirmwareUpdateService.UpdateFirmwareAsync(Daqifi.Core.Device.IStreamingDevice,string,FirmwareUpdateTarget?,IProgress{FirmwareUpdateProgress}?,CancellationToken)"/>
/// — which is what makes "a cancel never reaches it" a fact rather than a run that stopped early
/// for some other reason. Every run is a manual (PIC32-only) upload, so no WiFi step is involved.
/// </para>
/// </summary>
public sealed class FirmwareUpdateConfirmationTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly PromptHost _host = new();
    private readonly FakeFirmwareUpdateService _updates = new() { RefuseWifiFlash = true };
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "daqifi-firmware-confirm-tests", Guid.NewGuid().ToString("N"));
    private readonly ScriptedDownloadService _downloads;
    private readonly CapturingTransport _transport = new();
    private readonly DaqifiStreamingDevice _core;
    private readonly SerialStreamingDevice _device;

    public FirmwareUpdateConfirmationTests()
    {
        _downloads = new ScriptedDownloadService(Path.Combine(_dataDirectory, "downloads"));
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _device = new SerialStreamingDevice("COM-TEST-564", _core)
        {
            DeviceSerialNo = "SN564",
            DeviceVersion = "3.8.0",
            FriendlyName = "Bench Nq1",
            DeviceType = DeviceType.Nyquist1,
        };
        _host.SelectedDevice = _device;
        _host.FirmwareFilePath = FirmwareFile();
    }

    public void Dispose()
    {
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
        if (Directory.Exists(_dataDirectory))
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
    }

    private FirmwareUpdateCoordinator CreateCoordinator() =>
        new(_host,
            _updates,
            _downloads,
            NullLogger<FirmwareUpdateService>.Instance,
            new RecordingAppLogger(),
            _dataDirectory,
            wifiUpdateModeSettleDelay: TimeSpan.Zero,
            canFlashWifiModule: false,
            // The version read after the write (issue #570) asks the device for a status reply. The
            // devices here never answer, so the real reader would wait its full timeout in every
            // run that writes. These facts are about the prompt and the write, not that read.
            readPostRestartVersion: (_, _) => Task.FromResult<string?>(null),
            // The WiFi-settings read after the write (issue #642) waits and asks for a reply too.
            readPostRestartNetworkSettings: (_, _) => Task.FromResult<ReportedNetworkSettings?>(null))
        {
            // The devices here answer nothing, so the real question would wait.
            AskOtherProgramUse = (_, _) => Task.FromResult(Daqifi.Desktop.Device.OtherProgramUse.None),
        };

    #region The write starts only after the user confirms
    /// <summary>
    /// The ticket's first verification: a cancel never reaches the write and the uploading flag never
    /// goes up. "Untouched" is asserted as broadly as the host can see it — no status text, no WiFi
    /// probe quiesce, no download, no notification, and the user's file selection kept for a retry.
    /// </summary>
    [Fact]
    public async Task A_cancel_leaves_the_device_untouched()
    {
        _host.Answer = false;
        var selectedFile = _host.FirmwareFilePath;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(1, _host.PromptCount);
        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.Equal(0, _downloads.DownloadCount);
        Assert.Equal(0, _host.QuiesceCount);
        Assert.False(_host.IsFirmwareUploading);
        Assert.False(_host.FlagWasEverRaised);
        Assert.Empty(_host.StatusWrites);
        Assert.Empty(_host.Notifications);
        Assert.Equal(0, _host.SucceededCount);
        Assert.Equal(selectedFile, _host.FirmwareFilePath);
    }

    /// <summary>
    /// Issue #1634: the write is for the processor of the Nyquist. For another board neither the
    /// newest release nor a chosen file goes to the device, and the user is told why.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_board_that_is_not_a_Nyquist_is_never_written(bool fromFile)
    {
        _device.DeviceType = DeviceType.Unknown;
        _downloads.Releases.Add(Release("3.9.0"));
        if (!fromFile) { _host.FirmwareFilePath = string.Empty; }

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.Equal(0, _host.PromptCount);
        Assert.Equal(0, _downloads.DownloadCount);
        Assert.False(_host.FlagWasEverRaised);
        Assert.Equal(FirmwareUpdateCoordinator.NotANyquistMessage, Assert.Single(_host.ErrorMessages));
    }

    /// <summary>The one image of a release is for the Nyquist 1. Nothing is asked or downloaded for the others.</summary>
    [Theory]
    [InlineData(DeviceType.Nyquist2)]
    [InlineData(DeviceType.Nyquist3)]
    public async Task A_Nyquist_2_or_3_gets_no_release(DeviceType type)
    {
        _device.DeviceType = type;
        _downloads.Releases.Add(Release("3.9.0"));
        _host.FirmwareFilePath = string.Empty;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.Equal(0, _host.PromptCount);
        Assert.Equal(0, _downloads.DownloadCount);
        Assert.Equal(FirmwareUpdateCoordinator.NoReleaseMessage, Assert.Single(_host.ErrorMessages));
    }

    /// <summary>A file that the user chose is the way to update these boards.</summary>
    [Theory]
    [InlineData(DeviceType.Nyquist2)]
    [InlineData(DeviceType.Nyquist3)]
    public async Task A_Nyquist_2_or_3_can_be_updated_from_a_file(DeviceType type)
    {
        _device.DeviceType = type;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(1, _updates.Pic32FlashCount);
        Assert.Empty(_host.ErrorMessages);
    }

    /// <summary>A custom board takes the file that names it, in any case of the letters. A Nyquist takes old files, which name none.</summary>
    [Theory]
    [InlineData("PumpRig1", "PUMPRIG1", true)]
    [InlineData("PumpRig1", "PumpRig2", false)]
    [InlineData("PumpRig1", null, false)]
    [InlineData("Nq1", "Nq1", true)]
    [InlineData("Nq1", null, true)]
    [InlineData("Nq1", "PumpRig1", false)]
    public async Task A_file_goes_only_on_the_board_it_names(string partNumber, string? namedByFile, bool isWritten)
    {
        _device.DeviceType = DeviceTypeDetector.DetectFromPartNumber(partNumber);
        _device.Metadata = _device.Metadata with
        {
            PartNumber = partNumber,
            CapabilityDocument = new Daqifi.Core.Device.Capabilities.CapabilityDocument { SchemaVersion = 2 },
        };
        await File.WriteAllTextAsync(_host.FirmwareFilePath, ImageFor(namedByFile));
        var file = _host.FirmwareFilePath;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(isWritten ? 1 : 0, _updates.Pic32FlashCount);
        Assert.Equal(isWritten ? 1 : 0, _host.PromptCount);
        Assert.Equal(isWritten ? [] : [FirmwareUpdateCoordinator.FileOfAnotherBoardMessage(file)], _host.ErrorMessages);
    }

    /// <summary>A Nyquist can be known by its type alone. A file that names another board is still not for it.</summary>
    [Theory]
    [InlineData("PumpRig1", false)]
    [InlineData("Nq3", false)]
    [InlineData("Nq1", true)]
    [InlineData(null, true)]
    public async Task A_Nyquist_without_a_part_number_takes_only_files_for_its_type(string? namedByFile, bool isWritten)
    {
        _device.DeviceType = DeviceType.Nyquist1;
        Assert.Equal(string.Empty, _device.DevicePartNumber);
        await File.WriteAllTextAsync(_host.FirmwareFilePath, ImageFor(namedByFile));
        var file = _host.FirmwareFilePath;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(isWritten ? 1 : 0, _updates.Pic32FlashCount);
        Assert.Equal(isWritten ? 1 : 0, _host.PromptCount);
        Assert.Equal(isWritten ? [] : [FirmwareUpdateCoordinator.FileOfAnotherBoardMessage(file)], _host.ErrorMessages);
    }

    /// <summary>An Intel HEX file with the mark that the firmware has for its board, or with none.</summary>
    private static string ImageFor(string? board)
    {
        var data = System.Text.Encoding.ASCII.GetBytes(board is null ? "no mark" : $"DAQIFI-IMAGE-BOARD:{board}\0");
        byte[] record = [(byte)data.Length, 0, 0, 0, .. data];
        var sum = (byte)-record.Sum(b => b);
        return $":020000041D00DD\n:{Convert.ToHexString(record)}{sum:X2}\n:00000001FF\n";
    }

    /// <summary>The same object can turn out to be a Nyquist 3 while the release downloads.</summary>
    [Fact]
    public async Task A_release_is_not_written_to_a_board_that_became_a_Nyquist_3()
    {
        _downloads.Releases.Add(Release("3.9.0"));
        _downloads.WhileDownloading = () => _device.DeviceType = DeviceType.Nyquist3;
        _host.FirmwareFilePath = string.Empty;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(1, _downloads.DownloadCount);
        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.Equal(FirmwareUpdateCoordinator.NoReleaseMessage, Assert.Single(_host.ErrorMessages));
    }

    /// <summary>
    /// Review of PR #1637: a status can change the type of the same device object after the first
    /// check, while the question is open. The user's "yes" must not write then.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_type_that_changes_while_the_prompt_is_open_stops_the_write(bool fromFile)
    {
        _downloads.Releases.Add(Release("3.9.0"));
        if (!fromFile) { _host.FirmwareFilePath = string.Empty; }
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.PendingAnswer = answer.Task;
        var run = CreateCoordinator().UploadFirmwareAsync();
        Assert.True(_host.IsPromptOpen);

        _device.DeviceType = DeviceType.Unknown;
        answer.SetResult(true);
        await run.WaitAsync(Timeout);

        AssertRefusedDuringTheRun();
    }

    /// <summary>The same during the download, which can take long.</summary>
    [Fact]
    public async Task A_type_that_changes_during_the_download_stops_the_write()
    {
        _downloads.Releases.Add(Release("3.9.0"));
        _downloads.WhileDownloading = () => _device.DeviceType = DeviceType.Unknown;
        _host.FirmwareFilePath = string.Empty;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(1, _downloads.DownloadCount);
        AssertRefusedDuringTheRun();
    }

    private void AssertRefusedDuringTheRun()
    {
        Assert.Equal(1, _host.PromptCount);
        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.False(_host.IsFirmwareUploading);
        Assert.Empty(_host.SuccessMessages);
        Assert.Equal(FirmwareUpdateCoordinator.NotANyquistMessage, Assert.Single(_host.ErrorMessages));
    }

    /// <summary>The ticket's second verification: a confirm starts the write, once.</summary>
    [Fact]
    public async Task A_confirm_starts_the_write_once()
    {
        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(1, _host.PromptCount);
        Assert.Equal(1, _updates.Pic32FlashCount);
        Assert.True(_host.IsUploadComplete);
        Assert.Equal(1, _host.SucceededCount);
        Assert.False(_host.IsFirmwareUploading);
    }

    /// <summary>
    /// While the prompt is open nothing has started: the flag is down, so the drawer shows no Cancel
    /// for a run that does not exist, and the write waits for the answer.
    /// </summary>
    [Fact]
    public async Task Nothing_runs_while_the_prompt_is_open()
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.PendingAnswer = answer.Task;

        var run = CreateCoordinator().UploadFirmwareAsync();

        Assert.False(run.IsCompleted);
        Assert.Equal(1, _host.PromptCount);
        Assert.False(_host.FlagWasEverRaised);
        Assert.Empty(_host.StatusWrites);
        Assert.Equal(0, _updates.Pic32FlashCount);

        answer.SetResult(true);
        await run.WaitAsync(Timeout);

        Assert.Equal(1, _updates.Pic32FlashCount);
    }

    /// <summary>
    /// The prompt is awaited, so the drawer can be pointed at another device under it. A "yes" given
    /// for one device must not write the device that happens to be selected when it arrives — nor
    /// the one it was given for, which the drawer no longer shows.
    /// </summary>
    [Fact]
    public async Task A_confirm_for_a_device_that_is_no_longer_selected_writes_nothing()
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.PendingAnswer = answer.Task;

        var run = CreateCoordinator().UploadFirmwareAsync();
        _host.SelectedDevice = new SerialStreamingDevice("COM-TEST-OTHER");
        answer.SetResult(true);
        await run.WaitAsync(Timeout);

        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.False(_host.FlagWasEverRaised);
    }

    /// <summary>
    /// Another run that started while the prompt was open wins; the late "yes" adds nothing to it.
    /// </summary>
    [Fact]
    public async Task A_confirm_that_arrives_during_another_run_writes_nothing()
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.PendingAnswer = answer.Task;

        var run = CreateCoordinator().UploadFirmwareAsync();
        _host.IsFirmwareUploading = true;
        answer.SetResult(true);
        await run.WaitAsync(Timeout);

        Assert.Equal(0, _updates.Pic32FlashCount);
    }

    /// <summary>
    /// The prompt comes after the coordinator's guards: a device the update cannot run on gets no
    /// prompt, because confirming would then do nothing.
    /// </summary>
    [Fact]
    public async Task A_device_the_update_cannot_run_on_gets_no_prompt()
    {
        _host.SelectedDevice = null;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(0, _host.PromptCount);
    }

    /// <summary>A run already in progress is not interrupted by a prompt for a second one.</summary>
    [Fact]
    public async Task A_run_in_progress_gets_no_second_prompt()
    {
        _host.IsFirmwareUploading = true;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(0, _host.PromptCount);
        Assert.Equal(0, _updates.Pic32FlashCount);
    }
    #endregion

    #region What the prompt says
    /// <summary>
    /// The ticket's list: the device name, the installed and new versions, the duration, the cable
    /// warning and the erase warning — read off what the coordinator actually handed the host.
    /// </summary>
    [Fact]
    public async Task The_prompt_names_the_device_the_versions_and_the_risks()
    {
        _host.Answer = false;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal("Update firmware?", _host.LastTitle);
        var message = _host.LastMessage;
        Assert.Contains("Device: Bench Nq1\n", message);
        Assert.Contains("Serial number: SN564\n", message);
        Assert.Contains("Installed version: 3.8.0", message);
        Assert.Contains("New version: the file firmware.hex", message);
        Assert.Contains("approximately 1 minute", message);
        Assert.Contains("The device restarts during the update.", message);
        Assert.Contains("Do not disconnect the USB cable", message);
        Assert.Contains("can erase the WiFi settings and the calibration", message);
    }

    /// <summary>An auto-update names the release resolved for it.</summary>
    [Fact]
    public void An_auto_update_names_the_resolved_release()
    {
        var message = FirmwareUpdateCoordinator.DescribeFirmwareUpdate(_device, "3.9.0", manualFirmwarePath: string.Empty);

        Assert.Contains("Installed version: 3.8.0", message);
        Assert.Contains("New version: 3.9.0", message);
    }

    /// <summary>
    /// Issue #774: the drawer's REINSTALL button runs the same command, so the prompt says what the
    /// write is. Only the version the device already has is a reinstall; a file never is, because
    /// the app cannot read its version.
    /// </summary>
    [Theory]
    [InlineData("3.9.0", "3.9.0", "Reinstall firmware?")]
    [InlineData("3.8.0", "3.9.0", "Update firmware?")]
    [InlineData("3.10.0", "3.9.0", "Update firmware?")]
    [InlineData("", "3.9.0", "Update firmware?")]
    public void The_prompt_title_says_reinstall_only_for_the_installed_version(
        string installed, string release, string expected)
    {
        _device.DeviceVersion = installed;

        Assert.Equal(expected, FirmwareUpdateCoordinator.ConfirmTitleFor(_device, Release(release)));
    }

    [Fact]
    public void A_file_is_never_a_reinstall()
    {
        _device.DeviceVersion = "3.9.0";

        Assert.Equal("Update firmware?", FirmwareUpdateCoordinator.ConfirmTitleFor(_device, release: null));
    }

    /// <summary>
    /// A device that has not reported its version gets "unknown" in words rather than an empty field.
    /// </summary>
    [Fact]
    public void An_unknown_installed_version_is_named_rather_than_left_blank()
    {
        var device = new SerialStreamingDevice("COM-TEST-564-BLANK");

        var message = FirmwareUpdateCoordinator.DescribeFirmwareUpdate(device, "3.9.0", string.Empty);

        Assert.Contains("Installed version: unknown", message);
    }
    #endregion

    #region The notification after the write
    /// <summary>
    /// A successful write leaves a notification, owned by the device, that tells the user to set the
    /// WiFi settings again — the success dialog closes and the status line hides when the run ends.
    /// </summary>
    [Fact]
    public async Task A_successful_write_tells_the_user_to_set_the_wifi_settings_again()
    {
        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        var notification = Assert.Single(_host.Notifications);
        Assert.Equal("SN564", notification.DeviceSerialNo);
        // No WiFi settings were known before or after the write, so the text cannot say what changed.
        Assert.Equal(FirmwareUpdateMessages.WifiSettingsMayBeErased("Bench Nq1"), notification.Message);
        Assert.False(notification.IsFirmwareUpdate);
    }

    /// <summary>A failed write changed nothing the user must redo, so it adds no such notification.</summary>
    [Fact]
    public async Task A_failed_write_adds_no_wifi_notification()
    {
        _updates.Pic32Failure = new InvalidOperationException("simulated flash failure");

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(1, _updates.Pic32FlashCount);
        Assert.Empty(_host.Notifications);
    }

    /// <summary>Two updates of one device leave one reminder, not two.</summary>
    [Fact]
    public async Task A_second_update_does_not_stack_a_second_notification()
    {
        var coordinator = CreateCoordinator();

        await coordinator.UploadFirmwareAsync().WaitAsync(Timeout);
        _host.FirmwareFilePath = FirmwareFile();
        await coordinator.UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(2, _updates.Pic32FlashCount);
        Assert.Single(_host.Notifications);
    }
    #endregion

    #region The write is the firmware the prompt named
    /// <summary>
    /// Review finding 1 on PR #575, automatic path: release A is the latest when the prompt opens and
    /// release B is published before the user answers. The write must be A — the version the user
    /// agreed to — downloaded by its tag, never "whatever is latest now".
    /// </summary>
    [Fact]
    public async Task An_auto_update_writes_the_release_the_prompt_named_even_if_a_newer_one_appears()
    {
        _host.FirmwareFilePath = string.Empty;
        _downloads.Releases.Add(Release("3.9.0"));
        _downloads.Releases.Add(Release("3.9.1"));

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Contains("New version: 3.9.0", _host.LastMessage);
        Assert.Equal(["v3.9.0"], _downloads.DownloadedTags);
        Assert.Equal(0, _downloads.LatestFirmwareDownloadCount);
        Assert.Equal([_downloads.PathFor("v3.9.0")], _updates.FlashedPaths);
    }

    /// <summary>
    /// Review finding 1, manual path: the path is read once, before the prompt. A path that changes
    /// while the prompt is open does not redirect the write to a file the prompt never named.
    /// </summary>
    [Fact]
    public async Task A_manual_update_writes_the_file_the_prompt_named_even_if_the_path_changes()
    {
        var namedFile = _host.FirmwareFilePath;
        var otherFile = Path.Combine(_dataDirectory, "other.hex");
        File.WriteAllText(otherFile, ":00000001FF\n");
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.PendingAnswer = answer.Task;

        var run = CreateCoordinator().UploadFirmwareAsync();
        _host.FirmwareFilePath = otherFile;
        answer.SetResult(true);
        await run.WaitAsync(Timeout);

        Assert.Contains("New version: the file firmware.hex", _host.LastMessage);
        Assert.Equal([namedFile], _updates.FlashedPaths);
    }

    /// <summary>
    /// Review finding 1, no release: a prompt that cannot name the version must not start a write. No
    /// prompt opens, nothing is written, the pane is not left "uploading", and the user is told why.
    /// </summary>
    [Fact]
    public async Task No_release_means_no_prompt_and_no_write()
    {
        _host.FirmwareFilePath = string.Empty;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        AssertStoppedBeforeThePrompt();
        Assert.Equal([FirmwareUpdateCoordinator.ReleaseNotFoundMessage], _host.ErrorMessages);
    }

    /// <summary>The same when the lookup itself fails, which is what no internet connection looks like.</summary>
    [Fact]
    public async Task A_failed_release_lookup_means_no_prompt_and_no_write()
    {
        _host.FirmwareFilePath = string.Empty;
        _downloads.WhileLookingUp = () => throw new HttpRequestException("no route to host");

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        AssertStoppedBeforeThePrompt();
        Assert.Equal([FirmwareUpdateCoordinator.ReleaseNotFoundMessage], _host.ErrorMessages);
    }

    /// <summary>
    /// A selected file that is gone is found before the prompt, so the user is not asked to confirm a
    /// write that would then fail.
    /// </summary>
    [Fact]
    public async Task A_missing_manual_file_means_no_prompt_and_no_write()
    {
        _host.FirmwareFilePath = Path.Combine(_dataDirectory, "deleted.hex");

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        AssertStoppedBeforeThePrompt();
        var error = Assert.Single(_host.ErrorMessages);
        Assert.Contains("deleted.hex", error);
    }

    private void AssertStoppedBeforeThePrompt()
    {
        Assert.Equal(0, _host.PromptCount);
        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.Equal(0, _downloads.DownloadCount);
        Assert.False(_host.FlagWasEverRaised);
        Assert.False(_host.IsFirmwareUploading);
        Assert.Empty(_host.StatusWrites);
    }
    #endregion

    #region The success dialog
    /// <summary>
    /// Review finding 2 on PR #575: the success dialog itself tells the user to set the WiFi settings
    /// again, in the same words as the notification, after the completion text.
    /// </summary>
    [Fact]
    public async Task The_success_dialog_tells_the_user_to_set_the_wifi_settings_again()
    {
        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        // The first paragraph is the version text of issue #570 (here the reader gives no version, so
        // "unknown"); the WiFi instruction of issue #564 follows after an empty line.
        var device = Assert.IsAssignableFrom<Daqifi.Desktop.Device.IStreamingDevice>(_host.SelectedDevice);
        var message = Assert.Single(_host.SuccessMessages);
        Assert.Equal(
            FirmwareUpdateMessages.UpdateSucceeded(
                Daqifi.Desktop.Device.DeviceLabels.For(device), device.DeviceVersion, reportedVersion: null)
            + "\n\n" + FirmwareUpdateMessages.WifiSettingsMayBeErased(Daqifi.Desktop.Device.DeviceLabels.For(device)),
            message);
        Assert.Equal(
            FirmwareUpdateMessages.WifiSettingsMayBeErased(Daqifi.Desktop.Device.DeviceLabels.For(device)),
            Assert.Single(_host.Notifications).Message);
    }
    #endregion

    #region Leaving while the update is being prepared (coordinator)
    /// <summary>
    /// Review finding 3 on PR #575: the release lookup awaits the network before the prompt opens.
    /// A cancel during it ends the run at once — even though this lookup ignores its token — and the
    /// lookup finishing afterwards opens nothing: no prompt, no error, no write.
    /// </summary>
    [Fact]
    public async Task A_cancel_during_the_lookup_ends_the_run_and_a_late_lookup_opens_nothing()
    {
        _host.FirmwareFilePath = string.Empty;
        var lookup = HoldTheLookup();
        var coordinator = CreateCoordinator();

        var run = coordinator.UploadFirmwareAsync();
        Assert.False(run.IsCompleted);
        coordinator.CancelPreparation();
        await run.WaitAsync(Timeout);

        Assert.True(_downloads.LookupTokens.Single().IsCancellationRequested);
        lookup.SetResult(Release("3.9.0"));
        await Task.Yield();

        Assert.Equal(0, _host.PromptCount);
        Assert.Empty(_host.ErrorMessages);
        Assert.Equal(0, _downloads.DownloadCount);
        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.False(_host.FlagWasEverRaised);
    }

    /// <summary>
    /// The check after the lookup does not depend on the cancel alone: a different device selected
    /// during the lookup, with no cancel at all, still means no prompt.
    /// </summary>
    [Fact]
    public async Task A_different_device_selected_during_the_lookup_means_no_prompt()
    {
        _host.FirmwareFilePath = string.Empty;
        var lookup = HoldTheLookup();

        var run = CreateCoordinator().UploadFirmwareAsync();
        _host.SelectedDevice = new SerialStreamingDevice("COM-TEST-OTHER");
        lookup.SetResult(Release("3.9.0"));
        await run.WaitAsync(Timeout);

        Assert.Equal(0, _host.PromptCount);
        Assert.Empty(_host.ErrorMessages);
        Assert.Equal(0, _updates.Pic32FlashCount);
    }

    /// <summary>
    /// A lookup that completes with nothing changed opens the prompt as before, and the write uses
    /// the tag that lookup resolved.
    /// </summary>
    [Fact]
    public async Task A_lookup_that_completes_with_nothing_changed_prompts_and_writes_that_tag()
    {
        _host.FirmwareFilePath = string.Empty;
        var lookup = HoldTheLookup();

        var run = CreateCoordinator().UploadFirmwareAsync();
        lookup.SetResult(Release("3.9.0"));
        await run.WaitAsync(Timeout);

        Assert.Equal(1, _host.PromptCount);
        Assert.Contains("New version: 3.9.0", _host.LastMessage);
        Assert.Equal(["v3.9.0"], _downloads.DownloadedTags);
        Assert.Equal([_downloads.PathFor("v3.9.0")], _updates.FlashedPaths);
    }

    /// <summary>
    /// The rule for a second UPDATE during a pending lookup: it is ignored. It returns at once, it
    /// starts no second lookup, and the first request goes on to one prompt and one write.
    /// </summary>
    [Fact]
    public async Task A_second_update_during_a_pending_lookup_is_ignored()
    {
        _host.FirmwareFilePath = string.Empty;
        var lookup = HoldTheLookup();
        var coordinator = CreateCoordinator();

        var first = coordinator.UploadFirmwareAsync();
        var second = coordinator.UploadFirmwareAsync();
        await second.WaitAsync(Timeout);
        Assert.Equal(1, _downloads.LookupCount);

        lookup.SetResult(Release("3.9.0"));
        await first.WaitAsync(Timeout);

        Assert.Equal(1, _host.PromptCount);
        Assert.Equal(1, _updates.Pic32FlashCount);
    }

    /// <summary>
    /// The manual path has no lookup and keeps its behaviour: the prompt opens at once, and a cancel
    /// of the preparation closes it with "no" and writes nothing — what a tab change did before.
    /// </summary>
    [Fact]
    public async Task A_manual_update_has_no_lookup_and_a_cancel_closes_its_prompt()
    {
        var coordinator = CreateCoordinator();
        _host.PendingAnswer = new TaskCompletionSource<bool>().Task;

        var run = coordinator.UploadFirmwareAsync();
        Assert.True(_host.IsPromptOpen);
        coordinator.CancelPreparation();
        await run.WaitAsync(Timeout);

        Assert.Equal(0, _downloads.LookupCount);
        Assert.False(_host.IsPromptOpen);
        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.False(_host.FlagWasEverRaised);
    }

    /// <summary>A cancel after a run has started does not touch the run.</summary>
    [Fact]
    public async Task A_cancel_of_the_preparation_does_not_stop_a_started_write()
    {
        var coordinator = CreateCoordinator();
        _updates.OnPic32Flash = coordinator.CancelPreparation;

        await coordinator.UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(1, _updates.Pic32FlashCount);
        Assert.Equal(1, _host.SucceededCount);
    }
    #endregion

    #region Leaving while the update is being prepared (the real view models)
    /// <summary>
    /// The finding as the user meets it, on the real <see cref="DaqifiViewModel"/>: UPDATE, then
    /// another tab while the lookup runs. The UPDATE command is no longer busy, nothing is written,
    /// the late lookup opens no prompt, and going back to Devices shows none.
    /// </summary>
    /// <remarks>
    /// Nothing here pumps <c>Dispatcher.UIThread</c>, which the test project cannot do: the command,
    /// the coordinator and the overlay view model are all plain awaits and property writes.
    /// </remarks>
    [Fact]
    public async Task Leaving_the_devices_tab_during_the_lookup_frees_the_command_and_opens_no_prompt()
    {
        var lookup = HoldTheLookup();
        var shell = ShellOnDevicesTab();

        var run = shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
        Assert.True(shell.Firmware.UploadFirmwareCommand.IsRunning);
        shell.SelectedIndex = 0;
        await run.WaitAsync(Timeout);

        Assert.False(shell.Firmware.UploadFirmwareCommand.IsRunning);
        lookup.SetResult(Release("3.9.0"));
        await Task.Yield();
        shell.SelectedIndex = 3;

        Assert.False(shell.Firmware.FirmwareUpdateConfirm.IsOpen);
        Assert.False(shell.Firmware.IsFirmwareUploading);
        Assert.Equal(0, _updates.Pic32FlashCount);
    }

    /// <summary>The drawer closed during the lookup: no prompt.</summary>
    [Fact]
    public async Task Closing_the_drawer_during_the_lookup_opens_no_prompt()
    {
        var lookup = HoldTheLookup();
        var shell = ShellOnDevicesTab();
        using var pane = new DevicesPaneViewModel(shell);
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(_device));

        var run = shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
        pane.CloseSettingsCommand.Execute(null);
        await run.WaitAsync(Timeout);
        lookup.SetResult(Release("3.9.0"));
        await Task.Yield();

        Assert.False(shell.Firmware.UploadFirmwareCommand.IsRunning);
        Assert.False(shell.Firmware.FirmwareUpdateConfirm.IsOpen);
        Assert.Equal(0, _updates.Pic32FlashCount);
    }

    /// <summary>Another device selected during the lookup: the command ends at once, no prompt.</summary>
    [Fact]
    public async Task Selecting_another_device_during_the_lookup_opens_no_prompt()
    {
        var lookup = HoldTheLookup();
        var shell = ShellOnDevicesTab();

        var run = shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
        shell.SelectedDevice = new SerialStreamingDevice("COM-TEST-OTHER");
        await run.WaitAsync(Timeout);
        lookup.SetResult(Release("3.9.0"));
        await Task.Yield();

        Assert.False(shell.Firmware.FirmwareUpdateConfirm.IsOpen);
        Assert.Equal(0, _updates.Pic32FlashCount);
    }

    /// <summary>
    /// Nothing changed during the lookup: the prompt opens as before and names the resolved
    /// release. (The write that follows a "yes" is pinned at the coordinator level above; here the
    /// test answers CANCEL, because the success path shows a dialog through the UI dispatcher.)
    /// </summary>
    [Fact]
    public async Task A_lookup_with_nothing_changed_opens_the_prompt_on_the_real_view_model()
    {
        var lookup = HoldTheLookup();
        var shell = ShellOnDevicesTab();

        var run = shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
        lookup.SetResult(Release("3.9.0"));
        for (var i = 0; i < 100 && !shell.Firmware.FirmwareUpdateConfirm.IsOpen; i++)
        {
            await Task.Delay(10);
        }

        Assert.True(shell.Firmware.FirmwareUpdateConfirm.IsOpen);
        Assert.Contains("New version: 3.9.0", shell.Firmware.FirmwareUpdateConfirm.Message);

        shell.Firmware.FirmwareUpdateConfirm.NegativeCommand.Execute(null);
        await run.WaitAsync(Timeout);
        Assert.Equal(0, _updates.Pic32FlashCount);
    }

    /// <summary>
    /// What a tab change did before the lookup existed still holds, now through the preparation's
    /// token: an open prompt (here a manual upload, which has no lookup) closes, and the command ends.
    /// </summary>
    [Fact]
    public async Task Leaving_the_devices_tab_closes_an_open_prompt_on_the_real_view_model()
    {
        var shell = ShellOnDevicesTab();
        shell.Firmware.FirmwareFilePath = FirmwareFile();

        var run = shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
        Assert.True(shell.Firmware.FirmwareUpdateConfirm.IsOpen);
        shell.SelectedIndex = 0;
        await run.WaitAsync(Timeout);

        Assert.False(shell.Firmware.FirmwareUpdateConfirm.IsOpen);
        Assert.False(shell.Firmware.UploadFirmwareCommand.IsRunning);
        Assert.Equal(0, _downloads.LookupCount);
        Assert.Equal(0, _updates.Pic32FlashCount);
    }

    /// <summary>
    /// Issue #699: UPDATE during a run opened the prompt, and a "yes" stopped the device's stream
    /// while the toggle kept reading LOGGING ON. Now the command is disabled and refuses with a
    /// message; no prompt opens and nothing is written. The run here is a second device that logs
    /// to its SD card, which <see cref="DaqifiViewModel.IsLogging"/> reads as ON without the app
    /// host that a recording needs. A manual upload, so without the refusal the prompt opens at once.
    /// </summary>
    [Fact]
    public async Task Update_during_a_run_opens_no_prompt_on_the_real_view_model()
    {
        var shell = ShellOnDevicesTab();
        shell.Firmware.FirmwareFilePath = FirmwareFile();
        var logging = new RecordingStreamingDevice("Nq1-699-SD", Daqifi.Desktop.Device.ConnectionType.Usb);
        shell.ConnectedDevices.Add(logging);
        logging.StartSdCardLogging();
        Assert.True(shell.IsLogging);

        Assert.False(shell.Firmware.UploadFirmwareCommand.CanExecute(null));
        await shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null).WaitAsync(Timeout);

        Assert.False(shell.Firmware.FirmwareUpdateConfirm.IsOpen);
        Assert.False(shell.Firmware.IsFirmwareUploading);
        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.Contains(shell.NotificationList, n => n.Message == FirmwareUpdateViewModel.FirmwareLockedByRunMessage);
        Assert.True(logging.IsLoggingToSdCard);
    }

    /// <summary>
    /// UPDATE during an import from the SD card opened the prompt, which said nothing about the import,
    /// and a "yes" restarted the device in the middle of it. Now it is refused with the reason, and
    /// works again when the import ends.
    /// </summary>
    [Fact]
    public async Task Update_during_an_sd_card_import_opens_no_prompt_on_the_real_view_model()
    {
        var shell = ShellOnDevicesTab();
        shell.Firmware.FirmwareFilePath = FirmwareFile();
        using var deviceLogs = new DeviceLogsViewModel(new RecordingAppLogger(), importer: null);
        // The app creates the pane only in a started host; a test puts one in place.
        typeof(DaqifiViewModel).GetProperty(nameof(DaqifiViewModel.DeviceLogsViewModel))!.SetValue(shell, deviceLogs);

        deviceLogs.BeginCancellableBusy(); // as IMPORT ALL does
        var refused = shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
        var asked = shell.Firmware.FirmwareUpdateConfirm.IsOpen;
        shell.Firmware.FirmwareUpdateConfirm.NegativeCommand.Execute(null);
        await refused.WaitAsync(Timeout);

        Assert.False(asked);
        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.Contains(shell.NotificationList, n => n.Message == FirmwareUpdateViewModel.FirmwareLockedBySdCardTransferMessage);

        deviceLogs.EndBusy();
        var allowed = shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
        Assert.True(shell.Firmware.FirmwareUpdateConfirm.IsOpen);
        shell.Firmware.FirmwareUpdateConfirm.NegativeCommand.Execute(null);
        await allowed.WaitAsync(Timeout);
    }

    /// <summary>
    /// Review of #699: UPDATE checks the run lock only when it is clicked. A run that starts during
    /// the release lookup (here a device that starts logging to its SD card, which the shell hears
    /// through the device's announcement) must end the preparation: the late lookup opens no prompt,
    /// the command is free, and nothing is written.
    /// </summary>
    [Fact]
    public async Task A_run_that_starts_during_the_lookup_opens_no_prompt_on_the_real_view_model()
    {
        var lookup = HoldTheLookup();
        var shell = ShellOnDevicesTab();
        var logging = new RecordingStreamingDevice("Nq1-699-LATE", Daqifi.Desktop.Device.ConnectionType.Usb)
        {
            AnnouncesSdCardLogging = true,
        };
        shell.ConnectedDevices.Add(logging);

        var run = shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
        Assert.True(shell.Firmware.UploadFirmwareCommand.IsRunning);
        logging.StartSdCardLogging();
        Assert.True(shell.IsDeviceSetupLockedByRun);
        await run.WaitAsync(Timeout);

        lookup.SetResult(Release("3.9.0"));
        for (var i = 0; i < 20 && !shell.Firmware.FirmwareUpdateConfirm.IsOpen; i++)
        {
            await Task.Delay(10);
        }

        Assert.False(shell.Firmware.FirmwareUpdateConfirm.IsOpen);
        Assert.False(shell.Firmware.UploadFirmwareCommand.IsRunning);
        Assert.False(shell.Firmware.IsFirmwareUploading);
        Assert.Equal(0, _updates.Pic32FlashCount);
        Assert.True(logging.IsLoggingToSdCard);
    }

    /// <summary>
    /// The same for a prompt that is already open (a manual upload, which has no lookup) when a run
    /// starts: the prompt closes, and the command ends with nothing written.
    /// </summary>
    [Fact]
    public async Task A_run_that_starts_with_the_prompt_open_closes_it_on_the_real_view_model()
    {
        var shell = ShellOnDevicesTab();
        shell.Firmware.FirmwareFilePath = FirmwareFile();
        var logging = new RecordingStreamingDevice("Nq1-699-OPEN", Daqifi.Desktop.Device.ConnectionType.Usb)
        {
            AnnouncesSdCardLogging = true,
        };
        shell.ConnectedDevices.Add(logging);

        var run = shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
        Assert.True(shell.Firmware.FirmwareUpdateConfirm.IsOpen);
        logging.StartSdCardLogging();
        await run.WaitAsync(Timeout);

        Assert.False(shell.Firmware.FirmwareUpdateConfirm.IsOpen);
        Assert.False(shell.Firmware.UploadFirmwareCommand.IsRunning);
        Assert.Equal(0, _updates.Pic32FlashCount);
    }

    /// <summary>
    /// A shell over this test's services, with the device selected and the Devices tab showing —
    /// the state the drawer's UPDATE button is clicked in. An auto-update, so the lookup runs.
    /// </summary>
    private DaqifiViewModel ShellOnDevicesTab()
    {
        var shell = new DaqifiViewModel(new NullDialogService(), _updates, _downloads)
        {
            SelectedIndex = 3,
            SelectedDevice = _device,
        };
        shell.Firmware.FirmwareFilePath = string.Empty;
        return shell;
    }
    #endregion

    #region Helpers
    /// <summary>Makes every release lookup wait until the test completes the returned source.</summary>
    private TaskCompletionSource<FirmwareReleaseInfo?> HoldTheLookup()
    {
        var lookup = new TaskCompletionSource<FirmwareReleaseInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _downloads.PendingLookup = lookup;
        return lookup;
    }

    private static FirmwareReleaseInfo Release(string version) => FakeFirmwareDownloadService.Release(version);

    /// <summary>A stand-in PIC32 image: the coordinator checks only that the file exists.</summary>
    private string FirmwareFile()
    {
        Directory.CreateDirectory(_dataDirectory);
        var path = Path.Combine(_dataDirectory, "firmware.hex");
        File.WriteAllText(path, ":00000001FF\n");
        return path;
    }

    /// <summary>Host whose prompt behaves as the real one does, and can be held open.</summary>
    private sealed class PromptHost : FakeFirmwareUpdateHost
    {
        /// <summary>An answer the test resolves later, to hold the prompt open; null answers at once.</summary>
        public Task<bool>? PendingAnswer { get; set; }

        /// <summary>True while a prompt is open: shown and neither answered nor closed.</summary>
        public bool IsPromptOpen { get; private set; }

        public bool FlagWasEverRaised { get; private set; }

        public int SucceededCount => SuccessMessages.Count;

        public override bool IsFirmwareUploading
        {
            get => base.IsFirmwareUploading;
            set
            {
                base.IsFirmwareUploading = value;
                FlagWasEverRaised |= value;
            }
        }

        /// <summary>
        /// Behaves as the real host does: a cancelled token opens nothing, and cancelling the token
        /// closes an open prompt with "no".
        /// </summary>
        public override async Task<bool> ConfirmFirmwareUpdateAsync(
            string title,
            string message,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            var answerAtOnce = base.ConfirmFirmwareUpdateAsync(title, message, cancellationToken);
            IsPromptOpen = true;
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (cancellationToken.Register(() => closed.TrySetResult(false)))
            {
                var answer = await Task.WhenAny(PendingAnswer ?? answerAtOnce, closed.Task);
                IsPromptOpen = false;
                return await answer;
            }
        }
    }

    /// <summary>
    /// Download service with a scripted release feed. <see cref="Releases"/> is what successive
    /// <c>GetLatestReleaseAsync</c> calls return, the last entry repeating, and what
    /// <c>DownloadLatestFirmwareAsync</c> treats as "latest now" — so "A, then B" models a release
    /// published while the prompt is open. Both download methods write a stand-in file named after the
    /// release they fetched, so the path the flash receives says which release it was.
    /// </summary>
    private sealed class ScriptedDownloadService(string directory) : FakeFirmwareDownloadService
    {
        private int _answered;

        public List<FirmwareReleaseInfo?> Releases { get; } = [];

        /// <summary>When set, every lookup returns this task, which the test completes by hand.</summary>
        public TaskCompletionSource<FirmwareReleaseInfo?>? PendingLookup { get; set; }

        public List<CancellationToken> LookupTokens { get; } = [];

        /// <summary>Runs while a release downloads, before the file is there.</summary>
        public Action? WhileDownloading { get; set; }

        public int DownloadCount => LatestFirmwareDownloadCount + DownloadedTags.Count;

        public override async Task<FirmwareReleaseInfo?> GetLatestReleaseAsync(
            bool includePreRelease = false,
            CancellationToken cancellationToken = default)
        {
            LookupTokens.Add(cancellationToken);
            await base.GetLatestReleaseAsync(includePreRelease, cancellationToken);

            // A lookup the test completes by hand. It deliberately ignores the token, the worst
            // case: the coordinator must stop waiting on its own when the preparation is cancelled.
            if (PendingLookup != null)
            {
                return await PendingLookup.Task;
            }

            return Releases.Count == 0 ? null : Releases[Math.Min(_answered++, Releases.Count - 1)];
        }

        public override async Task<string?> DownloadLatestFirmwareAsync(
            string destinationDirectory,
            bool includePreRelease = false,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            await base.DownloadLatestFirmwareAsync(destinationDirectory, includePreRelease, progress, cancellationToken);
            return Releases.LastOrDefault() is { } latest ? WriteFile(latest.TagName) : null;
        }

        public override async Task<string?> DownloadFirmwareByTagAsync(
            string tagName,
            string destinationDirectory,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            await base.DownloadFirmwareByTagAsync(tagName, destinationDirectory, progress, cancellationToken);
            WhileDownloading?.Invoke();
            return WriteFile(tagName);
        }

        /// <summary>The path a download of <paramref name="tagName"/> lands at.</summary>
        public string PathFor(string tagName) => Path.Combine(directory, $"release-{tagName}.hex");

        private string WriteFile(string tagName)
        {
            Directory.CreateDirectory(directory);
            var path = PathFor(tagName);
            File.WriteAllText(path, ":00000001FF\n");
            return path;
        }
    }
    #endregion
}
