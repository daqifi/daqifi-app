using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Helpers;
using System.ComponentModel;
using System.Reflection;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;
using DeviceType = Daqifi.Core.Device.DeviceType;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #628: the phone had no control for the logging mode, the full device information, the
/// network settings or REBOOT. The Device sheet, opened from the connected device bar, now has
/// them. These tests drive the real shell and sheet against the app's device wrapper over a real
/// Core device and a transport that accepts writes and never answers. The device half of an SD log
/// start is replaced through <see cref="MobileShellViewModel.RunDeviceStart"/>, because a real start
/// waits for the device to answer.
/// </summary>
/// <remarks>
/// In the <c>ConnectionManager</c> singleton collection because the shell's adopt step registers
/// the device with <c>ConnectionManager.Instance</c>.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileDeviceSheetTests : IDisposable
{
    private const int AnalogPorts = 4;
    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(10);
    /// <summary>A Nyquist 1 serial whose display form ends in E898 (as in DeviceLabelsTests).</summary>
    private const string Serial = "9090539562006014104";

    private readonly IMobileUsbConnector? _usbConnectorBefore = MobileUsbConnector.Current;
    private readonly CapturingTransport _transport = new();
    private readonly CoreStreamingDevice _core;
    private readonly ShellTestDevice _device;
    private readonly MobileShellViewModel _shell = new() { ChannelSets = new() };
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "mobile-device-sheet-" + Guid.NewGuid().ToString("N"));

    public MobileDeviceSheetTests()
    {
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = AnalogPorts,
            AnalogInRes = 65535
        });

        _device = new ShellTestDevice("DAQiFi-TEST");
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);
        _device.IpAddress = "192.168.4.1";
        _device.DeviceVersion = "3.9.1";
        _device.DeviceSerialNo = Serial;
        _device.DeviceType = DeviceType.Nyquist1;

        _shell.PostToUiThread = action => action();
        _shell.StreamingFrequencyMemory = new DaqifiSettings(Path.Combine(_directory, "DAQifiConfiguration.xml"));
    }

    public void Dispose()
    {
        MobileUsbConnector.Current = _usbConnectorBefore;
        _shell.Dispose();
        // A log to the device puts the shared manager in the SD card mode, and its end does not change
        // that. This class starts no app host, so there is a manager only when an earlier class did.
        if (Daqifi.Desktop.App.ServiceProvider is not null)
        {
            Daqifi.Desktop.Logger.LoggingManager.Instance.CurrentMode = Daqifi.Desktop.Models.LoggingMode.Stream;
        }
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private MobileDeviceSheetViewModel OpenSheet(ConnectionType connection = ConnectionType.Wifi)
    {
        _device.Connection = connection;
        _device.AdoptInto(_shell);
        Assert.True(_shell.IsConnected);
        _shell.OpenDeviceSheetCommand.Execute(null);
        return Assert.IsType<MobileDeviceSheetViewModel>(_shell.DeviceSheet);
    }

    /// <summary>The device half of an SD log start, as the device would report a start it took.</summary>
    private void DeviceTakesTheLogStart() =>
        _shell.RunDeviceStart = _ =>
        {
            SetLoggingToSdCard(true);
            return Task.FromResult<Exception?>(null);
        };

    private void SetLoggingToSdCard(bool value) =>
        typeof(AbstractStreamingDevice)
            .GetProperty(nameof(AbstractStreamingDevice.IsLoggingToSdCard))!
            .GetSetMethod(nonPublic: true)!
            .Invoke(_device, [value]);

    [Fact]
    public void The_sheet_opens_only_for_a_connected_device_and_a_disconnect_closes_it()
    {
        Assert.False(_shell.OpenDeviceSheetCommand.CanExecute(null));

        var sheet = OpenSheet();
        Assert.True(_shell.IsDeviceSheetOpen);
        Assert.Same(_device, sheet.Device);

        _shell.DisconnectCommand.Execute(null);

        Assert.False(_shell.IsDeviceSheetOpen);
        Assert.Null(_shell.DeviceSheet);
    }

    [Fact]
    public void The_close_button_and_the_back_gesture_close_the_sheet()
    {
        var sheet = OpenSheet();
        sheet.CloseCommand.Execute(null);
        Assert.False(_shell.IsDeviceSheetOpen);

        Assert.False(_shell.CloseDeviceSheet());
        _shell.OpenDeviceSheetCommand.Execute(null);
        Assert.True(_shell.CloseDeviceSheet());
        Assert.False(_shell.IsDeviceSheetOpen);
    }

    /// <summary>Item 2: the information the status line never showed — type, WiFi module, identifier.</summary>
    [Fact]
    public void The_sheet_shows_the_device_information()
    {
        var sheet = OpenSheet();

        Assert.Equal("Nyquist 1", sheet.Tile.DeviceTypeDisplay);
        Assert.Equal(Serial, sheet.Tile.SerialNumber);
        Assert.EndsWith("E898", DeviceSerials.ToDisplay(sheet.Tile.SerialNumber), StringComparison.Ordinal);
        Assert.Equal("3.9.1", sheet.Tile.Version);
        Assert.Equal("WIFI", sheet.Tile.ConnectionLabel);
        Assert.Equal(_device.DisplayIdentifier, sheet.Tile.Identifier);
    }

    /// <summary>
    /// #1034: the phone does not read the WiFi module version, so the row said "Not read" on every
    /// connection. The row now shows only when a version is known, and follows the device.
    /// </summary>
    [Fact]
    public void The_WiFi_module_row_shows_only_a_known_version()
    {
        _device.Metadata = _device.Metadata with
        {
            Capabilities = _device.Metadata.Capabilities with { HasWincWifiModule = true }
        };
        var sheet = OpenSheet();
        var raised = new List<string?>();
        sheet.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Assert.False(sheet.ShowsWifiModule);
        Assert.Null(sheet.WifiModuleVersionText);

        _device.WifiFirmwareVersion = "19.7.7";
        Assert.True(sheet.ShowsWifiModule);
        Assert.Equal("19.7.7", sheet.WifiModuleVersionText);
        Assert.Contains(nameof(MobileDeviceSheetViewModel.ShowsWifiModule), raised);

        _device.WifiFirmwareVersion = "Unknown";
        Assert.False(sheet.ShowsWifiModule);
        Assert.Null(sheet.WifiModuleVersionText);

        // A board with no WINC module (an ESP32 board) shows no row, whatever the version says.
        _device.WifiFirmwareVersion = "19.7.7";
        _device.Metadata = _device.Metadata with
        {
            Capabilities = _device.Metadata.Capabilities with { HasWincWifiModule = false }
        };
        Assert.False(sheet.ShowsWifiModule);
    }

    /// <summary>Item 1 on WiFi: the device refuses Log to Device there, so the phone does not offer it.</summary>
    [Fact]
    public void Log_to_device_is_not_offered_over_WiFi()
    {
        var sheet = OpenSheet(ConnectionType.Wifi);

        Assert.False(sheet.CanLogToDevice);
        Assert.False(sheet.SelectLogToDeviceCommand.CanExecute(null));
        Assert.True(sheet.SelectStreamToAppCommand.CanExecute(null));

        // A caller that does not ask CanExecute gets the device's refusal, and the mode stays.
        Assert.NotNull(_shell.SetLoggingMode(logToDevice: true));
        Assert.False(_shell.IsLogToDeviceMode);
        Assert.Equal(DeviceMode.StreamToApp, _device.Mode);
    }

    /// <summary>
    /// #983: the text under a disabled LOG TO DEVICE said that it needs a USB connection. An iPhone
    /// has no USB connection to a device, so there the text names the desktop app. A phone with
    /// USB OTG (Android) keeps the USB text. The text follows a connector registered later.
    /// </summary>
    [Fact]
    public void The_log_to_device_text_offers_USB_only_where_USB_exists()
    {
        MobileUsbConnector.Current = null;
        var sheet = OpenSheet(ConnectionType.Wifi);
        var notified = new List<string?>();
        sheet.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        Assert.Equal(MobileDeviceSheetViewModel.LogToDeviceDesktopOnlyText, sheet.LogToDeviceUnavailableText);
        Assert.Contains("desktop app", sheet.LogToDeviceUnavailableText, StringComparison.Ordinal);
        Assert.DoesNotContain("needs a USB connection", sheet.LogToDeviceUnavailableText, StringComparison.Ordinal);

        MobileUsbConnector.Current = new StubUsbConnector();

        Assert.Contains(nameof(MobileDeviceSheetViewModel.LogToDeviceUnavailableText), notified);
        Assert.Equal(MobileDeviceSheetViewModel.LogToDeviceNeedsUsbText, sheet.LogToDeviceUnavailableText);
    }

    /// <summary>The sheet scrolls to the refusal when its text changes, so a second tap must change it.</summary>
    [Fact]
    public void A_logging_mode_that_is_refused_again_shows_the_reason_again()
    {
        var sheet = OpenSheet();
        sheet.SelectLogToDeviceCommand.Execute(null);
        var reason = sheet.LoggingModeError;
        Assert.NotNull(reason);
        var shown = new List<string?>();
        sheet.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(sheet.LoggingModeError)) { shown.Add(sheet.LoggingModeError); }
        };

        sheet.SelectLogToDeviceCommand.Execute(null);

        Assert.Equal([null, reason], shown);
    }

    [Fact]
    public void Log_to_device_over_USB_switches_the_device_and_the_start_button()
    {
        var sheet = OpenSheet(ConnectionType.Usb);
        Assert.True(sheet.CanLogToDevice);
        Assert.Equal("Start streaming", _shell.StreamButtonText);

        sheet.SelectLogToDeviceCommand.Execute(null);

        Assert.Null(sheet.LoggingModeError);
        Assert.Equal(DeviceMode.LogToDevice, _device.Mode);
        Assert.True(sheet.IsLogToDeviceMode);
        Assert.True(_shell.IsLogToDeviceMode);
        Assert.Equal("Start logging to device", _shell.StreamButtonText);
        Assert.True(_shell.ShowRecordStyle);

        sheet.SelectStreamToAppCommand.Execute(null);

        Assert.Equal(DeviceMode.StreamToApp, _device.Mode);
        Assert.False(sheet.IsLogToDeviceMode);
        Assert.Equal("Start streaming", _shell.StreamButtonText);
    }

    [Fact]
    public void Start_in_log_to_device_mode_starts_the_SD_log_and_not_a_stream()
    {
        var sheet = OpenSheet(ConnectionType.Usb);
        sheet.SelectLogToDeviceCommand.Execute(null);
        DeviceTakesTheLogStart();

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsLoggingToDevice, _shell.Status);
        Assert.False(_shell.IsStreaming);
        Assert.Empty(_shell.Series);
        Assert.False(_shell.ShowChannelSelector);
        Assert.Equal("Stop logging to device", _shell.StreamButtonText);
        Assert.Equal(MobileShellViewModel.LoggingToDeviceDetail, _shell.PlotPlaceholderDetail);
        Assert.Contains("Logged Data, DAQiFi SD CARD", _shell.PlotPlaceholderDetail, StringComparison.Ordinal);
        Assert.Contains("SD card", _shell.Status, StringComparison.Ordinal);
        Assert.False(_transport.WaitForSentText("SYSTem:StartStreamData", TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public void A_refused_log_start_says_why_and_leaves_the_shell_idle()
    {
        var sheet = OpenSheet(ConnectionType.Usb);
        sheet.SelectLogToDeviceCommand.Execute(null);
        _shell.RunDeviceStart = _ => Task.FromResult<Exception?>(new Daqifi.Core.Device.SdCard.SdCardNotPresentException(["No SD Card Detected"], ""));

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsLoggingToDevice);
        Assert.False(_shell.IsStartingStream);
        Assert.Equal(
            "Logging to the device did not start. No SD card is installed in the device. Insert a card and try again.",
            _shell.Status);
        Assert.Equal("Start logging to device", _shell.StreamButtonText);
    }

    /// <summary>A second start of the log can take 10 s more, and nothing else tells why (#1641).</summary>
    [Fact]
    public async Task The_second_start_of_a_log_after_standby_is_shown_in_the_status()
    {
        var sheet = OpenSheet(ConnectionType.Usb);
        sheet.SelectLogToDeviceCommand.Execute(null);
        var start = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _shell.RunDeviceStart = _ => start.Task;
        _shell.StreamToggleCommand.Execute(null);

        _device.IsRetryingSdCardLog = true;

        await Eventually.True(() => _shell.Status.Contains("trying once more", StringComparison.Ordinal), saw: () => _shell.Status);

        start.SetResult(new InvalidOperationException());
        await Eventually.True(() => _shell.Status.StartsWith("Logging to the device did not start.", StringComparison.Ordinal), saw: () => _shell.Status);
    }

    /// <summary>
    /// Review of PR #1646: the disconnect waits for the start in progress, so the connection is still up
    /// when the board refuses. The app then started a log on a board that the user had left.
    /// </summary>
    [Fact]
    public async Task A_disconnect_during_the_first_start_of_a_log_prevents_the_second()
    {
        // The disconnect releases the channels, and that asks the LoggingManager.
        Daqifi.Desktop.App.InitializeMobile();
        using var device = new CoreBackedBenchDevice(analogInputs: 1, usb: true, answersErrorQueue: true);
        device.AddChannel(device.AddAnalogInput(0, "AI0"));
        device.SwitchMode(DeviceMode.LogToDevice);
        device.StandbyAnswers = 2;
        device.RefusedStarts = 1;
        using var startSent = new ManualResetEventSlim(false);
        using var goOn = new ManualResetEventSlim(false);
        device.AfterSend = command =>
        {
            if (!IsStart(command)) { return; }
            startSent.Set();
            goOn.Wait(ReleaseTimeout);
        };
        ShellTestDevice.AdoptInto(_shell, device);
        _shell.RunDeviceStart = work => Task.Run(work);
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(startSent.Wait(ReleaseTimeout), _shell.Status);

        var disconnect = _shell.DisconnectCommand.ExecuteAsync(null);
        goOn.Set();
        await disconnect.WaitAsync(TimeSpan.FromSeconds(60));
        await _shell.PendingRelease(MobileShellViewModel.EndpointKey(device)).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.False(_shell.IsConnected);
        Assert.Equal(1, device.Sent.Count(IsStart));

        static bool IsStart(string command) => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal);
    }

    /// <summary>
    /// Review of PR #1191: a Start while a Device Logs listing still runs is refused by the device's
    /// own guard. That refusal says what to wait for, so it keeps its words, in both start modes,
    /// and is not "an unexpected error occurred".
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_start_during_an_SD_operation_says_to_wait_and_try_again(bool logToDevice)
    {
        var sheet = OpenSheet(ConnectionType.Usb);
        if (logToDevice) { sheet.SelectLogToDeviceCommand.Execute(null); }
        // The real device start, inline, so the device's own guard runs.
        _shell.RunDeviceStart = work => Task.FromResult(work());
        using var listing = (IDisposable)typeof(AbstractStreamingDevice)
            .GetMethod("TrackSdOperation", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(_device, null)!;

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsLoggingToDevice);
        Assert.EndsWith("Wait for the SD card operation to finish, then try again.", _shell.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(FailureText.Unexpected, _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>A stop the device refuses must not show the log as stopped: the card may still be written.</summary>
    [Fact]
    public void A_refused_log_stop_keeps_the_log_on_screen()
    {
        var sheet = OpenSheet(ConnectionType.Usb);
        sheet.SelectLogToDeviceCommand.Execute(null);
        DeviceTakesTheLogStart();
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsLoggingToDevice);

        // No Core device: the stop throws, and the device still reports that it logs.
        _device.DetachCore();
        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsLoggingToDevice);
        // No Core device is DeviceNotConnectedException: plain words with a next step (#1177).
        Assert.Equal(
            "The log did not stop. The connection to the device closed. Connect to the device again.",
            _shell.Status);
    }

    [Fact]
    public void The_device_ending_the_log_ends_it_on_screen()
    {
        var sheet = OpenSheet(ConnectionType.Usb);
        sheet.SelectLogToDeviceCommand.Execute(null);
        DeviceTakesTheLogStart();
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsLoggingToDevice);

        SetLoggingToSdCard(false);
        _device.RaisePropertyChanged(nameof(AbstractStreamingDevice.IsLoggingToSdCard));

        Assert.False(_shell.IsLoggingToDevice);
    }

    /// <summary>
    /// #536 and #699 on the phone: a mode change, APPLY and REBOOT each stop the device's stream or
    /// log, so they are refused during a run, and a caller that does not ask CanExecute is refused too.
    /// </summary>
    [Fact]
    public async Task A_run_locks_the_logging_mode_the_network_apply_and_reboot()
    {
        var sheet = OpenSheet(ConnectionType.Usb);
        sheet.NetworkSettings.Ssid = "Lab";
        sheet.NetworkSettings.Password = "password1";
        Assert.True(sheet.SelectLogToDeviceCommand.CanExecute(null));
        Assert.True(sheet.NetworkSettings.ApplyCommand.CanExecute(null));
        Assert.True(sheet.RebootCommand.CanExecute(null));
        sheet.RebootCommand.Execute(null);
        Assert.True(sheet.IsRebootConfirmationShown);

        _shell.IsLoggingToDevice = true;

        Assert.True(_shell.IsDeviceSetupLockedByRun);
        Assert.True(sheet.IsLockedByRun);
        Assert.False(sheet.SelectLogToDeviceCommand.CanExecute(null));
        Assert.False(sheet.SelectStreamToAppCommand.CanExecute(null));
        Assert.False(sheet.NetworkSettings.ApplyCommand.CanExecute(null));
        Assert.False(sheet.RebootCommand.CanExecute(null));
        Assert.False(sheet.ConfirmRebootCommand.CanExecute(null));
        Assert.False(sheet.IsRebootConfirmationShown);
        Assert.Equal(MobileShellViewModel.LoggingModeLockedByRunMessage, _shell.SetLoggingMode(logToDevice: true));
        Assert.Equal(DeviceMode.StreamToApp, _device.Mode);
        Assert.Equal(MobileShellViewModel.RebootLockedByRunMessage, await _shell.RebootConnectedDeviceAsync());
        Assert.True(_shell.IsConnected);

        _shell.IsLoggingToDevice = false;

        Assert.False(sheet.IsLockedByRun);
        Assert.True(sheet.NetworkSettings.ApplyCommand.CanExecute(null));
        Assert.True(sheet.RebootCommand.CanExecute(null));
    }

    [Fact]
    public void A_stream_locks_the_device_setup_too()
    {
        OpenSheet();
        Assert.False(_shell.IsDeviceSetupLockedByRun);

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStreaming, _shell.Status);
        Assert.True(_shell.IsDeviceSetupLockedByRun);
        Assert.True(_shell.DeviceSheet!.IsLockedByRun);
    }

    /// <summary>
    /// Issue #985: the device never sends its WiFi password back, so for a WPA network the PASSWORD
    /// box is empty each time the sheet opens. The sheet must not open on a red line the user did not
    /// cause. APPLY stays disabled, and the line shows after an edit.
    /// </summary>
    [Fact]
    public void A_wpa_network_opens_with_no_rule_line_until_the_user_edits()
    {
        _device.NetworkConfiguration.SecurityType = WifiSecurityType.WpaPskPhrase;
        _device.NetworkConfiguration.Ssid = "Lab";
        _device.NetworkConfiguration.Password = string.Empty;

        var sheet = OpenSheet();

        Assert.Null(sheet.NetworkSettings.SsidError);
        Assert.Null(sheet.NetworkSettings.PasswordError);
        Assert.False(sheet.NetworkSettings.ApplyCommand.CanExecute(null));

        sheet.NetworkSettings.Password = "short";

        Assert.Equal(WifiSettingsRule.DescribePassword("short", WifiSecurityType.WpaPskPhrase), sheet.NetworkSettings.PasswordError);
        Assert.False(sheet.NetworkSettings.ApplyCommand.CanExecute(null));

        _shell.CloseDeviceSheet();
        _shell.OpenDeviceSheetCommand.Execute(null);
        var reopened = Assert.IsType<MobileDeviceSheetViewModel>(_shell.DeviceSheet);

        Assert.Null(reopened.NetworkSettings.PasswordError);
        Assert.False(reopened.NetworkSettings.ApplyCommand.CanExecute(null));
    }

    /// <summary>Item 3: the desktop's rule (#700) disables APPLY and names the problem as it is typed.</summary>
    [Fact]
    public void The_network_boxes_check_the_values_as_they_are_typed()
    {
        var sheet = OpenSheet();
        sheet.NetworkSettings.SecurityType = WifiSecurityType.WpaPskPhrase;
        sheet.NetworkSettings.Ssid = "Sam’s iPhone";
        sheet.NetworkSettings.Password = "short";

        Assert.Equal(WifiSettingsRule.DescribeSsid("Sam’s iPhone"), sheet.NetworkSettings.SsidError);
        Assert.Equal(WifiSettingsRule.DescribePassword("short", WifiSecurityType.WpaPskPhrase), sheet.NetworkSettings.PasswordError);
        Assert.False(sheet.NetworkSettings.ApplyCommand.CanExecute(null));
        Assert.Equal("Sam’s iPhone", _device.NetworkConfiguration.Ssid);

        sheet.NetworkSettings.Ssid = "Lab";
        sheet.NetworkSettings.SecurityType = WifiSecurityType.None;

        Assert.Null(sheet.NetworkSettings.SsidError);
        Assert.Null(sheet.NetworkSettings.PasswordError);
        Assert.True(sheet.NetworkSettings.ApplyCommand.CanExecute(null));

        sheet.NetworkSettings.Mode = WifiMode.SelfHosted;
        Assert.Equal(WifiMode.SelfHosted, _device.NetworkConfiguration.Mode);
    }

    [Fact]
    public async Task Apply_during_a_run_is_refused_with_the_desktop_sentence()
    {
        var sheet = OpenSheet();
        sheet.NetworkSettings.Ssid = "Lab";
        sheet.NetworkSettings.SecurityType = WifiSecurityType.None;
        _shell.IsLoggingToDevice = true;

        await sheet.NetworkSettings.ApplyCommand.ExecuteAsync(null);

        Assert.Equal(NetworkSettingsEditor.LockedByRunMessage, sheet.NetworkSettings.Error);
        Assert.False(sheet.NetworkSettings.Applied);
    }

    /// <summary>
    /// Starts an apply of SSID "FirstNetwork" that waits, as the device does while its WiFi module
    /// restarts, until the returned source completes. <paramref name="sentSsid"/> gets the SSID
    /// the apply read when it started.
    /// </summary>
    private (Task Apply, TaskCompletionSource<string?> Release) StartHeldApply(
        MobileDeviceSheetViewModel sheet, Action<string?> sentSsid)
    {
        sheet.NetworkSettings.Mode = WifiMode.ExistingNetwork;
        sheet.NetworkSettings.SecurityType = WifiSecurityType.None;
        sheet.NetworkSettings.Ssid = "FirstNetwork";
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        sheet.NetworkSettings.Send = _ =>
        {
            sentSsid(_device.NetworkConfiguration.Ssid);
            return release.Task;
        };
        var apply = sheet.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        Assert.True(sheet.NetworkSettings.IsApplying);
        return (apply, release);
    }

    /// <summary>
    /// Review of PR #950: an edit made while the apply waits was shown as applied, but the device
    /// got the values read at the tap. The edit is now refused, so the confirmation names what
    /// was sent.
    /// </summary>
    [Fact]
    public async Task An_edit_while_the_apply_waits_is_refused_and_the_confirmation_names_what_was_sent()
    {
        var sheet = OpenSheet(ConnectionType.Usb);
        string? sent = null;
        var (apply, release) = StartHeldApply(sheet, ssid => sent = ssid);

        sheet.NetworkSettings.Ssid = "SecondNetwork";
        sheet.NetworkSettings.Mode = WifiMode.SelfHosted;
        Assert.Equal("FirstNetwork", sheet.NetworkSettings.Ssid);
        Assert.Equal("FirstNetwork", _device.NetworkConfiguration.Ssid);
        Assert.Equal(WifiMode.ExistingNetwork, _device.NetworkConfiguration.Mode);

        release.SetResult(null);
        await apply;

        Assert.Equal("FirstNetwork", sent);
        Assert.True(sheet.NetworkSettings.Applied);
        Assert.Null(sheet.NetworkSettings.Error);
        Assert.False(sheet.NetworkSettings.IsApplying);

        sheet.NetworkSettings.Ssid = "SecondNetwork";
        Assert.Equal("SecondNetwork", _device.NetworkConfiguration.Ssid);
        Assert.False(sheet.NetworkSettings.Applied);
    }

    /// <summary>
    /// Any other route that changes the configuration while the apply waits: the boxes then hold
    /// settings the device did not get, so "Settings applied" does not show, and the sheet says why.
    /// </summary>
    [Fact]
    public async Task A_change_by_another_route_while_the_apply_waits_is_not_shown_as_applied()
    {
        var sheet = OpenSheet(ConnectionType.Usb);
        var (apply, release) = StartHeldApply(sheet, _ => { });

        _device.NetworkConfiguration.Ssid = "SecondNetwork";
        release.SetResult(null);
        await apply;

        Assert.False(sheet.NetworkSettings.Applied);
        Assert.Equal(NetworkSettingsEditor.ChangedDuringApplyText, sheet.NetworkSettings.Error);
    }

    /// <summary>Item 5: REBOOT asks first, then sends the reboot and lets go of the device.</summary>
    [Fact]
    public async Task Reboot_asks_first_then_reboots_and_releases_the_device()
    {
        var sheet = OpenSheet();

        sheet.RebootCommand.Execute(null);
        Assert.True(sheet.IsRebootConfirmationShown);
        sheet.CancelRebootCommand.Execute(null);
        Assert.False(sheet.IsRebootConfirmationShown);
        Assert.True(_shell.IsConnected);

        sheet.RebootCommand.Execute(null);
        await ((IAsyncRelayCommand)sheet.ConfirmRebootCommand).ExecuteAsync(null);
        // This device does not say whether it streams, so the sheet asks once more.
        await ((IAsyncRelayCommand)sheet.ConfirmRebootCommand).ExecuteAsync(null);

        Assert.False(_shell.IsConnected);
        Assert.False(_shell.IsDeviceSheetOpen);
        Assert.StartsWith("Rebooting ", _shell.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(_device, ConnectionManager.Instance.ConnectedDevices);

        await _shell.PendingRelease("192.168.4.1").WaitAsync(ReleaseTimeout);
        Assert.True(_transport.WaitForSentText(ScpiMessageProducer.RebootDevice.Data.Trim(), TimeSpan.Zero));
        Assert.Equal(1, _device.DisconnectCalls);
    }

    private sealed class StubUsbConnector : IMobileUsbConnector
    {
        public bool IsDeviceAttached => false;

        public Task<UsbConnectResult> ConnectAsync(Func<TakeOverQuestion, CancellationToken, Task<bool>> askToTakeOver) => Task.FromResult(new UsbConnectResult(null, "stub"));
    }
}
