using System.Collections.ObjectModel;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using DesktopStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.Device.Firmware;

/// <summary>
/// Pins the two halves of issue #241: that a running firmware upload can be cancelled from the UI,
/// and that the status line describing it is actually rendered.
///
/// <para>
/// Both commands (<c>DaqifiViewModel.CancelFirmwareUploadCommand</c> and
/// <c>FirmwareDialogViewModel.CancelUploadFirmwareCommand</c>) were implemented, correct and bound by
/// no view; <c>FirmwareUpdateStatusText</c> was assigned 18 times and read zero times. Nothing in C#
/// could detect either, because both are absences in XAML — and Avalonia bindings here are resolved
/// by reflection, so a missing or misspelled one fails silently at runtime while the build stays
/// green. The XAML facts below are therefore deliberately textual: they assert the binding exists in
/// the view AND that the member it names exists on the view model, which is the pair a reflection
/// binding needs and the pair nothing else in the build checks. (The bootloader dialog has since
/// moved to compiled bindings, issue #327, so for that view only the first half is still asserted.)
/// </para>
///
/// <para>
/// The status line is rendered only while <c>IsFirmwareUploading</c> is true, which makes it
/// unambiguously "what the running flash is doing" and means it can never be left displaying a
/// finished run's last message. The coordinator facts pin the invariant that design depends on:
/// no status write reaches a hidden line. Four writes did not satisfy it — one was fixed by opening
/// the run earlier, one moved out of <c>DaqifiViewModel</c> into the coordinator, and two could never
/// satisfy it from where they stood and were deleted (see <c>DaqifiViewModel</c>).
///
/// <para>
/// The invariant is deliberately stated as "reaches a hidden line" rather than "happens inside a
/// run", because the two are not the same for the one write a run does not make:
/// <see cref="FirmwareUpdateCoordinator.CancelUpload"/> gates on the cancellation source, not on the
/// flag, and must keep doing so (issue #234). Its announcement is separately gated on the flag, and
/// <c>A_cancel_arriving_after_the_flag_is_down_writes_nothing</c> forces the window where those two
/// conditions disagree.
/// </para>
/// </para>
///
/// <para>
/// The fakes here are intentionally separate from the ones in
/// <see cref="FirmwareUpdateCancellationTests"/>: those park on the token they are handed so a test
/// can observe which token a flash is running on, while these record the status writes and the flag
/// state at each one. Merging them would mean a double that both parks and records, configured per
/// test — more indirection than either file saves.
/// </para>
/// </summary>
public class FirmwareUploadAffordanceTests : IDisposable
{
    private readonly RecordingHost _host = new();
    private readonly NoPackageDownloadService _downloads = new();
    private readonly StubUpdateService _updates = new();
    private readonly RecordingAppLogger _logger = new();
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "daqifi-firmware-affordance-tests", Guid.NewGuid().ToString("N"));

    /// <summary>
    /// <c>canFlashWifiModule: true</c> because the status-line facts below describe a WiFi flash that
    /// <em>runs</em>. The platform gate added for issue #330 skips the WiFi step where Microchip's
    /// Windows-only WINC tool cannot launch, which off Windows would leave those writes unmade. The
    /// gate itself is covered in <c>WifiFlashPlatformGateTests</c>.
    /// </summary>
    private FirmwareUpdateCoordinator CreateCoordinator() =>
        new(_host,
            _updates,
            _downloads,
            NullLogger<FirmwareUpdateService>.Instance,
            _logger,
            _dataDirectory,
            wifiUpdateModeSettleDelay: TimeSpan.Zero,
            canFlashWifiModule: true);

    public void Dispose()
    {
        if (Directory.Exists(_dataDirectory))
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    #region The status line is only ever written while it is on screen
    /// <summary>
    /// The combined update's first message — the one that tells the user the click registered — must
    /// land after the run has opened, or it is written to a hidden control and lost.
    /// </summary>
    [Fact]
    public async Task The_combined_update_announces_itself_while_the_status_line_is_visible()
    {
        var coordinator = CreateCoordinator();
        _host.SelectedDevice = UsbDevice();

        // Ends at the "device is not connected" guard, which is the cheapest exit from the combined
        // path that still runs the whole preamble. Nothing here touches a serial port.
        await coordinator.UploadFirmwareAsync();

        Assert.Equal("Preparing firmware update...", _host.Writes[0].Text);
        Assert.All(_host.Writes, write => Assert.True(write.WasUploading, $"'{write.Text}' was written while the status line was hidden."));
    }

    /// <summary>
    /// Issue #816: the "not connected" guard asks for the board by the label the Devices tile shows,
    /// not by the part number ("Nq1") its <c>Name</c> holds.
    /// </summary>
    [Fact]
    public async Task The_not_connected_notice_names_the_device_by_its_label()
    {
        var coordinator = CreateCoordinator();
        // A Core device that is there but not connected: the state the guard is for.
        using var core = new Daqifi.Avalonia.Tests.Device.TestCoreDevice("core");
        _host.SelectedDevice = new SerialStreamingDevice("COM-TEST-816", core)
        {
            Name = "Nq1",
            DeviceSerialNo = "9090539562006014104",
            DeviceType = Daqifi.Core.Device.DeviceType.Nyquist1
        };

        await coordinator.UploadFirmwareAsync();

        Assert.Equal(
            "Please connect device Nyquist 1 E898 before attempting firmware update.",
            Assert.Single(_host.Notifications).Message);
    }

    /// <summary>
    /// The same guarantee for the WiFi-only path, whose "Preparing..." message used to be written by
    /// the view model — before the coordinator had opened the run, so never on screen.
    /// </summary>
    [Fact]
    public async Task The_wifi_only_update_announces_itself_while_the_status_line_is_visible()
    {
        var coordinator = CreateCoordinator();

        // "No package found" is the cheapest clean exit from the WiFi flash that never touches serial.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => coordinator.UpdateWifiModuleOnlyAsync(WincDevice()));

        Assert.Equal("Preparing WiFi firmware update...", _host.Writes[0].Text);
        Assert.All(_host.Writes, write => Assert.True(write.WasUploading, $"'{write.Text}' was written while the status line was hidden."));
    }

    /// <summary>
    /// Opening the run before the first status write puts the uploading flag up before anything that
    /// can throw. Everything after <c>BeginUpload</c> must therefore sit inside the try: a throw
    /// between the two would leave the flag raised with no finally to lower it, and the pane stuck
    /// "uploading" behind a Cancel button with nothing left to cancel.
    /// </summary>
    [Fact]
    public async Task A_throw_from_the_first_status_write_still_ends_the_run()
    {
        var coordinator = CreateCoordinator();
        _host.SelectedDevice = UsbDevice();
        _host.ThrowOnStatusWrite = true;

        await coordinator.UploadFirmwareAsync();

        Assert.False(_host.IsFirmwareUploading);
    }

    /// <summary>
    /// The one write that is not made by a run itself is <see cref="FirmwareUpdateCoordinator.CancelUpload"/>'s,
    /// and it gates on the cancellation source rather than on the flag (issue #234: a flag with no
    /// source must not announce a cancellation it cannot deliver). The two conditions coincide on the
    /// UI thread, where the source is documented to be written — but not in the window this test
    /// forces open, where a Cancel has already read a live source and the run's completion has since
    /// lowered the flag. The announcement must be suppressed there; the cancel itself must not be.
    /// </summary>
    [Fact]
    public async Task A_cancel_arriving_after_the_flag_is_down_writes_nothing()
    {
        var coordinator = CreateCoordinator();

        // Runs inside the flash, so the coordinator's source is live while the flag is forced down.
        _downloads.OnWifiDownload = () =>
        {
            _host.IsFirmwareUploading = false;
            coordinator.CancelUpload();
        };

        // Which exception ends the run is not this test's subject — the download reports no package
        // and the token is now cancelled, and either is a clean end.
        var thrown = await Record.ExceptionAsync(() => coordinator.UpdateWifiModuleOnlyAsync(WincDevice()));

        Assert.NotNull(thrown);
        Assert.DoesNotContain(_host.Writes, write => write.Text == "Canceling firmware update...");
        Assert.All(_host.Writes, write => Assert.True(write.WasUploading, $"'{write.Text}' was written while the status line was hidden."));
    }

    /// <summary>
    /// The status line now has exactly one writer — the coordinator, through the host seam. The view
    /// model's own three writes all ran outside a run and could never have been displayed.
    /// </summary>
    [Fact]
    public void The_shell_view_model_no_longer_writes_the_status_line_itself()
    {
        var source = BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/ViewModels/DaqifiViewModel.cs");

        Assert.DoesNotContain("FirmwareUpdateStatusText =", source, StringComparison.Ordinal);
    }
    #endregion

    #region The cancel control and the status line exist in the views
    /// <summary>
    /// The bootloader dialog raises a modal scrim over every control it has, including its own Cancel
    /// button, so before this binding existed a stalled flash could only be escaped by killing the
    /// app. This is the only binding of the command.
    ///
    /// <para>
    /// Only the markup half is asserted. <c>FirmwareDialog.axaml</c> now compiles its bindings
    /// (issue #327), so a renamed or deleted command is an <c>AVLN2000</c> and an
    /// <c>AssertExposes</c> here could no longer fail — an assertion the build will not let fail reads
    /// as coverage and is none. The binding's existence is still worth pinning: deleting it compiles.
    /// </para>
    /// </summary>
    [Fact]
    public void The_bootloader_dialog_binds_its_cancel_command() =>
        BindingFacts.AssertBinds(
            "Daqifi.Avalonia/Daqifi.Desktop/View/FirmwareDialog.axaml",
            "{Binding CancelUploadFirmwareCommand}");

    /// <summary>
    /// The device pane drives both the combined update and the WiFi-only flash, and both write the
    /// same status line and raise the same uploading flag — so one cancel and one status line serve
    /// both.
    /// </summary>
    [Fact]
    public void The_device_pane_binds_cancel_and_the_status_line()
    {
        const string viewPath = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/DevicesPanePrototype.axaml";
        BindingFacts.AssertBinds(viewPath, "{Binding Shell.CancelFirmwareUploadCommand}");
        BindingFacts.AssertBinds(viewPath, "{Binding Shell.FirmwareUpdateStatusText}");

        // Both are gated on the uploading flag, which is what keeps a finished run's last message off
        // the screen and the cancel button out of an idle pane.
        BindingFacts.AssertBinds(viewPath, "IsVisible=\"{Binding Shell.IsFirmwareUploading}\"");

        BindingFacts.AssertExposes(typeof(DaqifiViewModel), "CancelFirmwareUploadCommand");
        BindingFacts.AssertExposes(typeof(DaqifiViewModel), "FirmwareUpdateStatusText");
        BindingFacts.AssertExposes(typeof(DaqifiViewModel), "IsFirmwareUploading");
    }
    #endregion

    #region Helpers
    /// <summary>A USB device whose Core side is not connected, so the combined path stops at its guard.</summary>
    private static SerialStreamingDevice UsbDevice() => new("COM-TEST-241");

    /// <summary>A USB device that reports a separately-flashable WINC module, so the WiFi flash is attempted.</summary>
    private static SerialStreamingDevice WincDevice()
    {
        var device = new SerialStreamingDevice("COM-TEST-241-WINC");
        device.Metadata = device.Metadata with { Capabilities = device.Metadata.Capabilities with { HasWincWifiModule = true } };
        return device;
    }

    #endregion

    #region Fakes
    /// <summary>
    /// Host seam that records every status write together with whether the run was open at the time —
    /// which is exactly the condition the views gate the status line on.
    /// <c>FirmwareUpdateStatusText</c> is set-only on the interface, so this adds the recording.
    /// </summary>
    private sealed class RecordingHost : IFirmwareUpdateHost
    {
        public List<(string Text, bool WasUploading)> Writes { get; } = [];

        /// <summary>
        /// Makes the bound setter throw, standing in for a binding handler that faults. Nothing here
        /// simulates Avalonia; it only needs to be a throw from the first statement of a run.
        /// </summary>
        public bool ThrowOnStatusWrite { get; set; }

        public DesktopStreamingDevice? SelectedDevice { get; set; }

        public IReadOnlyList<DesktopStreamingDevice> ConnectedDevices { get; } = [];

        public string FirmwareFilePath { get; set; } = string.Empty;

        public bool SelectedDeviceSupportsFirmwareUpdate { get; set; }

        public bool IsFirmwareUploading { get; set; }

        public bool IsUploadComplete { get; set; }

        public bool HasErrorOccured { get; set; }

        public int UploadFirmwareProgress { get; set; }

        public int UploadWiFiProgress { get; set; }

        public string FirmwareUpdateStatusText
        {
            set
            {
                Writes.Add((value, IsFirmwareUploading));
                if (ThrowOnStatusWrite)
                {
                    throw new InvalidOperationException("bound status setter faulted");
                }
            }
        }

        public ObservableCollection<Notifications> Notifications { get; } = [];

        public DesktopStreamingDevice? DeviceBeingUpdated { get; set; }

        public void RefreshNotificationCount() { }

        public void ShowFirmwareError(string message) { }

        public void ShowFirmwareUpdateSucceeded(string message) { }

        /// <summary>Confirms at once: these facts are about the run, not the prompt in front of it (issue #564).</summary>
        public Task<bool> ConfirmFirmwareUpdateAsync(string title, string message, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task QuiesceWifiFirmwareProbeAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    /// <summary>Download service that reports no publishable package, the cheapest clean exit from a flash.</summary>
    private sealed class NoPackageDownloadService : IFirmwareDownloadService
    {
        /// <summary>
        /// Runs mid-flash, when the coordinator's cancellation source is live. The seam a test uses to
        /// reach a state the run's own callers cannot construct from outside.
        /// </summary>
        public Action? OnWifiDownload { get; set; }

        public Task<WifiFirmwareDownloadResult?> DownloadWifiFirmwareAsync(
            string destinationDirectory,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            OnWifiDownload?.Invoke();
            return Task.FromResult<WifiFirmwareDownloadResult?>(null);
        }

        public Task<string?> DownloadLatestFirmwareAsync(
            string destinationDirectory,
            bool includePreRelease = false,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task<string?> DownloadFirmwareByTagAsync(
            string tagName,
            string destinationDirectory,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        /// <summary>
        /// A release to name in the prompt. The coordinator resolves one before it confirms an
        /// auto-update (issue #564), and stops with no release; the package itself is still "none".
        /// </summary>
        public Task<FirmwareReleaseInfo?> GetLatestReleaseAsync(
            bool includePreRelease = false,
            CancellationToken cancellationToken = default) => Task.FromResult<FirmwareReleaseInfo?>(
                new FirmwareReleaseInfo { Version = default, TagName = "v0.0.0-test", IsPreRelease = false });

        public Task<FirmwareReleaseInfo?> GetLatestWifiReleaseAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<FirmwareReleaseInfo?>(null);

        public Task<FirmwareUpdateCheckResult> CheckForUpdateAsync(
            string deviceVersionString,
            bool includePreRelease = false,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void InvalidateCache() { }
    }

    /// <summary>PIC32 update service that is never reached by these tests.</summary>
    private sealed class StubUpdateService : IFirmwareUpdateService
    {
        public FirmwareUpdateState CurrentState => FirmwareUpdateState.Idle;

#pragma warning disable CS0067 // Part of the interface; nothing in these tests raises it.
        public event EventHandler<FirmwareUpdateStateChangedEventArgs>? StateChanged;
#pragma warning restore CS0067

        public Task UpdateFirmwareAsync(
            Daqifi.Core.Device.IStreamingDevice device,
            string hexFilePath,
            FirmwareUpdateTarget? target = null,
            IProgress<FirmwareUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateWifiModuleAsync(
            Daqifi.Core.Device.IStreamingDevice device,
            string firmwarePath,
            WifiUpdateOptions? options = null,
            IProgress<FirmwareUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<WifiFirmwareStatus> CheckWifiFirmwareStatusAsync(
            Daqifi.Core.Device.IStreamingDevice device,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    #endregion
}
