using System.ComponentModel;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #700: APPLY NETWORK SETTINGS sent any SSID and password. For an iPhone hotspot name, a
/// <c>"</c>, an SSID of 33 characters or a WPA password of 7, the device then saved and applied a
/// changed, partial or refused value, left its network, and the drawer said "Settings applied".
///
/// <para>
/// The drawer now checks the values with <see cref="WifiSettingsRule"/>: APPLY is disabled and the
/// line below the box says why, and the command itself refuses to send them.
/// </para>
/// </summary>
[Collection(AppHostCollection.Name)]
public class NetworkSettingsValidationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>The SSIDs the issue measured, plus a blank box.</summary>
    public static TheoryData<string> RefusedSsids => new()
    {
        "Sam’s iPhone",
        "Lab \"B\" 2.4",
        new string('S', 33),
        "",
    };

    /// <summary>The WPA passwords the issue measured, plus a blank box.</summary>
    public static TheoryData<string> RefusedPasswords => new()
    {
        "pa\"ss;word",
        "short77",
        "",
    };

    private static (DaqifiViewModel Shell, RecordingStreamingDevice Device) DrawerOpenOnADevice()
    {
        Daqifi.Desktop.App.InitializeMobile();
        var device = new RecordingStreamingDevice("SN-WIFI");
        device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
        device.NetworkConfiguration.SecurityType = WifiSecurityType.WpaPskPhrase;
        device.NetworkConfiguration.Ssid = "Lab B 2.4";
        device.NetworkConfiguration.Password = "site-passphrase";
        var shell = new DaqifiViewModel(new NullDialogService()) { SelectedDevice = device };
        return (shell, device);
    }

    [Fact]
    public void Settings_the_device_can_take_show_no_rule_and_apply_is_enabled()
    {
        var (shell, _) = DrawerOpenOnADevice();

        Assert.Null(shell.NetworkSsidError);
        Assert.Null(shell.NetworkPasswordError);
        Assert.True(shell.UpdateNetworkConfigurationCommand.CanExecute(null));
    }

    [Theory]
    [MemberData(nameof(RefusedSsids))]
    public void A_refused_ssid_disables_apply_and_shows_the_rule(string ssid)
    {
        var (shell, device) = DrawerOpenOnADevice();

        shell.NetworkSsid = ssid;

        Assert.Equal(ssid, device.NetworkConfiguration.Ssid);
        Assert.False(shell.UpdateNetworkConfigurationCommand.CanExecute(null));
        Assert.Equal(WifiSettingsRule.DescribeSsid(ssid), shell.NetworkSsidError);
        Assert.NotNull(shell.NetworkSsidError);
    }

    [Theory]
    [MemberData(nameof(RefusedPasswords))]
    public void A_refused_wpa_password_disables_apply_and_shows_the_rule(string password)
    {
        var (shell, device) = DrawerOpenOnADevice();

        shell.NetworkPassword = password;

        Assert.Equal(password, device.NetworkConfiguration.Password);
        Assert.False(shell.UpdateNetworkConfigurationCommand.CanExecute(null));
        Assert.Equal(
            WifiSettingsRule.DescribePassword(password, WifiSecurityType.WpaPskPhrase),
            shell.NetworkPasswordError);
        Assert.NotNull(shell.NetworkPasswordError);
    }

    [Fact]
    public void Typing_in_the_ssid_box_writes_the_device_settings_and_judges_them_at_once()
    {
        var (shell, device) = DrawerOpenOnADevice();
        var applyChanges = 0;
        var changed = new List<string?>();
        shell.UpdateNetworkConfigurationCommand.CanExecuteChanged += (_, _) => applyChanges++;
        ((INotifyPropertyChanged)shell).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        shell.NetworkSsid = "Sam’s iPhone";

        Assert.Equal("Sam’s iPhone", device.NetworkConfiguration.Ssid);
        Assert.Contains(nameof(DaqifiViewModel.NetworkSsidError), changed);
        Assert.True(applyChanges > 0, "APPLY must re-check itself while the user types.");
        Assert.False(shell.UpdateNetworkConfigurationCommand.CanExecute(null));

        shell.NetworkSsid = "Sams iPhone";

        Assert.Null(shell.NetworkSsidError);
        Assert.True(shell.UpdateNetworkConfigurationCommand.CanExecute(null));
    }

    [Fact]
    public void Choosing_an_open_network_drops_the_password_rule()
    {
        var (shell, device) = DrawerOpenOnADevice();
        shell.NetworkPassword = "short77";
        Assert.False(shell.UpdateNetworkConfigurationCommand.CanExecute(null));

        shell.NetworkSecurityType = WifiSecurityType.None;

        Assert.Equal(WifiSecurityType.None, device.NetworkConfiguration.SecurityType);
        Assert.Null(shell.NetworkPasswordError);
        Assert.True(shell.UpdateNetworkConfigurationCommand.CanExecute(null));
    }

    [Fact]
    public void Selecting_another_device_shows_that_devices_settings_and_judges_them()
    {
        var (shell, _) = DrawerOpenOnADevice();
        shell.NetworkPassword = "short77";
        Assert.NotNull(shell.NetworkPasswordError);
        var other = new RecordingStreamingDevice("SN-OTHER");
        other.NetworkConfiguration.Ssid = new string('S', 33);
        var changed = new List<string?>();
        ((INotifyPropertyChanged)shell).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        shell.SelectedDevice = other;

        Assert.Contains(nameof(DaqifiViewModel.NetworkSsid), changed);
        Assert.Contains(nameof(DaqifiViewModel.NetworkSsidError), changed);
        Assert.Contains(nameof(DaqifiViewModel.NetworkPasswordError), changed);
        Assert.Equal(other.NetworkConfiguration.Ssid, shell.NetworkSsid);
        Assert.False(shell.UpdateNetworkConfigurationCommand.CanExecute(null));
        // The user edited the first device, not this one (#985).
        Assert.Null(shell.NetworkSsidError);
        Assert.Null(shell.NetworkPasswordError);
    }

    /// <summary>
    /// Issue #985: the device never sends its WiFi password back, so for a WPA network the PASSWORD
    /// box is empty each time the drawer opens. The drawer opened on a red "Enter a password" line
    /// that the user did not cause. The line now waits for an edit; APPLY stays disabled.
    /// </summary>
    [Fact]
    public void A_wpa_network_opens_with_no_rule_line_until_the_user_edits()
    {
        var (shell, device) = DrawerOpenOnADevice();
        device.NetworkConfiguration.Password = string.Empty;
        using var pane = new DevicesPaneViewModel(shell);
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));

        Assert.Null(shell.NetworkPasswordError);
        Assert.Null(shell.NetworkSsidError);
        Assert.False(shell.UpdateNetworkConfigurationCommand.CanExecute(null));

        shell.NetworkPassword = "short77";

        Assert.Equal(
            WifiSettingsRule.DescribePassword("short77", WifiSecurityType.WpaPskPhrase),
            shell.NetworkPasswordError);
        Assert.False(shell.UpdateNetworkConfigurationCommand.CanExecute(null));

        shell.NetworkPassword = "site-passphrase";

        Assert.Null(shell.NetworkPasswordError);
        Assert.True(shell.UpdateNetworkConfigurationCommand.CanExecute(null));
    }

    /// <summary>Issue #985: an edit in an earlier drawer session does not show its line again when
    /// the drawer opens again on the same device.</summary>
    [Fact]
    public void Opening_the_drawer_again_hides_the_rule_line_of_an_earlier_edit()
    {
        var (shell, device) = DrawerOpenOnADevice();
        using var pane = new DevicesPaneViewModel(shell);
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        shell.NetworkPassword = string.Empty;
        Assert.NotNull(shell.NetworkPasswordError);
        pane.CloseSettingsCommand.Execute(null);
        var changed = new List<string?>();
        ((INotifyPropertyChanged)shell).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));

        Assert.Contains(nameof(DaqifiViewModel.NetworkPasswordError), changed);
        Assert.Null(shell.NetworkPasswordError);
        Assert.False(shell.UpdateNetworkConfigurationCommand.CanExecute(null));
    }

    [Theory]
    [MemberData(nameof(RefusedSsids))]
    public async Task Executing_apply_with_a_refused_ssid_sends_nothing_and_does_not_say_applied(string ssid)
    {
        var (shell, device) = DrawerOpenOnADevice();
        device.NetworkConfiguration.Ssid = ssid;

        await shell.UpdateNetworkConfigurationCommand.ExecuteAsync(null);

        Assert.Equal(0, device.UpdateNetworkConfigurationCalls);
        Assert.False(shell.NetworkSettingsApplied);
        Assert.True(shell.HasNetworkSettingsError);
    }

    [Theory]
    [MemberData(nameof(RefusedPasswords))]
    public async Task Executing_apply_with_a_refused_password_sends_nothing_and_does_not_say_applied(string password)
    {
        var (shell, device) = DrawerOpenOnADevice();
        device.NetworkConfiguration.Password = password;

        await shell.UpdateNetworkConfigurationCommand.ExecuteAsync(null);

        Assert.Equal(0, device.UpdateNetworkConfigurationCalls);
        Assert.False(shell.NetworkSettingsApplied);
        Assert.True(shell.HasNetworkSettingsError);
    }

    /// <summary>
    /// Review of PR #907: the shell listens for new WiFi settings on the selected device, and
    /// <c>ConnectionManager</c> keeps that device. A closed shell must stop listening, or the device
    /// keeps it alive and keeps sending it status updates.
    /// </summary>
    [Fact]
    public void A_closed_shell_no_longer_hears_the_device_report_new_settings()
    {
        Daqifi.Desktop.App.InitializeMobile();
        using var harness = new CoreBackedHarness();
        var shell = new DaqifiViewModel(new NullDialogService()) { SelectedDevice = harness.Device };
        var changed = new List<string?>();
        ((INotifyPropertyChanged)shell).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        shell.Dispose();
        changed.Clear();
        harness.Device.NetworkConfiguration = new NetworkConfiguration { Ssid = "Lab B 2.4" };

        Assert.DoesNotContain(nameof(DaqifiViewModel.NetworkSsid), changed);
    }

    /// <summary>
    /// Core will refuse such values itself (daqifi/daqifi-core#992), with an
    /// <see cref="ArgumentException"/>. If its rule and the drawer's ever disagree, the drawer must
    /// show the rule in its own words, not Core's developer text and not "Settings applied".
    /// </summary>
    [Fact]
    public async Task A_value_core_refuses_shows_the_rule_not_the_exception_text()
    {
        var (shell, device) = DrawerOpenOnADevice();
        device.UpdateNetworkConfigurationFailure =
            new ArgumentException("SSID contains a character the device cannot store.", "ssid");

        await shell.UpdateNetworkConfigurationCommand.ExecuteAsync(null);

        Assert.Equal(1, device.UpdateNetworkConfigurationCalls);
        Assert.False(shell.NetworkSettingsApplied);
        Assert.Equal(WifiSettingsRule.RuleText, shell.NetworkSettingsError);
    }

    /// <summary>
    /// The issue's reproduction, end to end: the app's real device wrapper over Core's real
    /// <c>UpdateNetworkConfigurationAsync</c>, with a transport that records the bytes. Unchanged,
    /// the iPhone hotspot name reached the wire as <c>"Sam?s iPhone"</c>, followed by
    /// <c>LAN:SAVE</c> and <c>LAN:APPLY</c>, and the drawer said "Settings applied".
    /// </summary>
    [Fact]
    public async Task An_iphone_hotspot_name_puts_no_lan_command_on_the_wire()
    {
        Daqifi.Desktop.App.InitializeMobile();
        using var harness = new CoreBackedHarness();
        harness.Device.NetworkConfiguration = new NetworkConfiguration
        {
            Mode = WifiMode.ExistingNetwork,
            SecurityType = WifiSecurityType.WpaPskPhrase,
            Ssid = "Sam’s iPhone",
            Password = "site-passphrase",
        };
        var shell = new DaqifiViewModel(new NullDialogService()) { SelectedDevice = harness.Device };

        await shell.UpdateNetworkConfigurationCommand.ExecuteAsync(null).WaitAsync(Timeout);

        Assert.DoesNotContain("LAN", harness.Transport.SentText);
        Assert.False(shell.NetworkSettingsApplied);
        Assert.Equal(WifiSettingsRule.DescribeSsid("Sam’s iPhone"), shell.NetworkSettingsError);
    }

    /// <summary>
    /// Settings the device can take still go out, and the wrapper records the SSID as Core sent it:
    /// untrimmed. It used to record a trimmed copy, which then differed from what the device held.
    /// </summary>
    [Fact]
    public async Task Valid_settings_are_sent_and_the_ssid_is_recorded_as_sent()
    {
        Daqifi.Desktop.App.InitializeMobile();
        using var harness = new CoreBackedHarness();
        harness.Device.NetworkConfiguration = new NetworkConfiguration
        {
            Mode = WifiMode.ExistingNetwork,
            SecurityType = WifiSecurityType.WpaPskPhrase,
            Ssid = "Lab B 2.4 ",
            Password = "site-passphrase",
        };
        var shell = new DaqifiViewModel(new NullDialogService()) { SelectedDevice = harness.Device };

        await shell.UpdateNetworkConfigurationCommand.ExecuteAsync(null).WaitAsync(Timeout);

        Assert.Contains("SYSTem:COMMunicate:LAN:SSID \"Lab B 2.4 \"", harness.Transport.SentText);
        Assert.Contains("SYSTem:COMMunicate:LAN:APPLY", harness.Transport.SentText);
        Assert.Null(shell.NetworkSettingsError);
        Assert.True(shell.NetworkSettingsApplied);
        Assert.Equal("Lab B 2.4 ", harness.Device.Metadata.Ssid);
    }

    /// <summary>A real <see cref="AbstractStreamingDevice"/> over a real Core device and a
    /// capturing transport.</summary>
    private sealed class CoreBackedHarness : IDisposable
    {
        private readonly DaqifiStreamingDevice _core;

        public CoreBackedHarness()
        {
            Transport = new CapturingTransport { IsUsbConnection = true };
            _core = new TestCoreDevice("TestDevice", Transport, NullLogger.Instance);
            _core.Connect();
            Device = new WrapperDevice();
            Device.AttachCoreDevice(_core);
            Assert.True(Device.IsConnected, "Harness device must report itself connected.");
        }

        public CapturingTransport Transport { get; }

        public WrapperDevice Device { get; }

        public void Dispose()
        {
            Transport.CloseStream();
            _core.Dispose();
        }
    }

    private sealed class WrapperDevice : AbstractStreamingDevice
    {
        public override ConnectionType ConnectionType => ConnectionType.Usb;

        public void AttachCoreDevice(DaqifiStreamingDevice core) => CoreDevice = core;
    }
}
