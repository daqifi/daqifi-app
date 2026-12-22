using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The WiFi settings of one device as the user edits them: the boxes, their rule lines, APPLY and its
/// result. The desktop's device drawer and the phone's Device sheet each have one.
/// </summary>
/// <remarks>
/// The boxes write to the device's <see cref="NetworkConfiguration"/>, the object that APPLY sends. It
/// is a Core class with no change notification, so the boxes go through here and are checked at each
/// edit (issue #700).
/// </remarks>
/// <param name="isLockedByRun">True while a run is on or starting: an apply stops the device's stream
/// and nothing starts it again (#699).</param>
public sealed partial class NetworkSettingsEditor(Func<bool> isLockedByRun) : ObservableObject
{
    /// <summary>Why APPLY is refused during a run (#699).</summary>
    internal const string LockedByRunMessage = "Stop streaming before you change the network settings.";

    /// <summary>Shown when the settings in the boxes are not the ones the last apply sent.</summary>
    internal const string ChangedDuringApplyText =
        "The device got the settings from before your change. Press APPLY NETWORK SETTINGS to send the new ones.";

    /// <summary>Shown when the device reports other settings after the apply than the ones it was sent.</summary>
    internal const string NotTakenText =
        "The device did not take the new settings. The boxes show the ones it has. Wait 30 seconds, then enter the new settings again.";

    /// <summary>Shown when a USB device does not report its settings after the apply.</summary>
    internal const string NotConfirmedText =
        "Settings sent, but the device did not confirm them. Press APPLY NETWORK SETTINGS to send them again.";

    /// <summary>
    /// Shown for a WPA network in place of "Settings applied". The device never reports its password, so
    /// a refused apply that changed only the password gives the same answer as one that it took.
    /// </summary>
    internal const string PasswordNotConfirmedText =
        "The device has the network name and the security. It cannot confirm the password. " +
        "If it does not join the network in one minute, check the password.";

    /// <summary>The same for the device's own network, which other devices join.</summary>
    internal const string OwnPasswordNotConfirmedText =
        "The device has the network name and the security. It cannot confirm the password. " +
        "If you cannot join its network, enter the password again and apply.";

    /// <summary>Shown by APPLY when the editor opens for a network that needs a password.</summary>
    internal const string PasswordNeededText =
        "Enter the WiFi password to apply. The app cannot read it from the device.";

    private IStreamingDevice? _device;

    /// <summary>
    /// True after the user edits a box (issue #985). The device never sends its password back, so for a
    /// WPA network the PASSWORD box is empty when the editor opens. The rule lines wait for an edit, so
    /// it does not open on a red error. APPLY reads the rule at all times.
    /// </summary>
    private bool _isEdited;

    /// <summary>The device whose settings are edited. An edit of the device before it does not count,
    /// and its result goes.</summary>
    public IStreamingDevice? Device
    {
        get => _device;
        set
        {
            if (_device is INotifyPropertyChanged before) { before.PropertyChanged -= OnDevicePropertyChanged; }
            _device = value;
            if (_device is INotifyPropertyChanged after) { after.PropertyChanged += OnDevicePropertyChanged; }
            StartOver();
        }
    }

    internal UiThread UiThread { get; set; } = UiThread.App;

    /// <summary>
    /// The device replaces its <see cref="IStreamingDevice.NetworkConfiguration"/> when it reports new
    /// WiFi settings (#565), on Core's callback thread. The boxes and APPLY must then read the new one.
    /// </summary>
    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IStreamingDevice.NetworkConfiguration)) { return; }
        UiThread.RunOrPost(() =>
        {
            if (!ReferenceEquals(sender, Device)) { return; }
            // An answer that comes late: "did not confirm them, send them again" is no longer true.
            if (Note == NotConfirmedText) { StartOver(); }
            else { Refresh(); }
        });
    }

    #region Boxes

    public WifiMode Mode
    {
        get => Device?.NetworkConfiguration.Mode ?? WifiMode.ExistingNetwork;
        set => Edit(configuration => configuration.Mode = value);
    }

    /// <summary>The password rule depends on it. An open network has no password, so None empties that
    /// box: a password of another network does not come back with a later WPA.</summary>
    public WifiSecurityType SecurityType
    {
        get => Device?.NetworkConfiguration.SecurityType ?? WifiSecurityType.WpaPskPhrase;
        set => Edit(configuration =>
        {
            configuration.SecurityType = value;
            if (value == WifiSecurityType.None) { configuration.Password = string.Empty; }
        });
    }

    public string Ssid
    {
        get => Device?.NetworkConfiguration.Ssid ?? string.Empty;
        set => Edit(configuration => configuration.Ssid = value ?? string.Empty);
    }

    public string Password
    {
        get => Device?.NetworkConfiguration.Password ?? string.Empty;
        set => Edit(configuration => configuration.Password = value ?? string.Empty);
    }

    /// <summary>Why the device cannot take the SSID in the box, or null (issue #700).</summary>
    public string? SsidError => _isEdited ? SsidProblem : null;

    /// <summary>A note about a space at the start or the end of the SSID, or null. It does not stop APPLY.</summary>
    public string? SsidNote => WifiSettingsRule.DescribeOuterSpace(Ssid);

    /// <summary>False for an open network, which gets no password, and while an apply runs.</summary>
    public bool CanEditPassword => !IsApplying && SecurityType == WifiSecurityType.WpaPskPhrase;

    /// <summary>Why the device cannot take the password in the box, or null (issue #700).</summary>
    public string? PasswordError => _isEdited ? PasswordProblem : null;

    /// <summary>
    /// Why APPLY is disabled before the first edit, or null. It is a hint and not an error: the user
    /// did nothing wrong. From the first edit the rule lines say it.
    /// </summary>
    public string? ApplyHint =>
        _isEdited ? null
        : SsidProblem ?? (PasswordProblem is not null && Password.Length == 0 ? PasswordNeededText : PasswordProblem);

    private string? SsidProblem =>
        Device is { } device ? WifiSettingsRule.DescribeSsid(device.NetworkConfiguration.Ssid) : null;

    private string? PasswordProblem =>
        Device is { NetworkConfiguration: var configuration }
            ? WifiSettingsRule.DescribePassword(configuration.Password, configuration.SecurityType)
            : null;

    private void Edit(Action<NetworkConfiguration> edit)
    {
        // The boxes are disabled while an apply runs; this is the backstop. The device gets the values
        // read at the click, so an edit now would show as applied when it was not sent (review of
        // PR #950). Refresh puts the boxes back.
        if (Device is { } device && !IsApplying)
        {
            edit(device.NetworkConfiguration);
            _isEdited = true;
            ClearResult();
        }
        Refresh();
    }

    /// <summary>The editor opens: no result, and no rule line until the next edit (issue #985).</summary>
    public void StartOver()
    {
        ClearResult();
        _isEdited = false;
        Refresh();
    }

    /// <summary>Makes the boxes, their rule lines and APPLY read the device's settings again. Call it
    /// on the UI thread: APPLY's button reacts to the command at once.</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(Mode));
        OnPropertyChanged(nameof(SecurityType));
        OnPropertyChanged(nameof(Ssid));
        OnPropertyChanged(nameof(Password));
        OnPropertyChanged(nameof(SsidError));
        OnPropertyChanged(nameof(SsidNote));
        OnPropertyChanged(nameof(PasswordError));
        OnPropertyChanged(nameof(CanEditPassword));
        OnPropertyChanged(nameof(ApplyHint));
        ApplyCommand.NotifyCanExecuteChanged();
    }

    #endregion

    #region Apply

    /// <summary>
    /// "Settings applied": the device reported all the settings of the last apply, which it can do only
    /// for an open network. It is about the values in the boxes, so it shows until the next edit or apply.
    /// </summary>
    [ObservableProperty]
    private bool _applied;

    /// <summary>What happens next after an apply that the device did not confirm in full, or null.</summary>
    [ObservableProperty]
    private string? _note;

    /// <summary>Why the last apply failed, or null.</summary>
    [ObservableProperty]
    private string? _error;

    /// <summary>True while an apply runs. The device waits some seconds for its WiFi module.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    [NotifyPropertyChangedFor(nameof(CanEditPassword))]
    private bool _isApplying;

    /// <summary>Sends the device's settings; returns null, or why it failed. A test can hold it open.</summary>
    internal Func<IStreamingDevice, Task<string?>> Send { get; set; } =
        device => WifiSettingsRule.ApplyAsync(device, AppLogger.Instance);

    /// <summary>The settings an apply sends, read at the click.</summary>
    private readonly record struct SentSettings(WifiMode Mode, WifiSecurityType SecurityType, string? Ssid, string? Password)
    {
        public static SentSettings From(NetworkConfiguration configuration) =>
            new(configuration.Mode, configuration.SecurityType, configuration.Ssid, configuration.Password);

        /// <summary>True when the device reports these settings. It never reports its password.</summary>
        public bool Match(ReportedNetworkSettings reported, string macAddress) =>
            reported.Mode == Mode && reported.SecurityType == SecurityType
            && WifiSettingsRule.IsSameNetwork(Ssid, reported.Ssid, macAddress);
    }

    /// <summary>
    /// APPLY NETWORK SETTINGS. The button is disabled for each refusal below; they cover a caller that
    /// does not ask, and a device that left while the editor was open.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.UpdateNetworkConfiguration
    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task Apply()
    {
        ClearResult();

        if (isLockedByRun())
        {
            Error = LockedByRunMessage;
            return;
        }
        if (Device is not { } device)
        {
            Error = "Select a device before applying WiFi settings.";
            return;
        }
        if (!device.IsConnected)
        {
            Error = "Cannot apply WiFi settings — the device is not connected.";
            return;
        }

        var sent = SentSettings.From(device.NetworkConfiguration);
        IsApplying = true;
        try
        {
            var failure = await Send(device);
            if (failure is null && SentSettings.From(device.NetworkConfiguration) != sent)
            {
                failure = ChangedDuringApplyText;
            }
            var reported = failure is null ? await device.ReadNetworkSettingsAsync() : null;

            // The editor shows a different device now, which did not get these settings.
            if (!ReferenceEquals(device, Device)) { return; }

            if (reported is { Mode: { } mode, Ssid: { } ssid, SecurityType: { } securityType })
            {
                if (sent.Match(reported, device.MacAddress))
                {
                    Applied = sent.SecurityType == WifiSecurityType.None;
                    Note = Applied ? null
                        : sent.Mode == WifiMode.SelfHosted ? OwnPasswordNotConfirmedText : PasswordNotConfirmedText;
                }
                else
                {
                    failure = NotTakenText;
                    // The password in the box is for the network that the device refused.
                    (device.NetworkConfiguration.Mode, device.NetworkConfiguration.Ssid, device.NetworkConfiguration.SecurityType,
                        device.NetworkConfiguration.Password) = (mode, ssid, securityType, string.Empty);
                    StartOver();
                }
            }
            else if (failure is null)
            {
                Note = DescribeSent(device.ConnectionType, sent);
            }
            Error = failure;
        }
        finally
        {
            IsApplying = false;
        }
    }

    /// <summary>An apply ends a WiFi connection, so there the text says how to connect again.</summary>
    private static string DescribeSent(ConnectionType connection, SentSettings sent) =>
        connection != ConnectionType.Wifi ? NotConfirmedText
        : sent.Mode == WifiMode.SelfHosted
            ? $"Settings sent. The device now starts its own network \"{sent.Ssid}\", so this connection ends. " +
              "Join that network, then connect to the device again."
            : $"Settings sent. The device now joins \"{sent.Ssid}\", so this connection ends. Connect to it again from " +
              "that network. If you cannot find it, connect it over USB and check the network name and the password.";

    /// <summary>
    /// No firmware update, no run (#699), and settings the device can take as typed (#700), so it cannot
    /// save a partial SSID or password and then say "Settings applied".
    /// </summary>
    private bool CanApply() =>
        DeviceCommandAvailability.IsAvailable(Device) && !isLockedByRun() && !IsApplying
        && SsidProblem is null && PasswordProblem is null;

    /// <summary>Removes the result of the last apply.</summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.ResetNetworkSettingsStatus
    public void ClearResult()
    {
        Applied = false;
        Note = null;
        Error = null;
    }

    #endregion
}
