using System.Xml.Linq;
using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1232: on the Galaxy A16 in landscape at 1.3x text, Profiles was below the bottom of the
/// side rail and the rail's scroll bar was on the Live Graph label. The rail is now compact when
/// its tabs do not fit, and its scroll bar is hidden. The fit itself is measured headless by the
/// capture harness (rail-fits-landscape); these pin the rule and the markup a build cannot see.
/// </summary>
public class MobileRailFitTests
{
    private const string View = "Daqifi.Avalonia/Views/MobileMainView.axaml";
    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XElement Root() =>
        XDocument.Parse(BindingFacts.Source(View)).Root
        ?? throw new InvalidOperationException($"{View} has no root element.");

    /// <summary>
    /// The rail heights are the headless ones under the status bar: 321 px on the A16 (820 x 360),
    /// 297 px on a 360 dp phone (780 x 336), and a tablet in landscape.
    /// </summary>
    [Theory]
    [InlineData(321, 1.0, false)]   // A16 at the designed size: as before (#1232 asks no change)
    [InlineData(321, 1.3, true)]    // A16 at 1.3x: the issue
    [InlineData(297, 1.0, true)]    // a 360 dp phone: 308 px of tabs did not fit at 1.0x either
    [InlineData(700, 1.3, false)]   // a tablet keeps the roomy tabs at any text size
    [InlineData(321, 0.85, false)]  // a small system font is drawn at the designed size
    public void The_rail_is_compact_only_when_its_tabs_do_not_fit(double railHeight, double scale, bool compact) =>
        Assert.Equal(compact, MobileMainView.CompactsRail(railHeight, scale));

    /// <summary>The scroll bar of an 88 px rail covers its labels, so it must not show.</summary>
    [Fact]
    public void The_rail_scroll_bar_is_hidden()
    {
        var scroll = Assert.Single(Root().Descendants(Avalonia + "ScrollViewer"),
            e => (string?)e.Attribute(X + "Name") == "RailScroll");
        Assert.Equal("Hidden", (string?)scroll.Attribute("VerticalScrollBarVisibility"));
    }

    /// <summary>The compact class must make the space around each tab's icon and label smaller.</summary>
    [Fact]
    public void The_compact_rail_has_less_space_around_each_tab()
    {
        var styles = Root().Descendants(Avalonia + "Style").ToList();
        string Margin(string selector) => (string)Assert.Single(
            Assert.Single(styles, s => (string?)s.Attribute("Selector") == selector).Elements(Avalonia + "Setter"),
            s => (string?)s.Attribute("Property") == "Margin").Attribute("Value")!;

        Assert.Equal("0,8", Margin("Border#SideNav.compact Button.rail /template/ ContentPresenter"));
        Assert.Equal("0,2,0,0", Margin("Border#SideNav.compact Button.rail TextBlock.railLabel"));
        Assert.Equal("0,6,0,0", Margin("Button.rail TextBlock.railLabel"));
    }
}
