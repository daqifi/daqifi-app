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
    /// The status stays while connected: it says what streams, and why a stream did not start or
    /// stopped. Only the connect controls go. Before a stream it is under the Start button and not
    /// at the end of the page (#1387). One selector shows the one and hides the other, so that the
    /// status always shows one time. The capture harness measures it (<c>phone-status-in-view</c>).
    /// </summary>
    [Fact]
    public void The_status_shows_one_time_while_connected()
    {
        const string underStart = "Border.shellRoot.statusUnderStart ";
        var root = Root();
        var lines = root.Descendants()
            .Where(element => element.Attribute("Text")?.Value == "{Binding Status}").ToList();
        Assert.Equal(["startStatus", "status"], lines.Select(line => line.Attribute("Classes")?.Value));
        Assert.All(lines, line => Assert.DoesNotContain(
            SelfAndAncestors(line),
            element => element.Attribute("IsVisible")?.Value?.Contains("IsConnected", StringComparison.Ordinal) == true));

        string? Visible(string selector) => root.Descendants()
            .Single(element => element.Name.LocalName == "Style" && element.Attribute("Selector")?.Value == selector)
            .Elements().Single(setter => setter.Attribute("Property")?.Value == "IsVisible").Attribute("Value")?.Value;
        Assert.Equal("False", Visible("TextBlock.startStatus"));
        Assert.Equal("True", Visible(underStart + "TextBlock.startStatus"));
        Assert.Contains(lines[1].Ancestors(), element => element.Attribute("Classes")?.Value == "belowPlot");
        Assert.Equal("False", Visible(underStart + "Grid.belowPlot"));
    }

    /// <summary>
    /// #984: the page scroll bar was drawn on the right edge of the device card, the stream button
    /// and the channel card. The bar is at the ScrollViewer's right edge, so the side margins must
    /// be the ScrollViewer's Padding (inside it), and no style may give the shell's Border a side
    /// padding (which put the ScrollViewer's edge, and so the bar, on the cards).
    /// </summary>
    [Fact]
    public void The_side_margins_are_inside_the_page_scroll_viewer()
    {
        var root = Root();
        var scroller = root.Descendants()
            .Single(element => element.Name.LocalName == "ScrollViewer"
                && element.Parent?.Attribute("Classes")?.Value == "shellRoot");
        // In styles, because a small window has smaller margins (#1302). A local value beats both.
        Assert.Equal("ShellScroll", scroller.Attributes().Single(attribute => attribute.Name.LocalName == "Name").Value);
        Assert.Null(scroller.Attribute("Padding"));
        string? ScrollerPadding(string selector) => root.Descendants()
            .Single(element => element.Name.LocalName == "Style" && element.Attribute("Selector")?.Value == selector)
            .Elements().Single(setter => setter.Attribute("Property")?.Value == "Padding").Attribute("Value")?.Value;
        Assert.Equal("20,0", ScrollerPadding("ScrollViewer#ShellScroll"));
        Assert.Equal("12,0", ScrollerPadding("views|MobileShellView.tight ScrollViewer#ShellScroll"));

        var shellPaddings = root.Descendants()
            .Where(element => element.Name.LocalName == "Style"
                && element.Attribute("Selector")?.Value.Contains("Border.shellRoot", StringComparison.Ordinal) == true)
            .SelectMany(style => style.Elements())
            .Where(setter => setter.Attribute("Property")?.Value == "Padding")
            .Select(setter => setter.Attribute("Value")!.Value)
            .ToList();
        Assert.NotEmpty(shellPaddings);
        Assert.All(shellPaddings, padding =>
        {
            var sides = padding.Split(',');
            Assert.True(sides.Length == 4 && sides[0] == "0" && sides[2] == "0",
                $"A Border.shellRoot style sets Padding=\"{padding}\": a side padding there puts the scroll bar on the cards.");
        });
    }
}
