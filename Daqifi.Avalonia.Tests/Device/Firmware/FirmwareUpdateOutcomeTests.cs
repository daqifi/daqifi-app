using Daqifi.Core.Device;
using Daqifi.Core.Device.Network;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using DeviceLabels = Daqifi.Desktop.Device.DeviceLabels;

namespace Daqifi.Avalonia.Tests.Device.Firmware;

/// <summary>
/// Issue #570: what the user reads during and after a firmware update.
/// <list type="number">
/// <item>The status line is made from the report's <see cref="FirmwareUpdateProgress.State"/> in user
/// words, never from Core's <see cref="FirmwareUpdateProgress.CurrentOperation"/>
/// ("Programming record 4587 of 54957").</item>
/// <item>The success dialog names the device, the old version and the new version.</item>
/// <item>A successful run leaves the progress bar empty.</item>
/// </list>
/// No test here needs hardware: the PIC32 flash is a stub, and the device is the app's real
/// <see cref="SerialStreamingDevice"/> over a real Core device on a capturing transport, which is
/// the cheapest device that passes the coordinator's "is it connected" guard.
/// </summary>
public class FirmwareUpdateOutcomeTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly FakeFirmwareUpdateHost _host = new();
    private readonly FakeFirmwareDownloadService _downloads = new() { LatestRelease = FakeFirmwareDownloadService.Release("3.9.0") };
    private readonly FakeFirmwareUpdateService _updates = new() { RequireTarget = true };
    private readonly RecordingAppLogger _logger = new();
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "daqifi-firmware-outcome-tests", Guid.NewGuid().ToString("N"));

    /// <summary>
    /// The version the post-restart reader gives: what the restarted device put in its status reply,
    /// or null when the version is not known. The reader itself is <c>PostRestartFirmwareVersion</c>,
    /// which #574 tests; here it is a seam.
    /// </summary>
    private string? _postRestartVersion;

    /// <summary>
    /// Runs in place of the reader, after <see cref="_postRestartVersion"/> is chosen. Lets a test
    /// see when the reader was asked and with which token.
    /// </summary>
    private Func<CancellationToken, Task>? _onReadPostRestartVersion;

    private int _postRestartReads;

    /// <summary>
    /// The WiFi settings the post-restart network reader gives (issue #642), or null when they are
    /// not known. The reader itself is <c>PostRestartNetworkSettings</c>, which
    /// <c>PostRestartNetworkSettingsTests</c> tests; here it is a seam.
    /// </summary>
    private ReportedNetworkSettings? _postRestartNetwork;

    /// <summary>Runs in place of the network reader, before <see cref="_postRestartNetwork"/> is returned.</summary>
    private Func<CancellationToken, Task>? _onReadPostRestartNetwork;

    /// <summary>
    /// <c>canFlashWifiModule: false</c> and a device with no WINC module keep the run to the PIC32
    /// half, which is the half this ticket is about.
    /// </summary>
    private FirmwareUpdateCoordinator CreateCoordinator(bool canFlashWifiModule = false) =>
        new(_host,
            _updates,
            _downloads,
            NullLogger<FirmwareUpdateService>.Instance,
            _logger,
            _dataDirectory,
            wifiUpdateModeSettleDelay: TimeSpan.Zero,
            canFlashWifiModule: canFlashWifiModule,
            readPostRestartVersion: async (_, token) =>
            {
                Interlocked.Increment(ref _postRestartReads);
                if (_onReadPostRestartVersion != null)
                {
                    await _onReadPostRestartVersion(token);
                }

                return _postRestartVersion;
            },
            readPostRestartNetworkSettings: async (_, token) =>
            {
                if (_onReadPostRestartNetwork != null)
                {
                    await _onReadPostRestartNetwork(token);
                }

                return _postRestartNetwork;
            })
        {
            // The devices here answer nothing, so the real question would wait.
            CalibrationOf = _ => null,
            AskOtherProgramUse = (_, _) => Task.FromResult(Daqifi.Desktop.Device.OtherProgramUse.None),
            // One short attempt: no test here has a WiFi module that answers.
            ChipInfoRetry = FirmwareUpdateCoordinator.WifiChipInfoRetryOptions with
            {
                MaximumAttempts = 1,
                TotalTimeout = TimeSpan.FromMilliseconds(100),
            },
        };

    public void Dispose()
    {
        if (Directory.Exists(_dataDirectory))
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    #region 1. Status text
    public static TheoryData<FirmwareUpdateState> AllStates()
    {
        var data = new TheoryData<FirmwareUpdateState>();
        foreach (var state in Enum.GetValues<FirmwareUpdateState>())
        {
            data.Add(state);
        }

        return data;
    }

    /// <summary>
    /// Every state Core can report gives a status text in user words, and none of them is the
    /// fallback: a state added to the enum without a text here fails this test instead of showing
    /// a generic line. Two states may share a text.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllStates))]
    public void Every_state_has_a_user_text(FirmwareUpdateState state)
    {
        var text = FirmwareUpdateMessages.DescribeState(state);

        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.NotEqual(FirmwareUpdateMessages.UnknownStateText, text);
        Assert.DoesNotContain("record", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bootloader", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("application firmware", text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A state from a later Core release still gives a sensible line.</summary>
    [Fact]
    public void An_unknown_state_gives_the_fallback_text()
    {
        Assert.Equal(
            FirmwareUpdateMessages.UnknownStateText,
            FirmwareUpdateMessages.DescribeState((FirmwareUpdateState)999));
    }

    /// <summary>
    /// The regression: the progress handler copied <see cref="FirmwareUpdateProgress.CurrentOperation"/>
    /// into the status line. It must now write the text for the report's state.
    /// </summary>
    [Fact]
    public async Task The_status_line_shows_the_state_text_and_not_the_core_operation_text()
    {
        using var harness = ConnectedDevice();
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _updates.Reports.Add(new FirmwareUpdateProgress
        {
            State = FirmwareUpdateState.Programming,
            PercentComplete = 26,
            CurrentOperation = "Programming record 4587 of 54957",
        });

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        // Progress<T> runs its handler on the thread pool when there is no synchronization
        // context, so the write can land after the run returns.
        var expected = FirmwareUpdateMessages.DescribeState(FirmwareUpdateState.Programming);
        Assert.True(
            SpinWait.SpinUntil(() => _host.StatusWrites.Contains(expected), Timeout),
            $"The status line never showed '{expected}'; saw: {string.Join(" | ", _host.StatusWrites)}");
        Assert.DoesNotContain(_host.StatusWrites, text => text.Contains("record", StringComparison.OrdinalIgnoreCase));
    }
    #endregion

    #region 2. Success text
    [Fact]
    public void The_success_text_names_the_device_and_both_versions()
    {
        var text = FirmwareUpdateMessages.UpdateSucceeded("Nq1", "3.8.0", "3.9.0");

        Assert.Equal("Nq1 now has firmware 3.9.0. The old version was 3.8.0.", text);
    }

    /// <summary>
    /// The device did not report a version after its restart: the text says the version is unknown
    /// and names no release.
    /// </summary>
    [Fact]
    public void An_unreported_new_version_is_unknown()
    {
        var text = FirmwareUpdateMessages.UpdateSucceeded("Nq1", "3.8.0", reportedVersion: "");

        Assert.Equal(
            "Nq1 has new firmware. The new version is unknown, because the device did not report it. " +
            "The old version was 3.8.0.",
            text);
    }

    [Fact]
    public void A_reinstall_of_the_same_version_says_so()
    {
        var text = FirmwareUpdateMessages.UpdateSucceeded("Nq1", "3.9.0", "3.9.0");

        Assert.Equal("Nq1 now has firmware 3.9.0. This is the same version as before.", text);
    }

    [Fact]
    public void An_unknown_old_version_is_left_out()
    {
        Assert.Equal("Nq1 now has firmware 3.9.0.", FirmwareUpdateMessages.UpdateSucceeded("Nq1", "", "3.9.0"));
    }

    /// <summary>
    /// Review findings on #577: the dialog must name the version from the restarted device's own
    /// status reply — not a release the app looked up, and not Core's shared metadata. Here the
    /// release feed says 3.9.0, Core's metadata still says 3.8.0, and the reply says 3.8.1.
    /// </summary>
    [Fact]
    public async Task The_success_dialog_names_the_version_from_the_post_restart_reply()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.8.0");
        _host.SelectedDevice = harness.Device;
        _downloads.LatestFirmwarePath = FirmwareFile();
        _downloads.LatestRelease = FakeFirmwareDownloadService.Release("3.9.0");
        _postRestartVersion = "3.8.1";

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(SuccessDialogText("Nyquist 1 now has firmware 3.8.1. The old version was 3.8.0."), Assert.Single(_host.SuccessMessages));
    }

    /// <summary>
    /// The reply had no version (the reader gives null) while Core's metadata still holds the
    /// version from before the restart. The dialog must say unknown, and must not give the old
    /// version or the release as the installed result.
    /// </summary>
    [Fact]
    public async Task The_success_dialog_says_unknown_when_the_reply_has_no_version()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.8.0");
        _host.SelectedDevice = harness.Device;
        _downloads.LatestFirmwarePath = FirmwareFile();
        _downloads.LatestRelease = FakeFirmwareDownloadService.Release("3.9.0");
        _postRestartVersion = null;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        var message = Assert.Single(_host.SuccessMessages);
        Assert.Contains("The new version is unknown", message, StringComparison.Ordinal);
        Assert.DoesNotContain("3.9.0", message, StringComparison.Ordinal);
        Assert.DoesNotContain("now has firmware 3.8.0", message, StringComparison.Ordinal);
    }

    /// <summary>A manual <c>.hex</c> upload reports the device's version the same way.</summary>
    [Fact]
    public async Task A_manual_update_names_the_version_from_the_post_restart_reply()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.8.0");
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartVersion = "3.9.0";

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(SuccessDialogText("Nyquist 1 now has firmware 3.9.0. The old version was 3.8.0."), Assert.Single(_host.SuccessMessages));
        Assert.Equal(string.Empty, _host.FirmwareFilePath);
    }

    /// <summary>
    /// The reader is asked only after the write has returned — a reply before that can come from the
    /// device before its restart.
    /// </summary>
    [Fact]
    public async Task The_version_is_read_after_the_write_returns()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.8.0");
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        var writeReturned = false;
        bool? writeHadReturnedWhenRead = null;
        _updates.OnPic32Flash = () => writeReturned = true;
        _onReadPostRestartVersion = _ =>
        {
            writeHadReturnedWhenRead = writeReturned;
            return Task.CompletedTask;
        };

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.True(writeHadReturnedWhenRead);
    }

    /// <summary>
    /// Review finding on #577: a Cancel during the version read, after a manual write has returned,
    /// must not report the run as canceled — the device is already written. The read ends at once
    /// (the reader honours the token), the version is unknown, and the run reports success.
    /// </summary>
    [Fact]
    public async Task Cancel_during_the_version_read_reports_the_completed_manual_write()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.8.0");
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _updates.OnPic32Flash = () => _host.UploadFirmwareProgress = 100;
        _postRestartVersion = "3.9.0";
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _onReadPostRestartVersion = async token =>
        {
            reading.TrySetResult();
            // As PostRestartFirmwareVersion does: a cancelled token throws OperationCanceledException.
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
        };
        var coordinator = CreateCoordinator();

        var run = coordinator.UploadFirmwareAsync();
        await reading.Task.WaitAsync(Timeout);
        coordinator.CancelUpload();
        await run.WaitAsync(Timeout);

        var message = Assert.Single(_host.SuccessMessages);
        Assert.Contains("The new version is unknown", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Firmware update canceled.", _host.StatusWrites);
        Assert.Equal(0, _host.UploadFirmwareProgress);
        Assert.False(_host.IsFirmwareUploading);
    }

    /// <summary>
    /// The guard in the other direction: a step that has yet to run keeps its cancellation. On the
    /// automatic path the WiFi module step follows the read on the same token; with a module that
    /// has work to do, a Cancel during the read still stops it before the WiFi flash starts. The
    /// dialog says what was installed before the Cancel.
    /// </summary>
    [Fact]
    public async Task Cancel_during_the_version_read_still_stops_the_wifi_step()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.8.0");
        // A WINC module that the app has not read (WifiFirmwareNeedsFlash treats it as outdated), on
        // a machine that can flash it: the WiFi step has work to do.
        harness.Device.Metadata = harness.Device.Metadata with { Capabilities = harness.Device.Metadata.Capabilities with { HasWincWifiModule = true } };
        _host.SelectedDevice = harness.Device;
        _downloads.LatestFirmwarePath = FirmwareFile();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _onReadPostRestartVersion = async token =>
        {
            reading.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
        };
        var coordinator = CreateCoordinator(canFlashWifiModule: true);

        var run = coordinator.UploadFirmwareAsync();
        await reading.Task.WaitAsync(Timeout);
        coordinator.CancelUpload();
        await run.WaitAsync(Timeout);

        Assert.Empty(_host.SuccessMessages);
        Assert.StartsWith("Nyquist 1 has new firmware.", Assert.Single(_host.ErrorMessages), StringComparison.Ordinal);
        Assert.Contains("Firmware update canceled.", _host.StatusWrites);
        Assert.Equal(0, _downloads.WifiDownloads);
        Assert.Equal(0, _updates.WifiFlashes);
    }

    /// <summary>
    /// The coordinator never writes Core's shared metadata: after a successful run the version the
    /// device reported at connect is still there, untouched.
    /// </summary>
    [Fact]
    public async Task A_successful_update_does_not_write_core_metadata()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.8.0");
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        string? seenDuringWrite = null;
        _updates.OnPic32Flash = () => seenDuringWrite = harness.Core.Metadata.FirmwareVersion;
        _postRestartVersion = "3.9.0";

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Single(_host.SuccessMessages);
        Assert.Equal("3.8.0", seenDuringWrite);
        Assert.Equal("3.8.0", harness.Core.Metadata.FirmwareVersion);
        Assert.Equal(1, _postRestartReads);
    }

    /// <summary>The same after a failed run; a failed write also asks no reply.</summary>
    [Fact]
    public async Task A_failed_update_does_not_write_core_metadata()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.8.0");
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        string? seenDuringWrite = null;
        _updates.OnPic32Flash = () =>
        {
            seenDuringWrite = harness.Core.Metadata.FirmwareVersion;
            throw new InvalidOperationException("flash failed");
        };

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Empty(_host.SuccessMessages);
        Assert.Equal("3.8.0", seenDuringWrite);
        Assert.Equal("3.8.0", harness.Core.Metadata.FirmwareVersion);
        Assert.Equal(0, _postRestartReads);
    }


    #endregion

    #region 3. Progress after the update
    /// <summary>
    /// The bar stayed at 100 % after a successful update. The stub sets it full, as the last
    /// progress report does, and the run must empty it.
    /// </summary>
    [Fact]
    public async Task A_successful_update_leaves_the_progress_bar_empty()
    {
        using var harness = ConnectedDevice();
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _updates.OnPic32Flash = () =>
        {
            _host.UploadFirmwareProgress = 100;
            _host.UploadWiFiProgress = 100;
        };

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Single(_host.SuccessMessages);
        Assert.Equal(0, _host.UploadFirmwareProgress);
        Assert.Equal(0, _host.UploadWiFiProgress);
    }

    /// <summary>
    /// The guard on the reset: a FAILED update keeps its bar, so the user can see how far it got
    /// before the error dialog. Only success empties it.
    /// </summary>
    [Fact]
    public async Task A_failed_update_does_not_empty_the_progress_bar()
    {
        using var harness = ConnectedDevice();
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _updates.OnPic32Flash = () =>
        {
            _host.UploadFirmwareProgress = 40;
            throw new InvalidOperationException("flash failed");
        };

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Empty(_host.SuccessMessages);
        Assert.Equal(40, _host.UploadFirmwareProgress);
    }
    #endregion

    #region 4. WiFi settings after the update (issues #642 and #644)
    /// <summary>The access-point SSID the bench Nyquist 1 reported after the 3.9.1 update.</summary>
    private const string AccessPointSsid = "DAQiFi-95AC";

    /// <summary>What the bench board reported after the update: its own access point, open.</summary>
    private static readonly ReportedNetworkSettings ErasedSettings =
        new(WifiMode.SelfHosted, AccessPointSsid, WifiSecurityType.None);

    /// <summary>
    /// Issue #642 through the coordinator: a device that was on a site network with WPA comes back
    /// open, as its own access point. The drawer shows what the device reports, and so does this
    /// device's metadata. Core's copy changes with the device's next status reply: Core 2.0 applies
    /// an open network's 0 itself (core#986, fixed by core#1021), so the app no longer writes it.
    /// </summary>
    [Fact]
    public async Task After_the_update_the_drawer_shows_the_settings_the_device_reports()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        OnSiteNetwork(harness);
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartNetwork = ErasedSettings;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        var drawer = harness.Device.NetworkConfiguration;
        Assert.Equal(WifiMode.SelfHosted, drawer.Mode);
        Assert.Equal(WifiSecurityType.None, drawer.SecurityType);
        Assert.Equal(AccessPointSsid, drawer.Ssid);
        Assert.Equal(WifiSecurityType.None, harness.Device.Metadata.WifiSecurityMode);
        Assert.Equal(AccessPointSsid, harness.Device.Metadata.Ssid);
    }

    /// <summary>
    /// Issue #642, the SSID: the status Core read at the reconnect, during the write, had the SSID
    /// without its suffix (firmware#1266). The SSID of the later status reaches the drawer.
    /// </summary>
    [Fact]
    public async Task An_ssid_that_changes_after_the_reconnect_reaches_the_drawer()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        OnSiteNetwork(harness);
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        // The reconnect inside the write hydrated the short SSID, as on the bench.
        _updates.OnPic32Flash = () => harness.Device.NetworkConfiguration =
            new NetworkConfiguration { Mode = WifiMode.SelfHosted, Ssid = "DAQiFi", SecurityType = WifiSecurityType.WpaPskPhrase };
        _postRestartNetwork = ErasedSettings;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(AccessPointSsid, harness.Device.NetworkConfiguration.Ssid);
        Assert.Equal(WifiSecurityType.None, harness.Device.NetworkConfiguration.SecurityType);
    }

    /// <summary>
    /// The settings are read after the write has returned: a reply before that comes from the
    /// device before its restart.
    /// </summary>
    [Fact]
    public async Task The_wifi_settings_are_read_after_the_write_returns()
    {
        using var harness = ConnectedDevice();
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        var writeReturned = false;
        bool? writeHadReturnedWhenRead = null;
        _updates.OnPic32Flash = () => writeReturned = true;
        _onReadPostRestartNetwork = _ =>
        {
            writeHadReturnedWhenRead = writeReturned;
            return Task.CompletedTask;
        };

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.True(writeHadReturnedWhenRead);
        Assert.Contains(FirmwareUpdateCoordinator.ReadingWifiSettingsStatus, _host.StatusWrites);
    }

    /// <summary>
    /// A Cancel during the settings read does not cancel a run whose writes are complete: the run
    /// reports success, the settings are unknown, and the drawer keeps what it had.
    /// </summary>
    [Fact]
    public async Task Cancel_during_the_wifi_settings_read_reports_the_completed_write()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        OnSiteNetwork(harness);
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartVersion = "3.9.1";
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _onReadPostRestartNetwork = async token =>
        {
            reading.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
        };
        var coordinator = CreateCoordinator();

        var run = coordinator.UploadFirmwareAsync();
        await reading.Task.WaitAsync(Timeout);
        coordinator.CancelUpload();
        await run.WaitAsync(Timeout);

        Assert.Equal(
            SuccessDialogText("Nyquist 1 now has firmware 3.9.1. The old version was 3.9.0."),
            Assert.Single(_host.SuccessMessages));
        Assert.DoesNotContain("Firmware update canceled.", _host.StatusWrites);
        Assert.Equal("SiteNetwork", harness.Device.NetworkConfiguration.Ssid);
    }

    /// <summary>
    /// Issue #644, settings changed: the dialog and the notification say in clear words that the
    /// settings were erased and name the new access point, and the notification has a button that
    /// opens the drawer at NETWORK.
    /// </summary>
    [Fact]
    public async Task Erased_settings_are_named_in_the_dialog_and_the_notification()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        OnSiteNetwork(harness);
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartVersion = "3.9.1";
        _postRestartNetwork = ErasedSettings;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        const string wifiText =
            "The WiFi settings were erased. Nyquist 1 is now its own access point, DAQiFi-95AC. " +
            "To connect it to your network again, open the WiFi settings of the device. " +
            "The update can also have erased the calibration of the device.";
        Assert.Equal(
            "Nyquist 1 now has firmware 3.9.1. The old version was 3.9.0.\n\n" + wifiText,
            Assert.Single(_host.SuccessMessages));

        var notification = Assert.Single(_host.Notifications);
        Assert.Equal(wifiText, notification.Message);
        Assert.Equal(FirmwareUpdateMessages.OpenWifiSettingsActionText, notification.ActionText);
        Assert.NotNull(notification.Action);
        Assert.True(notification.Action.CanExecute(null));

        notification.Action.Execute(null);

        Assert.Same(harness.Device, Assert.Single(_host.NetworkSectionRequests));
    }

    /// <summary>
    /// Review of PR #646: no status reply follows APPLY NETWORK SETTINGS, so the "before" side must
    /// be the settings applied in this session, not the reply read at connect. Here the device
    /// connected as its own access point, the user put it on a site network, and the update erased
    /// that. Compared with the connect reply, the access point it comes back as looked unchanged,
    /// and the user was told nothing.
    /// </summary>
    [Fact]
    public async Task Settings_applied_in_this_session_are_what_the_update_is_compared_with()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        // Core 2.0's metadata is a snapshot that only Core replaces; the test stands in for the
        // status reply that would have carried these settings.
        harness.Core.UpdateMetadataForTest(metadata => metadata with { WifiInfrastructureMode = WifiMode.SelfHosted, WifiSecurityMode = WifiSecurityType.None, Ssid = AccessPointSsid });
        harness.Device.Metadata = harness.Device.Metadata with { WifiInfrastructureMode = WifiMode.SelfHosted, WifiSecurityMode = WifiSecurityType.None, Ssid = AccessPointSsid };

        harness.Device.NetworkConfiguration = new NetworkConfiguration
        {
            Mode = WifiMode.ExistingNetwork,
            SecurityType = WifiSecurityType.WpaPskPhrase,
            Ssid = "SiteNetwork",
            Password = "site-passphrase",
        };
        await harness.Device.UpdateNetworkConfiguration().WaitAsync(Timeout);
        Assert.Equal("SiteNetwork", harness.Device.Metadata.Ssid);
        Assert.Equal(WifiMode.ExistingNetwork, harness.Device.Metadata.WifiInfrastructureMode);

        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartVersion = "3.9.1";
        _postRestartNetwork = ErasedSettings;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.StartsWith("The WiFi settings were erased.", Assert.Single(_host.Notifications).Message);
    }

    /// <summary>Issue #644, settings not changed: no WiFi warning in the dialog, and no notification.</summary>
    [Fact]
    public async Task Unchanged_settings_give_no_wifi_warning()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        OnSiteNetwork(harness);
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartVersion = "3.9.1";
        _postRestartNetwork = new ReportedNetworkSettings(WifiMode.ExistingNetwork, "SiteNetwork", WifiSecurityType.WpaPskPhrase);

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal("Nyquist 1 now has firmware 3.9.1. The old version was 3.9.0.", Assert.Single(_host.SuccessMessages));
        Assert.Empty(_host.Notifications);
    }

    /// <summary>
    /// A device on its factory WiFi settings has the same ones after an erase, so the WiFi settings do
    /// not show the erase. The calibration and the name do.
    /// </summary>
    [Theory]
    [InlineData(false, false, "")]
    [InlineData(true, false, "The update erased the calibration of Nyquist 1. Calibrate it again before you use its readings.")]
    [InlineData(false, true, "The update erased the name \"Rig A\". Nyquist 1 has no name now.")]
    [InlineData(true, true, "The update erased the calibration of Nyquist 1. Calibrate it again before you use its readings. " +
        "The update erased the name \"Rig A\". Nyquist 1 has no name now.")]
    public async Task On_factory_wifi_an_erased_calibration_or_name_is_said(bool calibrationGoes, bool nameGoes, string expected)
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        Reports(harness, WifiMode.SelfHosted, AccessPointSsid, calibrated: true, name: "Rig A");
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartVersion = "3.9.1";
        _postRestartNetwork = ErasedSettings;
        _onReadPostRestartNetwork = _ =>
        {
            Reports(harness, WifiMode.SelfHosted, AccessPointSsid, calibrated: !calibrationGoes, name: nameGoes ? "" : "Rig A");
            return Task.CompletedTask;
        };

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        var device = nameGoes ? "Nyquist 1" : "Rig A";
        expected = expected.Replace("calibration of Nyquist 1", $"calibration of {device}", StringComparison.Ordinal);
        Assert.Equal(
            $"{device} now has firmware 3.9.1. The old version was 3.9.0." + (expected.Length > 0 ? "\n\n" + expected : ""),
            Assert.Single(_host.SuccessMessages));
        Assert.Equal(expected.Length > 0 ? [expected] : [], _host.Notifications.Select(notification => notification.Message));
        // The WiFi settings are as before, so there is no button to them.
        Assert.All(_host.Notifications, notification => Assert.Null(notification.Action));
    }

    /// <summary>
    /// A device that had no calibration and no name lost nothing that can be seen, so an update that
    /// changed nothing gives no warning.
    /// </summary>
    [Fact]
    public async Task On_factory_settings_there_is_no_false_alarm()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        Reports(harness, WifiMode.SelfHosted, AccessPointSsid, calibrated: false, name: "");
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartVersion = "3.9.1";
        _postRestartNetwork = ErasedSettings;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal("Nyquist 1 now has firmware 3.9.1. The old version was 3.9.0.", Assert.Single(_host.SuccessMessages));
        Assert.Empty(_host.Notifications);
    }

    /// <summary>
    /// With other WiFi settings the erase is known already. The text then says what is true of the
    /// calibration: erased, or still there.
    /// </summary>
    [Theory]
    [InlineData(true, " The update erased the calibration of Nyquist 1. Calibrate it again before you use its readings.")]
    [InlineData(false, "")]
    public async Task After_a_wifi_change_the_text_says_what_is_true_of_the_calibration(bool calibrationGoes, string expected)
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        OnSiteNetwork(harness);
        Reports(harness, WifiMode.ExistingNetwork, "SiteNetwork", calibrated: true, name: "");
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartNetwork = ErasedSettings;
        _onReadPostRestartNetwork = _ =>
        {
            Reports(harness, WifiMode.SelfHosted, AccessPointSsid, calibrated: !calibrationGoes, name: "");
            return Task.CompletedTask;
        };

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        var notification = Assert.Single(_host.Notifications);
        Assert.Equal(
            "The WiFi settings were erased. Nyquist 1 is now its own access point, DAQiFi-95AC. " +
            "To connect it to your network again, open the WiFi settings of the device." + expected,
            notification.Message);
        Assert.Equal(FirmwareUpdateMessages.OpenWifiSettingsActionText, notification.ActionText);
    }

    /// <summary>
    /// With no status after the restart, Core still has the old calibration and name. That is no sign
    /// that they are there, so the text stays the cautious one.
    /// </summary>
    [Fact]
    public async Task Without_a_status_after_the_restart_the_text_stays_cautious()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        Reports(harness, WifiMode.SelfHosted, AccessPointSsid, calibrated: true, name: "Rig A");
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartNetwork = null;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(FirmwareUpdateMessages.WifiSettingsMayBeErased("Rig A"), Assert.Single(_host.Notifications).Message);
    }

    /// <summary>What Core and the app hold after a full status of the device.</summary>
    private static void Reports(Harness harness, WifiMode mode, string ssid, bool calibrated, string name)
    {
        var status = new Daqifi.Core.Communication.Messages.DaqifiOutMessage
        {
            DeviceSn = 1,
            AnalogInPortNum = 2,
            AnalogInRes = 65535,
            WifiInfMode = (uint)mode,
            Ssid = ssid,
            FriendlyDeviceName = name,
        };
        // The board sends slope 1 and offset 0 when it has no calibration.
        status.AnalogInCalM.AddRange([1f, calibrated ? 1.0021f : 1f]);
        status.AnalogInCalB.AddRange([0f, 0f]);
        harness.Core.UpdateMetadataForTest(metadata => metadata.WithStatusForTest(status));
        harness.Core.PopulateChannelsFromStatus(status);
        harness.Device.FriendlyName = harness.Core.Metadata.FriendlyName;
        harness.Device.Metadata = harness.Device.Metadata with { WifiInfrastructureMode = mode, Ssid = ssid };
    }

    /// <summary>
    /// Issue #644, values not known: the device did not report its settings after the update, so the
    /// text cannot say that nothing changed. The notification still has the button.
    /// </summary>
    [Fact]
    public async Task Unknown_settings_give_the_cautious_text()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        OnSiteNetwork(harness);
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartNetwork = null;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        var notification = Assert.Single(_host.Notifications);
        Assert.Equal(FirmwareUpdateMessages.WifiSettingsMayBeErased("Nyquist 1"), notification.Message);
        Assert.Equal(FirmwareUpdateMessages.OpenWifiSettingsActionText, notification.ActionText);
        Assert.EndsWith(FirmwareUpdateMessages.WifiSettingsMayBeErased("Nyquist 1"), Assert.Single(_host.SuccessMessages));
    }

    /// <summary>
    /// Issue #644: the dialog and the notification name the device with one rule. The device has a
    /// part number and a serial and no friendly name: both say "Nyquist 1 E898", and neither gives the serial
    /// as the name.
    /// </summary>
    [Fact]
    public async Task The_dialog_and_the_notification_use_the_same_device_name()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        harness.Device.DeviceSerialNo = "9090539562006014104";
        harness.Device.DeviceType = Daqifi.Core.Device.DeviceType.Nyquist1;
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartVersion = "3.9.1";

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        // The label the Devices tile and the rest of the app show (issue #816), not the part number.
        var name = Daqifi.Desktop.Device.DeviceLabels.For(harness.Device);
        Assert.Equal("Nyquist 1 E898", name);
        var serialAsShown = Daqifi.Desktop.Device.DeviceSerials.ToDisplay(harness.Device.DeviceSerialNo);
        var dialog = Assert.Single(_host.SuccessMessages);
        var notification = Assert.Single(_host.Notifications).Message;
        Assert.StartsWith("Nyquist 1 E898 now has firmware", dialog);
        Assert.Contains(" of Nyquist 1 E898.", notification);
        Assert.DoesNotContain("Nq1", dialog);
        Assert.DoesNotContain("Nq1", notification);
        Assert.DoesNotContain(serialAsShown, dialog);
        Assert.DoesNotContain(serialAsShown, notification);
    }

    /// <summary>
    /// A second update replaces the WiFi notification of the same device instead of adding a second
    /// one beside it, also when its text differs, so the list never holds two texts that disagree.
    /// </summary>
    [Fact]
    public async Task A_second_update_replaces_the_wifi_notification_of_the_device()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.9.0");
        harness.Device.DeviceSerialNo = "9090539562006014104";
        OnSiteNetwork(harness);
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        var coordinator = CreateCoordinator();

        _postRestartNetwork = null;
        await coordinator.UploadFirmwareAsync().WaitAsync(Timeout);
        _host.FirmwareFilePath = FirmwareFile();
        _postRestartNetwork = ErasedSettings;
        OnSiteNetwork(harness);
        await coordinator.UploadFirmwareAsync().WaitAsync(Timeout);

        var notification = Assert.Single(_host.Notifications);
        Assert.StartsWith("The WiFi settings were erased.", notification.Message);
    }

    [Fact]
    public void The_wifi_text_for_a_change_that_is_not_an_erase_asks_the_user_to_check()
    {
        var text = FirmwareUpdateMessages.WifiSettingsAfterUpdate(
            "Nyquist 1",
            new ReportedNetworkSettings(WifiMode.ExistingNetwork, "SiteNetwork", null),
            new ReportedNetworkSettings(WifiMode.ExistingNetwork, "OtherNetwork", WifiSecurityType.WpaPskPhrase));

        Assert.Equal(
            "The WiFi settings changed during the update. Nyquist 1 now uses the network OtherNetwork. " +
            "Open the WiFi settings of the device and make sure that they are correct. " +
            "The update can also have erased the calibration of the device.",
            text);
    }

    /// <summary>The SSID comparison is exact: an SSID is case-sensitive.</summary>
    [Fact]
    public void An_ssid_that_differs_only_in_case_is_a_change()
    {
        var text = FirmwareUpdateMessages.WifiSettingsAfterUpdate(
            "Nyquist 1",
            new ReportedNetworkSettings(WifiMode.SelfHosted, "daqifi-95ac", null),
            ErasedSettings);

        Assert.NotNull(text);
    }

    /// <summary>A mode or an SSID that is not known on one side gives the cautious text.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_side_without_a_mode_or_an_ssid_gives_the_cautious_text(bool beforeHasMode, bool afterHasSsid)
    {
        var before = new ReportedNetworkSettings(beforeHasMode ? WifiMode.SelfHosted : null, AccessPointSsid, null);
        var after = new ReportedNetworkSettings(WifiMode.SelfHosted, afterHasSsid ? AccessPointSsid : null, WifiSecurityType.None);

        Assert.Equal(
            FirmwareUpdateMessages.WifiSettingsMayBeErased("Nyquist 1"),
            FirmwareUpdateMessages.WifiSettingsAfterUpdate("Nyquist 1", before, after));
    }

    /// <summary>
    /// Puts the device on a site network with WPA, in Core's metadata, in the wrapper's metadata
    /// and in the drawer, as a connect's hydrate does.
    /// </summary>
    private static void OnSiteNetwork(Harness harness)
    {
        // Core 2.0's metadata is a snapshot that only Core replaces; the test stands in for the
        // status reply that would have carried these settings.
        harness.Core.UpdateMetadataForTest(metadata => metadata with { WifiInfrastructureMode = WifiMode.ExistingNetwork, WifiSecurityMode = WifiSecurityType.WpaPskPhrase, Ssid = "SiteNetwork" });
        harness.Device.Metadata = harness.Device.Metadata with { WifiInfrastructureMode = WifiMode.ExistingNetwork, WifiSecurityMode = WifiSecurityType.WpaPskPhrase, Ssid = "SiteNetwork" };

        harness.Device.NetworkConfiguration = new NetworkConfiguration
        {
            Mode = WifiMode.ExistingNetwork,
            SecurityType = WifiSecurityType.WpaPskPhrase,
            Ssid = "SiteNetwork",
        };
    }
    #endregion

    #region 5. Failure text (issue #672)
    /// <summary>
    /// The device drawer's half of issue #672. A failed flash shows a summary and Core's recovery
    /// guidance, and a programmed-and-verified flash whose device did not come back shows the
    /// "installed, power-cycle" text without raising the error flag. The bootloader dialog must show
    /// the same text for the same exception (<c>FirmwareDialogFailureGuidanceTests</c>), so both test
    /// files assert against one written-out expectation (<see cref="CoreFlashFailures"/>): a change to
    /// either window that makes them differ fails one of them. The one difference: after an erase the
    /// device and its UPDATE button leave the drawer's window, so the drawer also says where to
    /// install the firmware again.
    /// </summary>
    [Theory]
    [MemberData(nameof(CoreFlashFailures.All), MemberType = typeof(CoreFlashFailures))]
    public async Task A_core_failure_shows_the_text_the_bootloader_dialog_shows_and_the_next_step(Pic32FlashCondition condition)
    {
        var failure = CoreFlashFailures.For(condition);
        using var harness = ConnectedDevice();
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _updates.Pic32Failure = failure.Exception;

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        var details = failure.ExpectedText.IndexOf("Details: ", StringComparison.Ordinal);
        var expected = condition is Pic32FlashCondition.CleanBootloader or Pic32FlashCondition.PossiblyHalfFlashed
            ? failure.ExpectedText.Insert(details,
                "The device is no longer in the list of devices, because it has no complete firmware. Install the " +
                "firmware again from the Firmware tab of the connection window." + Environment.NewLine + Environment.NewLine)
            : failure.ExpectedText;
        Assert.Equal([expected], _host.ErrorMessages);
        Assert.Equal(!failure.FirmwareInstalled, _host.HasErrorOccured);
        Assert.Empty(_host.SuccessMessages);

        if (failure.ExpectedErrorLog is null)
        {
            Assert.Empty(_logger.Errors);
        }
        else
        {
            Assert.Equal([failure.ExpectedErrorLog], _logger.Errors);
        }
    }

    /// <summary>
    /// Core 2.4.0 refuses a .hex file with no end before it sends anything to the device
    /// (daqifi-core#1254). The same file fails each time, so the user must get it again. A bad file
    /// sends no Sentry event.
    /// </summary>
    [Fact]
    public async Task A_refused_firmware_file_tells_the_user_to_get_the_file_again()
    {
        using var harness = ConnectedDevice();
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        _updates.Pic32Failure = new InvalidDataException("Firmware HEX file is incomplete.");

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal([FirmwareFailureClassifier.FileRefusedMessage], _host.ErrorMessages);
        Assert.True(_host.HasErrorOccured);
        Assert.Empty(_host.SuccessMessages);
        Assert.Empty(_logger.Errors);
        Assert.Single(_logger.Warnings);
    }

    /// <summary>
    /// The WiFi step of an automatic update runs after the main firmware is written. When its package
    /// cannot be had, the main firmware is installed all the same: the dialog must say so and not send
    /// the user to flash the main firmware again, and the run must finish what it does after a write
    /// (the version on the device, the WiFi settings notification).
    /// </summary>
    [Theory]
    [InlineData("no package")]
    [InlineData("download failed")]
    [InlineData("download timed out")]
    [InlineData("damaged package")]
    public async Task A_failed_wifi_step_says_that_the_main_firmware_is_installed(string failure)
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.8.0");
        harness.Device.Metadata = harness.Device.Metadata with { Capabilities = harness.Device.Metadata.Capabilities with { HasWincWifiModule = true } };
        _host.SelectedDevice = harness.Device;
        _downloads.LatestFirmwarePath = FirmwareFile();
        _downloads.OnWifiDownload = failure switch
        {
            "download failed" => () => throw new HttpRequestException("rate limit exceeded"),
            // As HttpClient reports its own timeout: an OperationCanceledException that no user asked for.
            "download timed out" => () => throw new TaskCanceledException("The request timed out.", new TimeoutException()),
            "damaged package" => () => throw new InvalidDataException("End of Central Directory record could not be found."),
            _ => null,
        };
        _updates.OnPic32Flash = () => _host.UploadFirmwareProgress = 100;
        _postRestartVersion = "3.9.0";

        await CreateCoordinator(canFlashWifiModule: true).UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(1, _downloads.WifiDownloads);
        var message = Assert.Single(_host.ErrorMessages);
        Assert.StartsWith("Nyquist 1 now has firmware 3.9.0. The old version was 3.8.0.", message, StringComparison.Ordinal);
        Assert.Contains("The WiFi module firmware was not updated", message, StringComparison.Ordinal);
        Assert.Contains(FirmwareUpdateMessages.WifiSettingsMayBeErased("Nyquist 1"), message, StringComparison.Ordinal);
        Assert.Empty(_host.SuccessMessages);
        Assert.True(_host.HasErrorOccured);
        Assert.Single(_logger.Errors);
        Assert.Equal("3.9.0", harness.Device.DeviceVersion);
        Assert.Single(_host.Notifications, n => n.ActionText == FirmwareUpdateMessages.OpenWifiSettingsActionText);
        Assert.Equal(0, _host.UploadFirmwareProgress);
    }

    /// <summary>
    /// A Cancel by the user in the same download stops the WiFi step only. The main firmware is
    /// installed, so the dialog says so, and the run finishes what it does after a write: the version on
    /// the device, the old-firmware notification, the WiFi settings notification. It is not a failure.
    /// </summary>
    [Fact]
    public async Task Cancel_during_the_wifi_download_says_that_the_main_firmware_is_installed()
    {
        using var harness = ConnectedDevice(versionBeforeFlash: "3.8.0");
        harness.Device.Metadata = harness.Device.Metadata with { Capabilities = harness.Device.Metadata.Capabilities with { HasWincWifiModule = true } };
        harness.Device.DeviceSerialNo = "SN-CANCEL";
        _host.SelectedDevice = harness.Device;
        _host.SetConnectedDevices(harness.Device);
        _downloads.LatestFirmwarePath = FirmwareFile();
        _updates.OnPic32Flash = () => _host.UploadFirmwareProgress = 100;
        _postRestartVersion = "3.9.0";
        var coordinator = CreateCoordinator(canFlashWifiModule: true);
        await coordinator.RefreshFirmwareUpdatesAsync();
        Assert.Single(_host.Notifications, n => n.IsFirmwareUpdate);
        _downloads.OnWifiDownload = () =>
        {
            coordinator.CancelUpload();
            throw new TaskCanceledException();
        };

        await coordinator.UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal(1, _downloads.WifiDownloads);
        Assert.Contains("Firmware update canceled.", _host.StatusWrites);
        var message = Assert.Single(_host.ErrorMessages);
        var name = DeviceLabels.For(harness.Device);
        Assert.StartsWith($"{name} now has firmware 3.9.0. The old version was 3.8.0.", message, StringComparison.Ordinal);
        Assert.Contains("before the app wrote the firmware of the WiFi module", message, StringComparison.Ordinal);
        Assert.Contains(FirmwareUpdateMessages.WifiSettingsMayBeErased(name), message, StringComparison.Ordinal);
        Assert.Empty(_host.SuccessMessages);
        Assert.False(_host.HasErrorOccured);
        Assert.False(_host.IsUploadComplete);
        Assert.Empty(_logger.Errors);
        Assert.Equal("3.9.0", harness.Device.DeviceVersion);
        Assert.DoesNotContain(_host.Notifications, n => n.IsFirmwareUpdate);
        Assert.Single(_host.Notifications, n => n.ActionText == FirmwareUpdateMessages.OpenWifiSettingsActionText);
        Assert.Equal(0, _host.UploadFirmwareProgress);
    }
    #endregion

    #region 6. The result of a canceled update
    /// <summary>
    /// Core reports what a canceled flash left on the board in its last state event, not in the
    /// exception. The status line goes away with the run, so without a dialog the user saw nothing:
    /// not that the new firmware was already installed, and not how to get a board back that stays in
    /// update mode. A cancel is not a failure, so the drawer's "did not complete" line stays off.
    /// </summary>
    [Theory]
    [InlineData(Pic32FlashCondition.ProgrammedNotConfirmed, "The new firmware was already installed")]
    [InlineData(Pic32FlashCondition.NotChanged, "power-cycle")]
    [InlineData(Pic32FlashCondition.CleanBootloader, "has no firmware")]
    [InlineData(Pic32FlashCondition.PossiblyHalfFlashed, "incomplete")]
    public async Task A_canceled_update_says_what_is_on_the_device(Pic32FlashCondition condition, string expected)
    {
        using var harness = ConnectedDevice();
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        var coordinator = CreateCoordinator();
        _updates.CancelPic32FlashWith(condition, coordinator.CancelUpload);

        await coordinator.UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Contains(expected, Assert.Single(_host.ErrorMessages), StringComparison.Ordinal);
        Assert.False(_host.HasErrorOccured);
        Assert.Empty(_host.SuccessMessages);
        Assert.Empty(_logger.Errors);
    }

    /// <summary>A cancel before Core sent anything to the device has nothing to tell.</summary>
    [Fact]
    public async Task A_cancel_before_the_device_was_touched_shows_no_dialog()
    {
        using var harness = ConnectedDevice();
        _host.SelectedDevice = harness.Device;
        _host.FirmwareFilePath = FirmwareFile();
        var coordinator = CreateCoordinator();
        _updates.OnPic32Flash = coordinator.CancelUpload;
        _updates.Pic32Failure = new OperationCanceledException();

        await coordinator.UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Empty(_host.ErrorMessages);
        Assert.Empty(_host.SuccessMessages);
    }

    /// <summary>
    /// HttpClient reports its own timeout as an OperationCanceledException. No user canceled, so the
    /// update failed, and the user must be told.
    /// </summary>
    [Fact]
    public async Task A_download_that_times_out_is_a_failure_and_not_a_cancel()
    {
        using var harness = ConnectedDevice();
        _host.SelectedDevice = harness.Device;
        _downloads.OnFirmwareDownload = () => throw new TaskCanceledException("The request timed out.", new TimeoutException());

        await CreateCoordinator().UploadFirmwareAsync().WaitAsync(Timeout);

        Assert.Equal("Firmware update failed. Please try again.", Assert.Single(_host.ErrorMessages));
        Assert.True(_host.HasErrorOccured);
        Assert.Equal(0, _updates.Pic32FlashCount);
    }
    #endregion

    #region Helpers
    /// <summary>
    /// The full success dialog text when the WiFi settings are not known: the version paragraph
    /// (issue #570), an empty line, and the instruction to set the WiFi settings again (issues #564
    /// and #644).
    /// </summary>
    private static string SuccessDialogText(string versionParagraph) =>
        versionParagraph + "\n\n" + FirmwareUpdateMessages.WifiSettingsMayBeErased("Nyquist 1");

    /// <summary>A stand-in PIC32 image: the coordinator checks only that the file exists.</summary>
    private string FirmwareFile()
    {
        Directory.CreateDirectory(_dataDirectory);
        var path = Path.Combine(_dataDirectory, "firmware.hex");
        File.WriteAllText(path, ":00000001FF\n");
        return path;
    }

    /// <summary>
    /// A connected "Nq1". <paramref name="versionBeforeFlash"/> is the version the device reported
    /// at connect: the wrapper's copy (the tile) and Core's copy both hold it, as after a real
    /// connect's hydrate.
    /// </summary>
    private static Harness ConnectedDevice(string versionBeforeFlash = "")
    {
        var transport = new Daqifi.Avalonia.Tests.Device.CapturingTransport();
        var core = new TestCoreDevice("core", transport, NullLogger.Instance);
        core.Connect();
        core.Metadata = core.Metadata with { FirmwareVersion = versionBeforeFlash };
        var device = new SerialStreamingDevice("COM-TEST-570", core) { NetworkRestartWaitEnd = transport.LanApplySent };
        device.Metadata = device.Metadata with { PartNumber = "Nq1" };
        device.DeviceType = Daqifi.Core.Device.DeviceType.Nyquist1;
        device.DeviceVersion = versionBeforeFlash;
        return new Harness(transport, core, device);
    }

    private sealed class Harness(
        Daqifi.Avalonia.Tests.Device.CapturingTransport transport,
        DaqifiStreamingDevice core,
        SerialStreamingDevice device) : IDisposable
    {
        public SerialStreamingDevice Device { get; } = device;

        public DaqifiStreamingDevice Core { get; } = core;

        public void Dispose()
        {
            transport.CloseStream();
            Core.Dispose();
            transport.Dispose();
        }
    }
    #endregion
}
