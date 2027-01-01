using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #857: on firmware 3.9.1, one SD listing over WiFi (REFRESH in Device Storage) makes the
/// board's WiFi refuse TCP connections until its power is cycled. The root cause is in the firmware
/// (daqifi-nyquist-firmware#1380, #881). On such a firmware the pane sends no SD command over WiFi
/// and tells the user to connect by USB. USB, and a newer firmware over WiFi, are unchanged.
///
/// <para>
/// The gate is Core's <c>DeviceFeature.SdFileTransferOverWifi</c> (daqifi-core#1101), the one Core's
/// own SD operations enforce, read through <see cref="IStreamingDevice.SupportsSdOverWifi"/>. The
/// app kept its own version compare before Core 2.1.0, and the two disagreed on 3.9.1.x revisions
/// and 3.9.2 pre-releases: the pane offered a listing that Core then refused.
/// </para>
///
/// <para>
/// Both heads use this view model, so these cases cover the phone and the desktop. The views'
/// bindings are pinned in <c>DeviceLogsMobileViewBindingTests</c> and <c>DeviceLogsViewBindingTests</c>.
/// </para>
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DeviceLogsWifiFirmwareGateTests : IDisposable
{
    /// <summary>The firmware the issue measured the defect on.</summary>
    internal const string AffectedFirmware = "3.9.1";

    /// <summary>A firmware newer than the last affected one.</summary>
    internal const string FixedFirmware = "3.10.1";

    private const string UsbHintGate = nameof(DeviceLogsViewModel.NeedsUsbForSdCard);

    private static readonly SdCardFile Log = new() { FileName = "log_20261205_101500.bin" };

    private readonly List<IStreamingDevice> _registered = [];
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

    #region The predicate
    /// <summary>
    /// The device answers with Core's gate: only a firmware from 3.10.1 on may read the card over
    /// WiFi. A 3.9.1 revision and a 3.10.1 pre-release are refused, as Core's SD operations refuse
    /// them; the app's own compare ("newer than 3.9.1") let both through.
    /// </summary>
    [Theory]
    [InlineData("3.9.1", false)]
    [InlineData("3.9.1rc1", false)]
    [InlineData("3.9.0", false)]
    [InlineData("3.8.0", false)]
    [InlineData("3.9.2", false)]
    [InlineData("3.10.0", false)]
    [InlineData("3.10.1b1", false)]
    [InlineData("3.10.1", true)]
    [InlineData("4.0.0", true)]
    public void The_device_asks_Core_whether_SD_may_run_over_WiFi(string version, bool supported) =>
        Assert.Equal(supported, CoreGatedDevice.On(version).SupportsSdOverWifi);

    /// <summary>A version Core cannot read, and a device with no Core device, count as affected: that is the safe side.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("Unknown")]
    [InlineData("not a version")]
    public void An_unknown_firmware_counts_as_affected(string version) =>
        Assert.False(CoreGatedDevice.On(version).SupportsSdOverWifi);

    [Fact]
    public void A_device_with_no_Core_device_counts_as_affected() =>
        Assert.False(new CoreGatedDevice().SupportsSdOverWifi);
    #endregion

    #region A phone with no USB host (#983)
    /// <summary>
    /// An iPhone cannot connect a device by USB, so its texts must not tell the user to. The
    /// desktop and Android (USB OTG) keep the USB texts. The desktop pane uses its own texts; these
    /// two are the mobile pane's.
    /// </summary>
    [Theory]
    [InlineData(true, DeviceLogsViewModel.NoDeviceUsbHint, DeviceLogsViewModel.NeedsUsbHint)]
    [InlineData(false, DeviceLogsViewModel.NoDeviceWifiOnlyHint, DeviceLogsViewModel.NeedsDesktopAppHint)]
    public void The_pane_texts_offer_USB_only_where_USB_exists(bool canUseUsb, string noDevice, string needsUsb)
    {
        Wifi(AffectedFirmware);
        var vm = OpenPane(canUseUsb: canUseUsb);

        Assert.True(vm.NeedsUsbForSdCard);
        Assert.Equal(noDevice, vm.NoDeviceHint);
        Assert.Equal(needsUsb, vm.NeedsUsbForSdCardHint);
        Assert.Equal(canUseUsb, vm.NoDeviceHint.Contains("USB", StringComparison.Ordinal));
        if (!canUseUsb)
        {
            Assert.Contains("desktop app", vm.NeedsUsbForSdCardHint, StringComparison.Ordinal);
            Assert.DoesNotContain("Connect the device by USB", vm.NeedsUsbForSdCardHint, StringComparison.Ordinal);
        }
    }

    /// <summary>The desktop constructs the pane without setting it: USB is the default.</summary>
    [Fact]
    public void USB_is_available_by_default() => Assert.True(OpenPane().CanUseUsb);

    /// <summary>
    /// The SD failure guidance follows the same flag: an unfinished listing over WiFi offers the
    /// desktop app, not a USB cable on this phone.
    /// </summary>
    [Fact]
    public async Task A_failed_listing_on_a_phone_with_no_USB_names_the_desktop_app()
    {
        var device = Wifi(FixedFirmware);
        var vm = OpenPane(canUseUsb: false);
        device.SdListingRefusal = new SdCardListIncompleteException([]);

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.True(vm.HasSdCardError);
        Assert.Equal(SdCardFailureClassifier.LIST_INCOMPLETE_NO_USB_GUIDANCE, vm.SdCardErrorGuidance);
    }
    #endregion

    #region WiFi on an affected firmware
    /// <summary>
    /// The issue's repro: WiFi, firmware 3.9.1. REFRESH cannot run, a direct call sends nothing,
    /// IMPORT ALL is disabled, the pane says to connect by USB, and nothing claims SD access.
    /// An unknown version gets the same.
    /// </summary>
    [Theory]
    [InlineData(AffectedFirmware)]
    [InlineData("3.8.0")]
    [InlineData("")]
    public async Task WiFi_on_an_affected_firmware_sends_no_listing_and_asks_for_USB(string version)
    {
        var device = Wifi(version);
        var vm = OpenPane();

        Assert.Same(device, vm.SelectedDevice);
        Assert.False(vm.CanAccessSdCard);
        Assert.False(vm.RefreshFilesCommand.CanExecute(null));

        await vm.RefreshFilesAsync();
        Assert.Equal(0, device.SdCardListings);

        Assert.True(vm.NeedsUsbForSdCard);
        Assert.False(vm.HasWifiRefreshPrompt);
        Assert.False(vm.HasFiles);
        Assert.Equal("WiFi connected", vm.ConnectionTypeMessage);
        Assert.Equal(string.Empty, vm.SdCardStatusLine);
        Assert.Equal(string.Empty, vm.SdCardStatusCaption);
    }

    /// <summary>
    /// IMPORT and IMPORT ALL download over the same link, so they send nothing either, even with rows
    /// in the list.
    /// </summary>
    [Fact]
    public async Task WiFi_on_an_affected_firmware_imports_nothing()
    {
        Wifi(AffectedFirmware);
        var importer = new CountingImporter();
        var vm = OpenPane(importer);
        vm.DeviceFiles.Add(Log);
        vm.SdCardState = SdCardState.Ok;

        await vm.ImportFileCommand.ExecuteAsync(Log);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        Assert.Equal(0, importer.Imports);
    }

    /// <summary>
    /// The error card's guidance says "Refresh to try again". It shows only while REFRESH can run:
    /// the card follows the same gate, so on an affected firmware it cannot show at all.
    /// </summary>
    [Fact]
    public async Task The_error_card_shows_only_when_refresh_can_run()
    {
        var device = Wifi(FixedFirmware);
        var vm = OpenPane();
        device.SdListingRefusal = new SdCardListIncompleteException([]);
        await vm.RefreshFilesCommand.ExecuteAsync(null);
        Assert.True(vm.HasSdCardError);
        Assert.Equal(SdCardFailureClassifier.LIST_INCOMPLETE_GUIDANCE, vm.SdCardErrorGuidance);
        Assert.True(vm.RefreshFilesCommand.CanExecute(null));

        SetFirmware(device, AffectedFirmware);

        Assert.False(vm.HasSdCardError);
        Assert.False(vm.RefreshFilesCommand.CanExecute(null));
        vm.SdCardState = SdCardState.Error;
        Assert.False(vm.HasSdCardError);
    }
    #endregion

    #region What does not change
    /// <summary>A newer firmware over WiFi keeps the #815 behaviour: a prompt, and REFRESH lists.</summary>
    [Fact]
    public async Task WiFi_on_a_newer_firmware_can_refresh()
    {
        var device = Wifi(FixedFirmware);
        var vm = OpenPane();

        Assert.True(vm.CanAccessSdCard);
        Assert.False(vm.NeedsUsbForSdCard);
        Assert.True(vm.HasWifiRefreshPrompt);
        Assert.Equal("WiFi connected", vm.ConnectionTypeMessage);
        Assert.True(vm.RefreshFilesCommand.CanExecute(null));

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.Equal(1, device.SdCardListings);
        Assert.Same(Log, Assert.Single(vm.DeviceFiles));
        Assert.True(vm.HasFiles);
    }

    /// <summary>USB is unchanged on the affected firmware: it lists the card on its own.</summary>
    [Fact]
    public async Task USB_on_the_affected_firmware_still_lists_the_card()
    {
        var device = new RecordingStreamingDevice("UUUU0857", ConnectionType.Usb)
        {
            DeviceVersion = AffectedFirmware,
            SdCardFiles = [Log],
        };
        Register(device);
        var vm = OpenPane();

        Assert.NotNull(vm.InitialRefreshTask);
        await vm.InitialRefreshTask!;

        Assert.True(device.SdCardListings >= 1);
        Assert.True(vm.CanAccessSdCard);
        Assert.False(vm.NeedsUsbForSdCard);
        Assert.True(vm.RefreshFilesCommand.CanExecute(null));
        Assert.Same(Log, Assert.Single(vm.DeviceFiles));
        Assert.Equal("USB connected", vm.ConnectionTypeMessage);
    }
    #endregion

    #region The version can arrive after the connect
    /// <summary>
    /// The pane may see the device before its firmware version. It counts as affected until then,
    /// and the version arriving opens the gate and tells the view.
    /// </summary>
    [Fact]
    public void A_version_that_arrives_later_opens_the_gate()
    {
        var device = Wifi(string.Empty);
        var vm = OpenPane();
        Assert.True(vm.NeedsUsbForSdCard);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        var canExecuteChanged = 0;
        vm.RefreshFilesCommand.CanExecuteChanged += (_, _) => canExecuteChanged++;

        SetFirmware(device, FixedFirmware);

        Assert.False(vm.NeedsUsbForSdCard);
        Assert.True(vm.HasWifiRefreshPrompt);
        Assert.True(vm.RefreshFilesCommand.CanExecute(null));
        Assert.Contains(UsbHintGate, raised);
        Assert.Contains(nameof(DeviceLogsViewModel.CanAccessSdCard), raised);
        Assert.True(canExecuteChanged > 0);
        Assert.Equal(0, device.SdCardListings);
    }
    #endregion

    #region Helpers
    /// <summary>
    /// A WiFi device on <paramref name="firmware"/>. It answers the gate as Core does for the
    /// versions these cases use (see the predicate region): only <see cref="FixedFirmware"/> passes.
    /// </summary>
    private RecordingStreamingDevice Wifi(string firmware)
    {
        var device = new RecordingStreamingDevice("WWWW0857", ConnectionType.Wifi)
        {
            DeviceVersion = firmware,
            SupportsSdOverWifi = firmware == FixedFirmware,
            SdCardFiles = [Log],
        };
        Register(device);
        return device;
    }

    private static void SetFirmware(RecordingStreamingDevice device, string firmware)
    {
        device.DeviceVersion = firmware;
        device.SupportsSdOverWifi = firmware == FixedFirmware;
        device.Announce(nameof(IStreamingDevice.DeviceVersion));
    }

    /// <summary>An app device over a Core device whose status states a firmware version.</summary>
    private sealed class CoreGatedDevice : AbstractStreamingDevice
    {
        public override ConnectionType ConnectionType => ConnectionType.Wifi;

        /// <summary>A Nyquist 1, which has an SD card and WiFi, reporting <paramref name="firmware"/>.</summary>
        public static CoreGatedDevice On(string firmware)
        {
            var core = new TestCoreDevice("core");
            core.Metadata = core.Metadata.WithStatusForTest(new DaqifiOutMessage { DevicePn = "Nq1", DeviceFwRev = firmware });
            var device = new CoreGatedDevice();
            device.CoreDevice = core;
            return device;
        }

        protected override void SendMessage(Daqifi.Core.Communication.Messages.IOutboundMessage<string> message) =>
            throw new NotSupportedException();
    }

    private DeviceLogsViewModel OpenPane(ISdCardSessionImporter? importer = null, bool canUseUsb = true)
    {
        // Run marshalled work inline on the calling thread.
        var vm = new DeviceLogsViewModel(new RecordingAppLogger(), importer) { CanUseUsb = canUseUsb };
        _panes.Add(vm);
        vm.SetViewVisible(true);
        return vm;
    }

    private void Register(IStreamingDevice device)
    {
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
    }

    /// <summary>Counts the downloads it was asked for; none may come on an affected firmware.</summary>
    private sealed class CountingImporter : ISdCardSessionImporter
    {
        internal int Imports { get; private set; }

        public Task<SdCardImportResult> ImportFromDeviceAsync(
            IStreamingDevice device,
            string fileName,
            IProgress<ImportProgress>? progress = null,
            CancellationToken ct = default, IReadOnlyList<string>? laterParts = null)
        {
            Imports++;
            return Task.FromException<SdCardImportResult>(new InvalidOperationException("No download was expected."));
        }
    }
    #endregion
}
