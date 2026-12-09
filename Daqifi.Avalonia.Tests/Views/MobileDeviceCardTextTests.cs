using System.Net;
using System.Xml.Linq;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #867: on a 384 dp phone the found-device card cut "tap to connect" at its right edge with no
/// ellipsis, and the status lines said "device(s)" and "channel(s)".
/// </summary>
public sealed class MobileDeviceCardTextTests
{
    private const string ViewPath = "Daqifi.Avalonia/Views/MobileShellView.axaml";

    private static MobileDeviceItem Card(int port, string? friendlyName = null) => new(new MobileShellViewModel(), new DeviceInfo
    {
        Name = "DAQiFi-95AC",
        SerialNumber = "9090539562006014104",
        IpAddress = IPAddress.Parse("192.168.1.30"),
        Port = port,
        Type = DeviceType.Nyquist1,
        ConnectionType = ConnectionType.Wifi,
        FriendlyName = friendlyName,
    }, "key");

    /// <summary>
    /// daqifi-core#1092: the discovery reply gives the friendly name, so the card shows the name the
    /// device has after it connects. With no friendly name the card shows the type and the serial tail.
    /// </summary>
    [Theory]
    [InlineData("Bench Nq1", "Bench Nq1")]
    [InlineData(null, "Nyquist 1 E898")]
    public void The_card_title_is_the_friendly_name_from_discovery(string? friendlyName, string expected)
    {
        Assert.Equal(expected, Card(9760, friendlyName).Name);
    }

    /// <summary>
    /// The grey line is the address only. The default data port is noise on the card; a port the
    /// board advertises in its place is not, because the connect uses it.
    /// </summary>
    [Theory]
    [InlineData(9760, "DAQiFi-95AC · 192.168.1.30")]
    [InlineData(9761, "DAQiFi-95AC · 192.168.1.30:9761")]
    public void The_grey_line_is_the_address_without_the_default_port(int port, string expected)
    {
        Assert.Equal(expected, Card(port).Detail);
    }

    /// <summary>
    /// The call to action is its own element, outside the line that can be cut, and both text lines
    /// end with an ellipsis instead of at the card edge.
    /// </summary>
    [Fact]
    public void The_card_shows_Connect_apart_from_the_lines_that_can_be_cut()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var card = XDocument.Parse(BindingFacts.Source(ViewPath)).Descendants()
            .Single(e => e.Name.LocalName == "DataTemplate"
                         && e.Attribute(x + "DataType")?.Value == "views:MobileDeviceItem");
        var textBlocks = card.Descendants().Where(e => e.Name.LocalName == "TextBlock").ToList();

        foreach (var binding in new[] { "{Binding Name}", "{Binding Detail}" })
        {
            var line = textBlocks.Single(e => e.Attribute("Text")?.Value == binding);
            Assert.Equal("CharacterEllipsis", line.Attribute("TextTrimming")?.Value);
        }

        var callToAction = textBlocks.Single(e => e.Attribute("Text")?.Value == "Connect");
        var cutLines = textBlocks.Single(e => e.Attribute("Text")?.Value == "{Binding Detail}").Parent!;
        Assert.DoesNotContain(callToAction, cutLines.Descendants());
        Assert.Null(callToAction.Attribute("TextTrimming"));
    }

    [Theory]
    [InlineData(0, "device", "0 devices")]
    [InlineData(1, "device", "1 device")]
    [InlineData(2, "device", "2 devices")]
    [InlineData(1, "channel", "1 channel")]
    [InlineData(16, "channel", "16 channels")]
    public void A_count_takes_the_singular_only_for_one(int count, string noun, string expected)
    {
        Assert.Equal(expected, MobileShellViewModel.CountOf(count, noun));
    }
}
