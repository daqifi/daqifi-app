using System.Xml.Linq;
using Daqifi.Avalonia.Views.Mobile;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1021: on a phone in landscape, the Logged Data session viewer gave the plot about 11% of
/// the screen height. The pivot strip, the title and two rows of channel chips took the rest. On a
/// wide view the plot now has the full height of the viewer, the title and the chips are in a
/// column at its right, and the pivot strip is hidden while a session is open. The layout itself is
/// checked by the capture harness (session-plot-height-landscape); these pin the parts a build
/// cannot see: the styles that move the parts, the local values that would beat them, and when the
/// strip hides.
/// </summary>
/// <remarks>The markup is parsed, not searched: the comments in the view name the same classes.</remarks>
public class MobileLandscapeSessionViewerLayoutTests
{
    private const string View = "Daqifi.Avalonia/Views/Mobile/LoggedSessionsMobileView.axaml";
    private const string Wide = "mobile|LoggedSessionsMobileView.wide ";

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";

    private static XElement Root() =>
        XDocument.Parse(BindingFacts.Source(View)).Root
        ?? throw new InvalidOperationException($"{View} has no root element.");

    private static XElement WithClass(XElement root, string element, string cssClass) =>
        Assert.Single(
            root.Descendants(Avalonia + element),
            e => ((string?)e.Attribute("Classes"))?.Split(' ').Contains(cssClass) == true);

    private static string? Setter(XElement root, string selector, string property) =>
        Assert.Single(root.Descendants(Avalonia + "Style"), s => (string?)s.Attribute("Selector") == selector)
            .Elements(Avalonia + "Setter")
            .Where(s => (string?)s.Attribute("Property") == property)
            .Select(s => (string?)s.Attribute("Value"))
            .SingleOrDefault();

    [Theory]
    [InlineData("Panel.viewerPlot", "Grid.Row", "0")]
    [InlineData("Panel.viewerPlot", "Grid.RowSpan", "3")]
    [InlineData("Panel.viewerPlot", "Grid.ColumnSpan", "1")]
    [InlineData("Grid.viewerHeader", "Grid.Column", "1")]
    [InlineData("Grid.viewerHeader", "Grid.ColumnSpan", "1")]
    [InlineData("ScrollViewer.viewerLegend", "Grid.Row", "2")]
    [InlineData("ScrollViewer.viewerLegend", "Grid.Column", "1")]
    [InlineData("ScrollViewer.viewerLegend", "Grid.ColumnSpan", "1")]
    [InlineData("ScrollViewer.viewerLegend", "HorizontalScrollBarVisibility", "Auto")]
    [InlineData("ScrollViewer.viewerLegend", "VerticalScrollBarVisibility", "Disabled")]
    [InlineData("ScrollViewer.viewerLegend WrapPanel", "Orientation", "Vertical")]
    public void A_wide_viewer_gives_the_plot_the_full_height_and_puts_the_rest_at_its_side(
        string target, string property, string value) =>
        Assert.Equal(value, Setter(Root(), Wide + target, property));

    /// <summary>
    /// The wide styles need a second column, and in portrait every part must span both columns,
    /// or portrait changes too.
    /// </summary>
    [Fact]
    public void The_viewer_grid_has_a_side_column_that_portrait_does_not_use()
    {
        var root = Root();
        var body = WithClass(root, "Grid", "viewerBody");

        Assert.Equal("*,Auto", (string?)body.Attribute("ColumnDefinitions"));
        Assert.Equal("Auto,Auto,*", (string?)body.Attribute("RowDefinitions"));
        Assert.Same(body, WithClass(root, "Grid", "viewerHeader").Parent);
        Assert.Same(body, WithClass(root, "ScrollViewer", "viewerLegend").Parent);
        Assert.Same(body, WithClass(root, "Panel", "viewerPlot").Parent);
        Assert.Equal("2", Setter(root, "Grid.viewerHeader", "Grid.ColumnSpan"));
        Assert.Equal("2", Setter(root, "ScrollViewer.viewerLegend", "Grid.ColumnSpan"));
        Assert.Equal("2", Setter(root, "Panel.viewerPlot", "Grid.ColumnSpan"));
    }

    /// <summary>A local value beats every style, so none of these may be set on the element.</summary>
    [Theory]
    [InlineData("Grid", "viewerBody", "Margin")]
    [InlineData("Grid", "viewerHeader", "Grid.Row")]
    [InlineData("Grid", "viewerHeader", "Grid.Column")]
    [InlineData("Grid", "viewerHeader", "Grid.ColumnSpan")]
    [InlineData("Grid", "viewerHeader", "Margin")]
    [InlineData("TextBlock", "viewerTitle", "FontSize")]
    [InlineData("TextBlock", "viewerTitle", "TextWrapping")]
    [InlineData("TextBlock", "viewerTitle", "MaxLines")]
    [InlineData("TextBlock", "viewerTitle", "Margin")]
    [InlineData("StackPanel", "viewerActions", "VerticalAlignment")]
    [InlineData("ScrollViewer", "viewerLegend", "Grid.Row")]
    [InlineData("ScrollViewer", "viewerLegend", "Grid.Column")]
    [InlineData("ScrollViewer", "viewerLegend", "Grid.ColumnSpan")]
    [InlineData("ScrollViewer", "viewerLegend", "Margin")]
    [InlineData("ScrollViewer", "viewerLegend", "HorizontalScrollBarVisibility")]
    [InlineData("ScrollViewer", "viewerLegend", "VerticalScrollBarVisibility")]
    [InlineData("ScrollViewer", "viewerLegend", "VerticalAlignment")]
    [InlineData("Panel", "viewerPlot", "Grid.Row")]
    [InlineData("Panel", "viewerPlot", "Grid.RowSpan")]
    [InlineData("Panel", "viewerPlot", "Grid.ColumnSpan")]
    public void No_local_value_beats_the_viewer_styles(string element, string cssClass, string property) =>
        Assert.Null(WithClass(Root(), element, cssClass).Attribute(property));

    [Fact]
    public void The_legend_wrap_panel_sets_no_orientation_of_its_own()
    {
        var legend = WithClass(Root(), "ScrollViewer", "viewerLegend");
        var panel = Assert.Single(legend.Descendants(Avalonia + "WrapPanel"));

        Assert.Null(panel.Attribute("Orientation"));
    }

    /// <summary>
    /// The pivot strip hides only while a session is open on a wide pane. Sizes are the Storage
    /// pane's own, without the side rail or the top bar.
    /// </summary>
    [Theory]
    [InlineData(731, 321, true, false)]   // Galaxy A16 landscape, viewer open
    [InlineData(731, 321, false, true)]   // the same, list only
    [InlineData(384, 700, true, true)]    // portrait, viewer open
    [InlineData(384, 700, false, true)]
    public void The_pivot_strip_hides_only_while_a_session_is_open_on_a_wide_pane(
        double width, double height, bool viewerOpen, bool shown) =>
        Assert.Equal(shown, StorageMobileView.ShowsPivotStrip(new global::Avalonia.Size(width, height), viewerOpen));

    /// <summary>
    /// #1137: in portrait the legend is limited in height and scrolls, so 16 long channel names at a
    /// large text size cannot take the plot's height or push the last chips behind the tab bar.
    /// </summary>
    [Fact]
    public void A_portrait_legend_scrolls_inside_a_limited_height() =>
        Assert.Equal("Auto", Setter(Root(), "ScrollViewer.viewerLegend", "VerticalScrollBarVisibility"));

    /// <summary>
    /// #1178: a limit of 35% of the viewer cut the last chip row (AI15) in half on a Galaxy A16. The
    /// limit is now whole chip rows, not more than 35% of the viewer, and at least 2 rows. The
    /// capture harness (session-legend-rows-portrait) checks the drawn chips at 1.0x and 1.3x text.
    /// </summary>
    [Theory]
    [InlineData(500, 3)]
    [InlineData(560, 4)]
    [InlineData(600, 4)]   // A16-like: 210 dp of share, 4 rows, not 4.8
    [InlineData(646, 5)]   // 384 x 800: 5 rows, all 16 default channels with no scroll
    [InlineData(700, 5)]
    [InlineData(900, 7)]
    [InlineData(200, 2)]   // Never fewer than 2 rows
    public void The_portrait_legend_limit_is_whole_chip_rows(double height, int rows)
    {
        var limit = LoggedSessionsMobileView.PortraitLegendMaxHeight(new global::Avalonia.Size(384, height));

        Assert.Equal(rows * LoggedSessionsMobileView.LegendRowHeight, limit);
        Assert.True(rows == 2 || limit <= height * LoggedSessionsMobileView.PortraitLegendShare);
    }

    /// <summary>
    /// The row pitch in the code-behind is the chip button's height in the markup, and nothing adds
    /// height between rows. Else the whole-row limit cuts a row again.
    /// </summary>
    [Fact]
    public void The_legend_row_height_is_the_chip_button_height()
    {
        var root = Root();
        const string chip = "Button.legendChip, Button.legendAll";

        Assert.Equal(LoggedSessionsMobileView.LegendRowHeight.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Setter(root, chip, "MinHeight"));
        Assert.Equal("0,0,6,0", Setter(root, chip, "Margin"));
        Assert.Equal("0", Setter(root, "Button.legendChip Border.chip, Button.legendAll Border.chip", "Margin"));
        var legend = WithClass(root, "ScrollViewer", "viewerLegend");
        Assert.Null(legend.Descendants(Avalonia + "WrapPanel").Single().Attribute("ItemSpacing"));
        Assert.Null(legend.Descendants(Avalonia + "WrapPanel").Single().Attribute("LineSpacing"));
    }

    /// <summary>#1178: a chip shows its trace's dash pattern, as the desktop legend does (#1090).</summary>
    [Fact]
    public void A_legend_chip_shows_the_trace_dash_pattern()
    {
        var swatch = WithClass(WithClass(Root(), "ScrollViewer", "viewerLegend"), "Line", "legendSwatch");

        Assert.Equal("{Binding TraceDashes}", (string?)swatch.Attribute("StrokeDashArray"));
    }
}
