using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// The phone's Device sheet (#628), opened from the connected device bar: what the desktop Devices
/// drawer shows and does for one device, except the firmware update.
/// </summary>
/// <remarks>
/// <para>
/// The phone does not run the desktop shell (<c>DaqifiViewModel</c>), so this sheet cannot bind to
/// the drawer's commands. It uses the parts of them that are not desktop chrome instead:
/// <see cref="DeviceTileViewModel"/> for the device information, <see cref="LoggingFleet.SwitchMode"/>
/// (through <see cref="MobileShellViewModel.SetLoggingMode"/>) for the logging mode,
/// <see cref="NetworkSettingsEditor"/> for the network settings and their apply, and the device's own
/// reboot. The shell owns the connection and the run, so it decides when a change is refused.
/// </para>
/// <para>
/// The firmware update is not here: flashing from a phone needs a product decision first (#628,
/// item 4).
/// </para>
/// </remarks>
public sealed partial class MobileDeviceSheetViewModel : ObservableObject, IDisposable
{
    private readonly MobileShellViewModel _shell;

    public MobileDeviceSheetViewModel(MobileShellViewModel shell, AbstractStreamingDevice device)
    {
        _shell = shell;
        Device = device;
        Tile = new DeviceTileViewModel(device);
        Tile.PropertyChanged += OnTilePropertyChanged;
        _shell.PropertyChanged += OnShellPropertyChanged;
        NetworkSettings = new NetworkSettingsEditor(() => IsLockedByRun) { Device = device };
        var send = NetworkSettings.Send;
        NetworkSettings.Send = target =>
        {
            AppLogger.Instance.AddBreadcrumb("ui", "Tapped Apply network settings");
            return send(target);
        };
        WifiStatus = new WifiStatusMonitor(NetworkSettings, here: "this phone")
        {
            RecentWifiDeviceMemory = () => shell.StreamingFrequencyMemory,
            Device = device,
        };
    }

    /// <summary>The close button: back to Live Graph.</summary>
    [RelayCommand]
    private void Close() => _shell.CloseDeviceSheet();

    /// <summary>The device the sheet shows.</summary>
    public AbstractStreamingDevice Device { get; }

    /// <summary>
    /// The desktop device tile over the same device: name, type, serial, firmware, connection and
    /// identifier, each following the device's own change notifications.
    /// </summary>
    public DeviceTileViewModel Tile { get; }

    #region Device information

    /// <summary>
    /// The WiFi module (WINC1500) row shows only on a device that has the module, and only when the
    /// app knows its version. The ESP32 boards have WiFi inside the processor and no separate
    /// version. The version comes from the desktop's USB probe (<c>WifiFirmwareProbe</c>), which
    /// powers the module on to ask it; the phone does not run that probe, so on the phone the row
    /// is normally hidden rather than showing a value the phone never reads (#1034).
    /// </summary>
    public bool ShowsWifiModule => Device.HasWincWifiModule && WifiModuleVersionText is not null;

    /// <summary>
    /// The WiFi module version, or null when the app has not read it. The device holds "Unknown"
    /// until a probe reads it.
    /// </summary>
    public string? WifiModuleVersionText =>
        string.IsNullOrWhiteSpace(Device.WifiFirmwareVersion)
        || string.Equals(Device.WifiFirmwareVersion, "Unknown", StringComparison.OrdinalIgnoreCase)
            ? null
            : Device.WifiFirmwareVersion;

    /// <summary>What the device's WiFi does now, as the desktop drawer says it (#775).</summary>
    public WifiStatusMonitor WifiStatus { get; }

    private void OnTilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DeviceTileViewModel.WifiVersion):
                OnPropertyChanged(nameof(WifiModuleVersionText));
                OnPropertyChanged(nameof(ShowsWifiModule));
                break;
            case nameof(DeviceTileViewModel.ShowWifiVersion):
                OnPropertyChanged(nameof(ShowsWifiModule));
                break;
        }
    }

    #endregion

    #region Logging mode

    /// <summary>True when the device logs to its SD card on the next Start.</summary>
    public bool IsLogToDeviceMode => _shell.IsLogToDeviceMode;

    /// <summary>
    /// Log to Device is offered only over USB: the device refuses it on WiFi
    /// (<see cref="AbstractStreamingDevice.SwitchMode"/>). On a phone that is the Android USB-OTG
    /// connection.
    /// </summary>
    public bool CanLogToDevice => Tile.IsUsb;

    /// <summary>
    /// Why Log to Device is not offered, shown when <see cref="CanLogToDevice"/> is false. A phone
    /// with no USB host (iOS, #983) cannot make a USB connection, so there the text names the
    /// desktop app.
    /// </summary>
    public string LogToDeviceUnavailableText =>
        Tile.IsDemo ? DeviceLogsViewModel.DemoHasNoCardHint :
        _shell.IsUsbAvailable ? LogToDeviceNeedsUsbText : LogToDeviceDesktopOnlyText;

    internal const string LogToDeviceNeedsUsbText =
        "Log to device needs a USB connection. Over WiFi the device streams to the app only.";
    internal const string LogToDeviceDesktopOnlyText =
        "Log to device is available from the DAQiFi desktop app over USB. Over WiFi the device streams to the app only.";

    /// <summary>Why the logging mode did not change, or null.</summary>
    [ObservableProperty]
    private string? _loggingModeError;

    [RelayCommand(CanExecute = nameof(CanChangeLoggingMode))]
    private void SelectStreamToApp() => ChangeLoggingMode(logToDevice: false);

    [RelayCommand(CanExecute = nameof(CanSelectLogToDevice))]
    private void SelectLogToDevice() => ChangeLoggingMode(logToDevice: true);

    private void ChangeLoggingMode(bool logToDevice)
    {
        LoggingModeError = null; // The view scrolls to a new text, so the same refusal again must be new.
        LoggingModeError = _shell.SetLoggingMode(logToDevice);
    }

    private bool CanChangeLoggingMode() => DeviceCommandAvailability.IsAvailable(Device) && !IsLockedByRun;

    private bool CanSelectLogToDevice() => CanLogToDevice && CanChangeLoggingMode();

    #endregion

    #region Network

    /// <summary>The MODE choices, in the desktop drawer's order.</summary>
    public IReadOnlyList<WifiMode> NetworkModes { get; } = [WifiMode.ExistingNetwork, WifiMode.SelfHosted];

    /// <summary>The SECURITY choices, in the desktop drawer's order.</summary>
    public IReadOnlyList<WifiSecurityType> SecurityTypes { get; } = [WifiSecurityType.None, WifiSecurityType.WpaPskPhrase];

    /// <summary>The boxes, their rule lines and APPLY. Each opening of the sheet makes a new one.</summary>
    public NetworkSettingsEditor NetworkSettings { get; }

    #endregion

    #region Reboot

    /// <summary>True after REBOOT, until the user confirms or cancels.</summary>
    [ObservableProperty]
    private bool _isRebootConfirmationShown;

    private const string UsualRebootQuestion =
        "Reboot the device? The app disconnects from it. Connect again when it has restarted.";

    /// <summary>
    /// What the confirmation asks: the usual question, or whether to reboot a board that gave no
    /// clear answer (<see cref="AbstractStreamingDevice.RebootWithoutAnswerQuestion"/>).
    /// </summary>
    [ObservableProperty]
    private string _rebootQuestion = UsualRebootQuestion;

    /// <summary>Why the reboot was refused, or null.</summary>
    [ObservableProperty]
    private string? _rebootError;

    /// <summary>REBOOT asks first: the device restarts and the phone loses the connection.</summary>
    [RelayCommand(CanExecute = nameof(CanReboot))]
    private void Reboot()
    {
        RebootError = null;
        RebootQuestion = UsualRebootQuestion;
        IsRebootConfirmationShown = true;
    }

    [RelayCommand]
    private void CancelReboot() => IsRebootConfirmationShown = false;

    /// <summary>The confirmed reboot. The shell lets go of the device, which closes this sheet.</summary>
    [RelayCommand(CanExecute = nameof(CanReboot))]
    private async Task ConfirmReboot()
    {
        IsRebootConfirmationShown = false;
        var refusal = await _shell.RebootConnectedDeviceAsync(
            withoutAnswer: RebootQuestion == AbstractStreamingDevice.RebootWithoutAnswerQuestion);
        if (refusal == AbstractStreamingDevice.RebootWithoutAnswerQuestion)
        {
            RebootQuestion = refusal;
            IsRebootConfirmationShown = true;
            return;
        }

        RebootError = refusal;
    }

    private bool CanReboot() => DeviceCommandAvailability.IsAvailable(Device) && !IsLockedByRun;

    #endregion

    /// <summary>
    /// True while a run is on or starting (<see cref="MobileShellViewModel.IsDeviceSetupLockedByRun"/>).
    /// The logging mode, APPLY and REBOOT are disabled, and the sheet says why.
    /// </summary>
    public bool IsLockedByRun => _shell.IsDeviceSetupLockedByRun;

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MobileShellViewModel.IsLogToDeviceMode):
                OnPropertyChanged(nameof(IsLogToDeviceMode));
                break;
            case nameof(MobileShellViewModel.IsUsbAvailable):
                OnPropertyChanged(nameof(LogToDeviceUnavailableText));
                break;
            case nameof(MobileShellViewModel.IsDeviceSetupLockedByRun):
                OnPropertyChanged(nameof(IsLockedByRun));
                SelectStreamToAppCommand.NotifyCanExecuteChanged();
                SelectLogToDeviceCommand.NotifyCanExecuteChanged();
                NetworkSettings.ApplyCommand.NotifyCanExecuteChanged();
                RebootCommand.NotifyCanExecuteChanged();
                ConfirmRebootCommand.NotifyCanExecuteChanged();
                if (IsLockedByRun) { IsRebootConfirmationShown = false; }
                break;
        }
    }

    public void Dispose()
    {
        _shell.PropertyChanged -= OnShellPropertyChanged;
        Tile.PropertyChanged -= OnTilePropertyChanged;
        Tile.Dispose();
        WifiStatus.Dispose();
        NetworkSettings.Device = null; // It follows the device, which lives longer than the sheet.
    }
}
