using System.Net;
using System.Xml.Linq;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Models;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1270: a new Nyquist makes its own WiFi network, and the phone app never said so. The Live
/// Graph card now shows the steps until a WiFi device has connected, and it follows a scan. The
/// layout (portrait, landscape, 1.3x text, Android and iPhone) is checked by AvaloniaCapture
/// (<c>CheckFirstUseGuide</c>); a scan that finds nothing, by <see cref="MobileShellWiFiDiscoveryTests"/>.
/// </summary>
/// <remarks>
/// In the <c>ConnectionManager</c> singleton collection because a connect registers the device there.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileFirstUseGuideTests : IDisposable
{
    private const string View = "Daqifi.Avalonia/Views/MobileShellView.axaml";

    private readonly Action? _openBefore = WifiSettings.Open;
    private readonly MobileShellViewModel _shell = new() { StreamingFrequencyMemory = TestSettings.Private(), ChannelSets = new() };

    public MobileFirstUseGuideTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _shell.PostToUiThread = action => action();
    }

    public void Dispose()
    {
        _shell.Dispose();
        WifiSettings.Open = _openBefore;
    }

    private void RememberADevice() => _shell.StreamingFrequencyMemory.RememberRecentWifiDevice(
        new RecentWifiDevice("SHELL-1270", "Nyquist 1", "192.168.1.30", 9760, DateTime.UtcNow));

    private MobileDeviceItem FoundDevice() =>
        new(_shell, new DeviceInfo { Name = "Bench", IpAddress = IPAddress.Loopback, Port = 9760 }, "Bench");

    [Fact]
    public void The_first_start_shows_the_steps()
    {
        Assert.True(_shell.IsFirstUse);
        Assert.True(_shell.ShowFirstUseGuide);
        Assert.Equal("CONNECT A NEW NYQUIST", _shell.PlotPlaceholderTitle);
    }

    /// <summary>The steps name the network, in words that are correct on an iPhone and on Android.</summary>
    [Fact]
    public void The_steps_name_the_network_of_a_new_device()
    {
        var steps = XDocument.Parse(BindingFacts.Source(View)).Descendants()
            .Where(e => (string?)e.Attribute("Classes") == "step")
            .Select(e => (string?)e.Attribute("Text"))
            .ToList();

        Assert.Equal(
            ["Switch the Nyquist on.", "In WiFi settings, join the network that starts with DAQiFi.", "Come back and tap Scan."],
            steps);
    }

    [Fact]
    public void A_user_whose_device_connected_before_gets_the_short_text()
    {
        RememberADevice();

        Assert.False(_shell.IsFirstUse);
        Assert.False(_shell.ShowFirstUseGuide);
        Assert.Equal("NO DEVICE CONNECTED", _shell.PlotPlaceholderTitle);
        Assert.Equal(MobileShellViewModel.NoDevicePlotDetail, _shell.PlotPlaceholderDetail);
    }

    /// <summary>The binding re-reads the state on the disconnect, so the steps do not come back.</summary>
    [Fact]
    public void The_steps_do_not_come_back_after_the_first_connection()
    {
        var device = new ShellTestDevice("DAQiFi-TEST") { IpAddress = "192.168.1.30" };
        device.AdoptInto(_shell);
        Assert.False(_shell.ShowFirstUseGuide);
        RememberADevice();

        var raised = Raised(() => _shell.DisconnectCommand.Execute(null));

        Assert.False(_shell.IsConnected);
        Assert.False(_shell.ShowFirstUseGuide);
        Assert.Contains(nameof(MobileShellViewModel.IsFirstUse), raised);
        Assert.Contains(nameof(MobileShellViewModel.ShowFirstUseGuide), raised);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_scan_shows_its_progress_in_the_card(bool known)
    {
        if (known) { RememberADevice(); }

        var raised = Raised(() => _shell.IsScanning = true);

        Assert.False(_shell.ShowFirstUseGuide);
        Assert.Equal("LOOKING FOR DEVICES", _shell.PlotPlaceholderTitle);
        Assert.Equal("This takes up to 30 seconds.", _shell.PlotPlaceholderDetail);
        Assert.Equal("mdi-wifi", _shell.PlotPlaceholderIcon);
        foreach (var name in new[]
                 {
                     nameof(MobileShellViewModel.ShowFirstUseGuide), nameof(MobileShellViewModel.PlotPlaceholderTitle),
                     nameof(MobileShellViewModel.PlotPlaceholderDetail), nameof(MobileShellViewModel.PlotPlaceholderIcon),
                 })
        {
            Assert.Contains(name, raised);
        }
    }

    [Fact]
    public void A_listed_device_replaces_the_steps_with_what_to_tap()
    {
        var raised = Raised(() => _shell.Devices.Add(FoundDevice()));

        Assert.False(_shell.ShowFirstUseGuide);
        Assert.Equal("Tap your device in the list to connect.", _shell.PlotPlaceholderDetail);
        Assert.Contains(nameof(MobileShellViewModel.IsFirstUse), raised);
        Assert.Contains(nameof(MobileShellViewModel.ShowFirstUseGuide), raised);
        Assert.Contains(nameof(MobileShellViewModel.PlotPlaceholderDetail), raised);
    }

    /// <summary>"NO DEVICE FOUND" is about the last scan: a connection ends it.</summary>
    [Fact]
    public void A_connection_clears_the_empty_scan_result()
    {
        RememberADevice();
        _shell.ScanFoundNothing = true;
        Assert.Equal("NO DEVICE FOUND", _shell.PlotPlaceholderTitle);

        new ShellTestDevice("DAQiFi-TEST") { IpAddress = "192.168.1.30" }.AdoptInto(_shell);
        _shell.DisconnectCommand.Execute(null);

        Assert.Equal("NO DEVICE CONNECTED", _shell.PlotPlaceholderTitle);
    }

    // ---- Open WiFi settings ---------------------------------------------------------------------

    /// <summary>iOS lets an app open only its own page in Settings, so its head sets no opener.</summary>
    [Fact]
    public void The_WiFi_settings_button_shows_only_where_the_phone_can_open_them()
    {
        BindingFacts.AssertBinds(View, "IsVisible=\"{Binding CanOpenWifiSettings}\"");
        BindingFacts.AssertBinds(View, "Command=\"{Binding OpenWifiSettingsCommand}\"");

        WifiSettings.Open = null;
        Assert.False(_shell.CanOpenWifiSettings);
        WifiSettings.Open = () => { };
        Assert.True(_shell.CanOpenWifiSettings);

        Assert.DoesNotContain("WifiSettings.Open", BindingFacts.Source("Daqifi.Avalonia.iOS/AppDelegate.cs"), StringComparison.Ordinal);
    }

    /// <summary>The view reads the button's visibility once, when Avalonia builds it in base.OnCreate (#460).</summary>
    [Fact]
    public void Android_sets_the_opener_before_the_view_exists()
    {
        var code = BindingFacts.CodeOnly(BindingFacts.Source("Daqifi.Avalonia.Android/MainApplication.cs"));

        var set = code.IndexOf("WifiSettings.Open =", StringComparison.Ordinal);
        Assert.True(set >= 0, "The Android head sets no WiFi settings opener.");
        Assert.True(set < code.IndexOf("base.OnCreate()", StringComparison.Ordinal), "The opener is set after the view exists.");
    }

    [Fact]
    public void The_button_opens_the_settings_and_leaves_the_status()
    {
        var opened = 0;
        WifiSettings.Open = () => opened++;
        var before = _shell.Status;

        _shell.OpenWifiSettingsCommand.Execute(null);

        Assert.Equal(1, opened);
        Assert.Equal(before, _shell.Status);
    }

    [Fact]
    public void A_phone_that_does_not_open_the_settings_says_so()
    {
        WifiSettings.Open = () => throw new InvalidOperationException("no activity");

        _shell.OpenWifiSettingsCommand.Execute(null);

        Assert.Equal("The WiFi settings did not open. Open them from your home screen.", _shell.Status);
    }

    private List<string?> Raised(Action action)
    {
        var names = new List<string?>();
        _shell.PropertyChanged += (_, e) => names.Add(e.PropertyName);
        action();
        return names;
    }
}
