using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device.Firmware;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device.Firmware;

/// <summary>
/// Pins the options the WiFi-module flash runs with, from
/// <see cref="FirmwareUpdateCoordinator.CreateWifiOptions"/>.
/// </summary>
public class WifiFlashOptionsTests
{
    /// <summary>
    /// Core 1.10.0 enters the USB-to-WINC bridge in its prep step (daqifi-core#877). With the
    /// bridge up, firmware v3.9.0 is in USB transparent mode and forwards every byte to the WINC
    /// without parsing it. A callback that writes SCPI at the "Power cycle WINC" prompt therefore
    /// puts ASCII onto the flash tool's programming link (review of PR #582). Core's documentation
    /// for the option says to leave it unset.
    /// </summary>
    [Fact]
    public void The_app_sends_nothing_at_the_WINC_prompt()
    {
        var options = FirmwareUpdateCoordinator.CreateWifiOptions("COM7");

        Assert.Null(options.WifiBridgeActivationCallback);
    }

    /// <summary>
    /// Core 2.1.0 confirms the bridge by reading the device back (daqifi-core#879), so the app
    /// keeps Core's bridge timing, and the tool arguments are Core's default template. That
    /// template asks for <c>/v {version}</c>, which the flash fills from
    /// <see cref="WifiUpdateOptions.FirmwareVersion"/> (daqifi-core#1113). The arguments that
    /// reach the tool are pinned in <see cref="WifiBridgeEntryTransportTests"/>.
    /// </summary>
    [Fact]
    public void The_bridge_timing_and_the_tool_arguments_are_Cores()
    {
        var options = FirmwareUpdateCoordinator.CreateWifiOptions("COM7");
        var defaults = new FirmwareUpdateServiceOptions();

        Assert.Equal("COM7", options.WifiPortOverride);
        Assert.Equal(defaults.PostWifiBridgeEntryDelay, options.PostWifiBridgeEntryDelay);
        Assert.Equal(defaults.PostWifiFirmwareModeDelay, options.PostWifiFirmwareModeDelay);
        Assert.Equal(defaults.WifiBridgeConfirmationTimeout, options.WifiBridgeConfirmationTimeout);
        Assert.Equal(defaults.WifiFlashToolArgumentsTemplate, options.WifiFlashToolArgumentsTemplate);
        Assert.Contains("/v {version}", options.WifiFlashToolArgumentsTemplate);
    }

    /// <summary>
    /// The PIC32 bootloader can keep its HID endpoint busy for more than 10 s during a late erase,
    /// which failed the flash before the app widened both timeouts to 30 s (issue #575). Core 2.1.0
    /// owns those values (daqifi-core#1112): its default read timeout and its PIC32 transport.
    /// </summary>
    [Fact]
    public void The_bootloader_read_timeout_is_30_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), new FirmwareUpdateServiceOptions().BootloaderResponseTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), FirmwareUpdateCoordinator.CreateWifiOptions("COM7").BootloaderResponseTimeout);
    }

    /// <summary>
    /// The transport every PIC32 flash and every bootloader hold uses: 30 s for reads and writes,
    /// and an exclusive open so a stray frame from another opener cannot reach a bootloader whose
    /// CRC check is off.
    /// </summary>
    [Fact]
    public void The_bootloader_transport_has_30_second_timeouts_and_an_exclusive_open()
    {
        using var transport = Daqifi.Core.Communication.Transport.HidTransport.ForPic32Bootloader();

        Assert.Equal(TimeSpan.FromSeconds(30), transport.ReadTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), transport.WriteTimeout);
        Assert.True(transport.ExclusiveAccess);
    }
}
