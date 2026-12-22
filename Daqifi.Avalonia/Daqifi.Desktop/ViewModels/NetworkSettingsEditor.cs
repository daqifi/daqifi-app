using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;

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
/// <param name="resultFollowsBoxes">
/// True on the phone: the result line is about the values in the boxes. An edit clears it, and an edit
/// during an apply is refused (review of PR #950). False on the desktop: the result line is about the
/// last click. "Settings applied" goes after 3 s, an error stays until the next apply.
/// </param>
public sealed partial class NetworkSettingsEditor(Func<bool> isLockedByRun, bool resultFollowsBoxes)
    : ObservableObject, IDisposable
{
    /// <summary>Why APPLY is refused during a run (#699).</summary>
    internal const string LockedByRunMessage = "Stop streaming before you change the network settings.";

    /// <summary>Shown when the settings in the boxes are not the ones the last apply sent.</summary>
    internal const string ChangedDuringApplyText =
        "The device got the settings from before your change. Tap APPLY NETWORK SETTINGS to send the new ones.";

    private static readonly TimeSpan AppliedLineTime = TimeSpan.FromSeconds(3);

    private IStreamingDevice? _device;

    /// <summary>
    /// True after the user edits a box (issue #985). The device never sends its password back, so for a
    /// WPA network the PASSWORD box is empty when the editor opens. The rule lines wait for an edit, so
    /// it does not open on a red error. APPLY reads the rule at all times.
    /// </summary>
    private bool _isEdited;

    private CancellationTokenSource? _appliedLine;

    /// <summary>The device whose settings are edited. An edit of the device before it does not count,
    /// and its result goes.</summary>
    public IStreamingDevice? Device
    {
        get => _device;
        set
        {
            _device = value;
            ClearResult();
            HideRuleLines();
        }
    }

    #region Boxes

    public WifiMode Mode
    {
        get => Device?.NetworkConfiguration.Mode ?? WifiMode.ExistingNetwork;
        set => Edit(configuration => configuration.Mode = value);
    }

    /// <summary>The password rule depends on it.</summary>
    public WifiSecurityType SecurityType
    {
        get => Device?.NetworkConfiguration.SecurityType ?? WifiSecurityType.WpaPskPhrase;
        set => Edit(configuration => configuration.SecurityType = value);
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

    /// <summary>Why the device cannot take the password in the box, or null (issue #700).</summary>
    public string? PasswordError => _isEdited ? PasswordProblem : null;

    private string? SsidProblem =>
        Device is { } device ? WifiSettingsRule.DescribeSsid(device.NetworkConfiguration.Ssid) : null;

    private string? PasswordProblem =>
        Device is { NetworkConfiguration: var configuration }
            ? WifiSettingsRule.DescribePassword(configuration.Password, configuration.SecurityType)
            : null;

    private void Edit(Action<NetworkConfiguration> edit)
    {
        // The phone's boxes are disabled while an apply runs; this is the backstop. Refresh puts the
        // boxes back.
        if (Device is { } device && !(resultFollowsBoxes && IsApplying))
        {
            edit(device.NetworkConfiguration);
            _isEdited = true;
            if (resultFollowsBoxes) { ClearResult(); }
        }
        Refresh();
    }

    /// <summary>Shows no rule line until the next edit (issue #985).</summary>
    public void HideRuleLines()
    {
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
        OnPropertyChanged(nameof(PasswordError));
        ApplyCommand.NotifyCanExecuteChanged();
    }

    #endregion

    #region Apply

    /// <summary>True while "Settings applied" shows.</summary>
    [ObservableProperty]
    private bool _applied;

    /// <summary>Why the last apply failed, or null.</summary>
    [ObservableProperty]
    private string? _error;

    /// <summary>True while an apply runs. The device waits some seconds for its WiFi module.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    private bool _isApplying;

    /// <summary>Sends the device's settings; returns null, or why it failed. A test can hold it open.</summary>
    internal Func<IStreamingDevice, Task<string?>> Send { get; set; } =
        device => WifiSettingsRule.ApplyAsync(device, AppLogger.Instance);

    /// <summary>The settings an apply sends, read at the click.</summary>
    private readonly record struct SentSettings(WifiMode Mode, WifiSecurityType SecurityType, string? Ssid, string? Password)
    {
        public static SentSettings From(NetworkConfiguration configuration) =>
            new(configuration.Mode, configuration.SecurityType, configuration.Ssid, configuration.Password);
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

            // The editor shows a different device now, which did not get these settings.
            if (!ReferenceEquals(device, Device)) { return; }

            if (failure is null && resultFollowsBoxes && SentSettings.From(device.NetworkConfiguration) != sent)
            {
                failure = ChangedDuringApplyText;
            }

            Error = failure;
            if (failure is null) { _ = ShowAppliedAsync(); }
        }
        finally
        {
            IsApplying = false;
        }
    }

    /// <summary>
    /// No firmware update, no run (#699), and settings the device can take as typed (#700), so it cannot
    /// save a partial SSID or password and then say "Settings applied".
    /// </summary>
    private bool CanApply() =>
        DeviceCommandAvailability.IsAvailable(Device) && !isLockedByRun() && !IsApplying
        && SsidProblem is null && PasswordProblem is null;

    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.ShowNetworkSettingsAppliedStatusAsync
    private async Task ShowAppliedAsync()
    {
        Applied = true;
        if (resultFollowsBoxes) { return; }

        _appliedLine = new CancellationTokenSource();
        try
        {
            await Task.Delay(AppliedLineTime, _appliedLine.Token);
            Applied = false;
        }
        catch (TaskCanceledException) { }
    }

    /// <summary>Removes the result of the last apply.</summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.ResetNetworkSettingsStatus
    public void ClearResult()
    {
        StopAppliedLine();
        Applied = false;
        Error = null;
    }

    /// <summary>Stops the wait that ends "Settings applied".</summary>
    public void Dispose() => StopAppliedLine();

    private void StopAppliedLine()
    {
        _appliedLine?.Cancel();
        _appliedLine?.Dispose();
        _appliedLine = null;
    }

    #endregion
}
