using System.Xml.Linq;
using Avalonia.Interactivity;
using Daqifi.Avalonia.Views.Mobile;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #819: on the phone, Logged Data → DEVICE LOGS with no device showed an empty device picker,
/// Refresh and Import all buttons that did nothing, and an amber box that named the transport and had
/// no way to connect. It now shows a neutral empty state with one "Connect a device" button, which
/// goes to the connect controls on Live Graph. With a device, the pane does not change.
/// </summary>
public class DeviceLogsMobileViewNoDeviceTests
{
    private const string View = "Daqifi.Avalonia/Views/Mobile/DeviceLogsMobileView.axaml";

    /// <summary>
    /// With no device the pane shows the empty state and nothing else that needs a device: the device
    /// picker card and the Refresh / Import all row are gated on a device in the list, and the empty
    /// state on none. The compiler checks the member path; it does not check which element a gate is
    /// on, and a lost gate leaves <c>IsVisible</c> at its default, <c>true</c> — which is the defect:
    /// an empty picker and two dead buttons on top of the empty state.
    /// </summary>
    [Theory]
    [InlineData("ConnectDeviceButtonDeviceLogs", "{Binding !ConnectedDevices.Count}")]
    [InlineData(DevicePicker, "{Binding !!ConnectedDevices.Count}")]
    [InlineData(RefreshButton, "{Binding !!ConnectedDevices.Count}")]
    [InlineData(ImportAllButton, "{Binding !!ConnectedDevices.Count}")]
    public void Each_part_is_gated_on_whether_a_device_is_connected(string part, string gate)
    {
        var gated = Find(part).AncestorsAndSelf()
            .FirstOrDefault(element => element.Attribute("IsVisible") is not null);

        Assert.True(gated is not null, $"{View}: nothing from '{part}' up to the root sets IsVisible, " +
                                       "so it shows with or without a device.");
        Assert.Equal(gate, gated!.Attribute("IsVisible")!.Value);
    }

    /// <summary>
    /// The empty state has one action, and it goes somewhere: the button calls the handler that
    /// raises <see cref="DeviceLogsMobileView.ConnectDeviceRequestedEvent"/>. The event must bubble,
    /// or it never reaches <c>MobileMainView</c>, which shows Live Graph. The step from the click to
    /// Live Graph runs in the real shell in the capture harness
    /// (<c>CheckDeviceLogsConnectGoesToLiveGraph</c>), because this project builds no controls.
    /// </summary>
    [Fact]
    public void The_connect_button_raises_a_bubbling_request_to_the_shell()
    {
        var button = Find("ConnectDeviceButtonDeviceLogs");
        Assert.Equal("Connect a device", button.Attribute("Content")?.Value);
        Assert.Equal("OnConnectDevice", button.Attribute("Click")?.Value);

        Assert.Equal(RoutingStrategies.Bubble, DeviceLogsMobileView.ConnectDeviceRequestedEvent.RoutingStrategies);
        Assert.Contains(
            "AddHandler(Mobile.DeviceLogsMobileView.ConnectDeviceRequestedEvent, (_, _) => ShowStream());",
            BindingFacts.Source("Daqifi.Avalonia/Views/MobileMainView.axaml.cs"),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The text the user reads names no protocol. The old box said "Wi-Fi/TCP link"; a new user does
    /// not need the word TCP to connect a device. Parsed, so the comments may still say it.
    /// </summary>
    [Fact]
    public void No_visible_text_names_TCP()
    {
        var texts = Root().Descendants()
            .SelectMany(element => element.Attributes())
            .Where(attribute => attribute.Name.LocalName is "Text" or "Content")
            .Select(attribute => attribute.Value)
            .Where(value => value.Contains("TCP", StringComparison.Ordinal))
            .ToList();

        Assert.True(texts.Count == 0, $"{View}: visible text names TCP: {string.Join(" | ", texts)}");
    }

    private const string DevicePicker = "{Binding ConnectedDevices}";
    private const string RefreshButton = "{Binding RefreshFilesCommand}";
    private const string ImportAllButton = "{Binding ImportAllFilesCommand}";

    private static XElement Root() => XDocument.Parse(BindingFacts.Source(View)).Root!;

    /// <summary>
    /// The element a test means: by automation id, or by the binding it alone carries (the picker's
    /// ItemsSource, each button's Command), so a test does not depend on names added only for it.
    /// </summary>
    private static XElement Find(string part) =>
        Assert.Single(Root().Descendants(), element => element.Attributes().Any(attribute =>
            (attribute.Name.LocalName is "AutomationProperties.AutomationId" or "ItemsSource" or "Command")
            && attribute.Value == part));
}
