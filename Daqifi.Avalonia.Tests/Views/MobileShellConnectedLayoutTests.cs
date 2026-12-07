using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #799: while a device is connected, the phone kept the "Or connect by IP" row (and, on
/// Android, the USB connect button) on screen. The phone holds one device (#761), so a second
/// connect has no use, and in portrait the row took about 230 px from the live plot. These pin the
/// visibility gates in <c>MobileShellView.axaml</c>, which no build check sees (a gate that is lost
/// leaves <c>IsVisible</c> at its default, true).
/// </summary>
/// <remarks>
/// The markup is parsed, not searched: the comments in the view name the same members.
/// </remarks>
public class MobileShellConnectedLayoutTests
{
    private const string View = "Daqifi.Avalonia/Views/MobileShellView.axaml";
    private const string WhileDisconnected = "{Binding !IsConnected}";

    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XElement Root() =>
        XDocument.Parse(BindingFacts.Source(View)).Root
        ?? throw new InvalidOperationException($"{View} has no root element.");

    private static XElement Named(XElement root, string name) =>
        root.Descendants().Single(element => element.Attribute(Xaml + "Name")?.Value == name);

    /// <summary>The elements from <paramref name="element"/> up to the root, nearest first.</summary>
    private static IEnumerable<XElement> SelfAndAncestors(XElement element) =>
        new[] { element }.Concat(element.Ancestors());

    [Theory]
    [InlineData("Text", "{Binding ManualIp}")]
    [InlineData("Text", "{Binding ManualPort}")]
    [InlineData("Command", "{Binding ManualConnectCommand}")]
    [InlineData("Text", "Or connect by IP (data port 9760):")]
    public void The_connect_by_ip_row_is_inside_the_panel_that_hides_while_connected(string attribute, string value)
    {
        var root = Root();
        var row = Named(root, "ManualConnectRow");

        Assert.Equal(WhileDisconnected, row.Attribute("IsVisible")?.Value);
        Assert.Contains(row.Descendants(), element => element.Attribute(attribute)?.Value == value);
    }

    [Fact]
    public void The_usb_connect_button_hides_while_connected_and_where_there_is_no_usb_host()
    {
        var button = Named(Root(), "UsbConnectButton");

        Assert.Equal("{Binding ConnectUsbCommand}", button.Attribute("Command")?.Value);
        Assert.Equal(WhileDisconnected, button.Attribute("IsVisible")?.Value);
        Assert.Equal("{Binding IsUsbAvailable}", button.Parent?.Attribute("IsVisible")?.Value);
    }

    /// <summary>
    /// The status stays while connected: it says what streams, and why a stream stopped. Only the
    /// connect controls go.
    /// </summary>
    [Fact]
    public void The_status_line_is_not_hidden_with_the_connect_row()
    {
        var status = Root().Descendants()
            .Single(element => element.Attribute("Text")?.Value == "{Binding Status}");

        Assert.DoesNotContain(
            SelfAndAncestors(status),
            element => element.Attribute("IsVisible")?.Value?.Contains("IsConnected", StringComparison.Ordinal) == true);
    }
}
