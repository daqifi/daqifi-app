using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #988: before a device connects, the desktop empty states named the connect action three
/// ways or not at all, had three titles for one state, and spelled WiFi two ways. Each screen that
/// needs a device now says NO DEVICE CONNECTED, says "over USB or WiFi", and has one CONNECT A DEVICE
/// button that opens the connection dialog. That the two window-bound commands find the shell at run
/// time is checked by AvaloniaCapture (<c>RequireOpensConnectionDialog</c>), because these tests build
/// no window.
/// </summary>
public class DesktopEmptyStateWordingTests
{
    private const string LiveGraph = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/LiveGraphPane.axaml";
    private const string Channels = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml";
    private const string Devices = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/DevicesPanePrototype.axaml";
    private const string DeviceLogs = "Daqifi.Avalonia/Daqifi.Desktop/View/DeviceLogsView.axaml";
    private const string Profiles = "Daqifi.Avalonia/Daqifi.Desktop/View/ProfilesPane.axaml";

    private const string ShellCommand =
        "{Binding $parent[Window].((vm:DaqifiViewModel)DataContext).ShowConnectionDialogCommand}";

    private static XElement Root(string view) => XDocument.Parse(BindingFacts.Source(view)).Root!;

    private static XElement WithAutomationId(XElement root, string id) => Assert.Single(
        root.Descendants(),
        e => (string?)e.Attribute("AutomationProperties.AutomationId") == id);

    [Theory]
    [InlineData(LiveGraph, "ConnectDeviceButtonLiveGraph", "{Binding ShowConnectionDialogCommand}")]
    [InlineData(Channels, "ConnectDeviceButtonChannels", ShellCommand)]
    [InlineData(Devices, "AddDeviceButtonEmpty", "{Binding AddDeviceCommand}")]
    [InlineData(DeviceLogs, "ConnectDeviceButtonDeviceLogs", ShellCommand)]
    public void Each_no_device_state_has_one_title_one_spelling_and_one_connect_button(
        string view, string buttonId, string command)
    {
        var button = WithAutomationId(Root(view), buttonId);
        Assert.Equal("CONNECT A DEVICE", (string?)button.Attribute("Content"));
        Assert.Equal(command, (string?)button.Attribute("Command"));

        var texts = button.Parent!.Elements()
            .Where(e => e.Name.LocalName == "TextBlock")
            .Select(e => (string?)e.Attribute("Text"))
            .ToList();
        Assert.Equal("NO DEVICE CONNECTED", texts[0]);
        Assert.StartsWith("Connect a DAQiFi device over USB or WiFi to ", texts[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(LiveGraph)]
    [InlineData(Channels)]
    [InlineData(Devices)]
    [InlineData(DeviceLogs)]
    [InlineData(Profiles)]
    public void No_text_on_these_screens_spells_WiFi_with_a_hyphen(string view)
    {
        var texts = Root(view).Descendants()
            .Select(e => (string?)e.Attribute("Text") ?? (string?)e.Attribute("Content"))
            .Where(text => text is not null);
        Assert.DoesNotContain(texts, text => text!.Contains("Wi-Fi", StringComparison.Ordinal));
    }

    /// <summary>
    /// With no device, DEVICE LOGS showed an empty device picker, REFRESH and IMPORT ALL above its
    /// empty state. The row now shows only with a device in the list.
    /// </summary>
    [Fact]
    public void The_device_logs_picker_row_shows_only_with_a_device()
    {
        var row = WithAutomationId(Root(DeviceLogs), "DeviceLogsDeviceRow");
        Assert.Equal("{Binding !!ConnectedDevices.Count}", (string?)row.Attribute("IsVisible"));
        Assert.Contains(row.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "RefreshSdCardFilesButton");
        Assert.Contains(row.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "ImportAllSdCardFilesButton");
    }

    /// <summary>
    /// The Profiles empty state showed + ADD PROFILE twice: in its center and in its footer.
    /// </summary>
    [Fact]
    public void The_profiles_empty_state_has_one_add_profile_button()
    {
        var empty = Assert.Single(
            Root(Profiles).Descendants(),
            e => (string?)e.Attribute("IsVisible") == "{Binding !HasProfiles}");
        var add = Assert.Single(
            empty.Descendants(),
            e => e.Name.LocalName == "Button" && (string?)e.Attribute("Content") == "+ ADD PROFILE");
        Assert.Equal("AddProfileButtonEmpty", (string?)add.Attribute("AutomationProperties.AutomationId"));
    }
}
