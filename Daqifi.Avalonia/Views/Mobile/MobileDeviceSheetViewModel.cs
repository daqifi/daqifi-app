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
/// <see cref="WifiSettingsRule"/> for the network settings and their apply, and the device's own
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
        ApplyNetworkConfiguration = () => WifiSettingsRule.ApplyAsync(Device, AppLogger.Instance);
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
    public string? WifiStatusText => DevicesPaneViewModel.DescribeWifiStatus(Device);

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
            case nameof(DeviceTileViewModel.Identifier):
                OnPropertyChanged(nameof(WifiStatusText));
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
        _shell.IsUsbAvailable ? LogToDeviceNeedsUsbText : LogToDeviceDesktopOnlyText;

    internal const string LogToDeviceNeedsUsbText =
        "Log to device needs a USB connection. Over WiFi the device streams to the phone only.";
    internal const string LogToDeviceDesktopOnlyText =
        "Log to device is available from the DAQiFi desktop app over USB. Over WiFi the device streams to the phone only.";

    /// <summary>Why the logging mode did not change, or null.</summary>
    [ObservableProperty]
    private string? _loggingModeError;

    [RelayCommand(CanExecute = nameof(CanChangeLoggingMode))]
    private void SelectStreamToApp() => LoggingModeError = _shell.SetLoggingMode(logToDevice: false);

    [RelayCommand(CanExecute = nameof(CanSelectLogToDevice))]
    private void SelectLogToDevice() => LoggingModeError = _shell.SetLoggingMode(logToDevice: true);

    private bool CanChangeLoggingMode() => DeviceCommandAvailability.IsAvailable(Device) && !IsLockedByRun;

    private bool CanSelectLogToDevice() => CanLogToDevice && CanChangeLoggingMode();

    #endregion

    #region Network

    /// <summary>The MODE choices, in the desktop drawer's order.</summary>
    public IReadOnlyList<WifiMode> NetworkModes { get; } = [WifiMode.ExistingNetwork, WifiMode.SelfHosted];

    /// <summary>The SECURITY choices, in the desktop drawer's order.</summary>
    public IReadOnlyList<WifiSecurityType> SecurityTypes { get; } = [WifiSecurityType.None, WifiSecurityType.WpaPskPhrase];

    /// <summary>
    /// MODE, SECURITY, SSID and PASSWORD write to the device's <see cref="NetworkConfiguration"/>,
    /// the object APPLY sends, as the desktop drawer's boxes do (issue #700).
    /// </summary>
    public WifiMode NetworkMode
    {
        get => Device.NetworkConfiguration.Mode;
        set => EditNetworkConfiguration(configuration => configuration.Mode = value);
    }

    public WifiSecurityType NetworkSecurityType
    {
        get => Device.NetworkConfiguration.SecurityType;
        set => EditNetworkConfiguration(configuration => configuration.SecurityType = value);
    }

    public string NetworkSsid
    {
        get => Device.NetworkConfiguration.Ssid ?? string.Empty;
        set => EditNetworkConfiguration(configuration => configuration.Ssid = value ?? string.Empty);
    }

    public string NetworkPassword
    {
        get => Device.NetworkConfiguration.Password ?? string.Empty;
        set => EditNetworkConfiguration(configuration => configuration.Password = value ?? string.Empty);
    }

    /// <summary>Why the device cannot take the SSID in the box, or null (issue #700). Shown only
    /// after the user edits the settings (issue #985).</summary>
    public string? NetworkSsidError => _isNetworkConfigurationEdited ? NetworkSsidProblem : null;

    /// <summary>Why the device cannot take the password in the box, or null (issue #700). Shown
    /// only after the user edits the settings (issue #985).</summary>
    public string? NetworkPasswordError => _isNetworkConfigurationEdited ? NetworkPasswordProblem : null;

    private string? NetworkSsidProblem => WifiSettingsRule.DescribeSsid(Device.NetworkConfiguration.Ssid);

    private string? NetworkPasswordProblem =>
        WifiSettingsRule.DescribePassword(Device.NetworkConfiguration.Password, Device.NetworkConfiguration.SecurityType);

    /// <summary>
    /// True after the user edits MODE, SECURITY, SSID or PASSWORD in this sheet (issue #985). The
    /// device never sends its password back, so for a WPA network the PASSWORD box is always empty
    /// when the sheet opens. The rule lines wait for an edit, so the sheet does not open on a red
    /// error. APPLY reads the rule at all times. Each opening makes a new sheet.
    /// </summary>
    private bool _isNetworkConfigurationEdited;

    /// <summary>"Settings applied" shows until the next edit or apply.</summary>
    [ObservableProperty]
    private bool _networkSettingsApplied;

    /// <summary>Why the last apply failed, or null.</summary>
    [ObservableProperty]
    private string? _networkSettingsError;

    /// <summary>True while an apply runs, so a second tap does not send the settings twice.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyNetworkSettingsCommand))]
    private bool _isApplyingNetworkSettings;

    /// <summary>Shown when the settings in the boxes are not the ones the last apply sent.</summary>
    internal const string NetworkSettingsChangedDuringApplyText =
        "The device got the settings from before your change. Tap APPLY NETWORK SETTINGS to send the new ones.";

    /// <summary>
    /// The apply itself. A seam so a test can hold the apply open the way the device does while its
    /// WiFi module restarts.
    /// </summary>
    internal Func<Task<string?>> ApplyNetworkConfiguration { get; set; }

    /// <summary>The settings an apply sends, read at the tap.</summary>
    private readonly record struct SentNetworkSettings(WifiMode Mode, WifiSecurityType SecurityType, string? Ssid, string? Password)
    {
        public static SentNetworkSettings From(NetworkConfiguration configuration) =>
            new(configuration.Mode, configuration.SecurityType, configuration.Ssid, configuration.Password);
    }

    private void EditNetworkConfiguration(Action<NetworkConfiguration> edit)
    {
        // The boxes are disabled while an apply runs; this is the backstop. The device gets the
        // values read at the tap, so an edit now would show as applied when it was not sent
        // (review of PR #950). The change notifications below put the boxes back.
        if (!IsApplyingNetworkSettings)
        {
            edit(Device.NetworkConfiguration);
            _isNetworkConfigurationEdited = true;
            NetworkSettingsApplied = false;
            NetworkSettingsError = null;
        }
        OnPropertyChanged(nameof(NetworkMode));
        OnPropertyChanged(nameof(NetworkSecurityType));
        OnPropertyChanged(nameof(NetworkSsid));
        OnPropertyChanged(nameof(NetworkPassword));
        OnPropertyChanged(nameof(NetworkSsidError));
        OnPropertyChanged(nameof(NetworkPasswordError));
        ApplyNetworkSettingsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// APPLY NETWORK SETTINGS: the desktop drawer's apply (<see cref="WifiSettingsRule.ApplyAsync"/>),
    /// with the same conditions: no firmware update, no run (#699), and settings the device can take
    /// as typed (#700).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanApplyNetworkSettings))]
    private async Task ApplyNetworkSettings()
    {
        NetworkSettingsApplied = false;
        NetworkSettingsError = null;

        // The button is disabled during a run; this is the backstop for any other route. The apply
        // stops the device's stream first and nothing starts it again.
        if (IsLockedByRun)
        {
            NetworkSettingsError = DaqifiViewModel.NetworkSettingsLockedByRunMessage;
            return;
        }

        if (!Device.IsConnected)
        {
            NetworkSettingsError = "Cannot apply WiFi settings — the device is not connected.";
            return;
        }

        AppLogger.Instance.AddBreadcrumb("ui", "Tapped Apply network settings");
        var sent = SentNetworkSettings.From(Device.NetworkConfiguration);
        IsApplyingNetworkSettings = true;
        try
        {
            var failure = await ApplyNetworkConfiguration();

            // "Settings applied" names what is in the boxes, so it shows only when the boxes still
            // hold the values the apply sent. Any other route that changed the configuration
            // during the wait gets the reason instead.
            var unchanged = SentNetworkSettings.From(Device.NetworkConfiguration) == sent;
            NetworkSettingsApplied = failure is null && unchanged;
            NetworkSettingsError = failure ?? (unchanged ? null : NetworkSettingsChangedDuringApplyText);
        }
        finally
        {
            IsApplyingNetworkSettings = false;
        }
    }

    private bool CanApplyNetworkSettings() =>
        DeviceCommandAvailability.IsAvailable(Device) && !IsLockedByRun && !IsApplyingNetworkSettings
        && NetworkSsidProblem is null && NetworkPasswordProblem is null;

    #endregion

    #region Reboot

    /// <summary>True after REBOOT, until the user confirms or cancels.</summary>
    [ObservableProperty]
    private bool _isRebootConfirmationShown;

    /// <summary>Why the reboot was refused, or null.</summary>
    [ObservableProperty]
    private string? _rebootError;

    /// <summary>REBOOT asks first: the device restarts and the phone loses the connection.</summary>
    [RelayCommand(CanExecute = nameof(CanReboot))]
    private void Reboot()
    {
        RebootError = null;
        IsRebootConfirmationShown = true;
    }

    [RelayCommand]
    private void CancelReboot() => IsRebootConfirmationShown = false;

    /// <summary>The confirmed reboot. The shell lets go of the device, which closes this sheet.</summary>
    [RelayCommand(CanExecute = nameof(CanReboot))]
    private void ConfirmReboot()
    {
        IsRebootConfirmationShown = false;
        RebootError = _shell.RebootConnectedDevice();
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
                ApplyNetworkSettingsCommand.NotifyCanExecuteChanged();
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
    }
}
