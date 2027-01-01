using System.Xml.Linq;
using Daqifi.Avalonia.Views.Mobile;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1021: on a phone in landscape, the Logged Data session viewer gave the plot about 11% of
/// the screen height. The pivot strip, the title and two rows of channel chips took the rest. On a
/// wide view the chips are now in a column at the right of the plot, the header is one line on top
/// of the plot (#1201), and the pivot strip is hidden while a session is open. The layout itself is
/// checked by the capture harness (session-plot-height-landscape, session-plot-width-landscape);
/// these pin the parts a build cannot see: the styles that move the parts, the local values that
/// would beat them, and when the strip hides.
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
    [InlineData("Panel.viewerPlot", "Grid.ColumnSpan", "1")]
    [InlineData("ScrollViewer.viewerLegend", "Grid.Row", "2")]
    [InlineData("ScrollViewer.viewerLegend", "Grid.Column", "1")]
    [InlineData("ScrollViewer.viewerLegend", "Grid.ColumnSpan", "1")]
    [InlineData("ScrollViewer.viewerLegend", "HorizontalScrollBarVisibility", "Auto")]
    [InlineData("ScrollViewer.viewerLegend", "VerticalScrollBarVisibility", "Disabled")]
    [InlineData("ScrollViewer.viewerLegend WrapPanel", "Orientation", "Vertical")]
    public void A_wide_viewer_puts_the_chips_in_a_column_at_the_side_of_the_plot(
        string target, string property, string value) =>
        Assert.Equal(value, Setter(Root(), Wide + target, property));

    /// <summary>
    /// #1201: in the side column, the title and three buttons set the column width, the title
    /// wrapped, and the plot got about 40% of the width. The header is now on top of the plot, in
    /// the plot's cell (the star row and the star column), so only the chips set the side column's
    /// width and the chips get its full height. The plot starts below the header: the 44 dp buttons
    /// and 8 more. The capture harness (session-plot-width-landscape) checks the drawn result.
    /// </summary>
    [Fact]
    public void A_wide_viewer_puts_the_header_on_top_of_the_plot_and_not_in_the_side_column()
    {
        var root = Root();

        Assert.Equal("2", Setter(root, Wide + "Grid.viewerHeader", "Grid.Row"));
        Assert.Null(Setter(root, Wide + "Grid.viewerHeader", "Grid.Column"));
        Assert.Equal("1", Setter(root, Wide + "Grid.viewerHeader", "Grid.ColumnSpan"));
        Assert.Equal("Top", Setter(root, Wide + "Grid.viewerHeader", "VerticalAlignment"));
        // The plot and the legend stay in the star row; they span no Auto row.
        Assert.Null(Setter(root, Wide + "Panel.viewerPlot", "Grid.Row"));
        Assert.Equal("2", Setter(root, "Panel.viewerPlot", "Grid.Row"));
        Assert.Null(Setter(root, Wide + "Panel.viewerPlot", "Grid.RowSpan"));
        Assert.Null(Setter(root, Wide + "ScrollViewer.viewerLegend", "Grid.RowSpan"));

        Assert.Equal("44", Setter(root, Wide + "StackPanel.viewerActions > Button", "MinHeight"));
        Assert.Equal($"0,{44 + 8},0,0", Setter(root, Wide + "Panel.viewerPlot", "Margin"));
    }

    /// <summary>
    /// Review of #1205: with a status bar and a navigation bar, 16 channels need a fourth chip
    /// column on a 360 dp phone, and a 40% column limit left the plot about 54% of the width. The
    /// limit now keeps the plot at 60% or more at every width. The margins in the code-behind are
    /// the ones in the wide styles.
    /// </summary>
    [Theory]
    [InlineData(664)]   // 800 x 360 with a 48 dp navigation bar at the right
    [InlineData(711)]
    [InlineData(843)]
    [InlineData(1044)]
    public void A_wide_viewer_keeps_the_plot_at_least_60_percent_of_the_width(double width)
    {
        var root = Root();
        static double[] Sides(string? margin) =>
            (margin ?? throw new InvalidOperationException("no margin")).Split(',').Select(double.Parse).ToArray();
        var body = Sides(Setter(root, Wide + "Grid.viewerBody", "Margin"));
        var legend = Sides(Setter(root, Wide + "ScrollViewer.viewerLegend", "Margin"));
        Assert.Equal(LoggedSessionsMobileView.LandscapeSideMargins, body[0] + body[2] + legend[0]);

        var plot = width - LoggedSessionsMobileView.LandscapeSideMargins
                   - LoggedSessionsMobileView.LandscapeLegendMaxWidth(width);
        Assert.Equal(0.6, plot / width, 6);
    }

    /// <summary>
    /// A16 check on #1205: the landscape viewer is 307.2 dp high. With 44 dp chip rows the "Hide
    /// all" row and 6 channel rows needed 308 dp, so AI15 went into a cut fourth column. In
    /// landscape the rows are 40 dp, so 7 rows fit with room to spare. The portrait rows stay 44.
    /// </summary>
    [Fact]
    public void A_wide_legend_fits_seven_chip_rows_in_the_A16_viewer()
    {
        var root = Root();
        const string chips = "Button.legendChip, Button.legendAll";
        var wide = Setter(root, $"{Wide}Button.legendChip, {Wide}Button.legendAll", "MinHeight");

        Assert.Equal("44", Setter(root, chips, "MinHeight"));
        Assert.Equal("40", wide);
        Assert.True(7 * double.Parse(wide!) <= 307.2 - 20, "7 rows must fit in the A16 viewer with room to spare");
        // The landscape style must come after the chip style, or the chip style's 44 wins.
        var selectors = root.Descendants(Avalonia + "Style").Select(e => (string?)e.Attribute("Selector")).ToList();
        Assert.True(selectors.IndexOf(chips) < selectors.IndexOf($"{Wide}Button.legendChip, {Wide}Button.legendAll"));
    }

    /// <summary>
    /// Review of #1207: with the 24 dp dash swatches of #1178, 3 columns of chips were 237 dp, more
    /// than the A16's 220 dp column. In landscape a chip has 4 dp at each side, not 8. The
    /// capture harness checks the drawn width.
    /// </summary>
    [Fact]
    public void A_wide_legend_chip_has_less_side_padding()
    {
        var root = Root();
        const string chip = "Button.legendChip Border.chip, Button.legendAll Border.chip";
        var wide = $"{Wide}Button.legendChip Border.chip, {Wide}Button.legendAll Border.chip";

        Assert.Equal("8,0", Setter(root, chip, "Padding"));
        Assert.Equal("4,0", Setter(root, wide, "Padding"));
        var selectors = root.Descendants(Avalonia + "Style").Select(e => (string?)e.Attribute("Selector")).ToList();
        Assert.True(selectors.IndexOf(chip) < selectors.IndexOf(wide));
    }

    /// <summary>
    /// #1201: the title is one line in landscape; a long name ends in an ellipsis. It wrapped to
    /// two lines next to the buttons.
    /// </summary>
    [Fact]
    public void A_wide_viewer_title_is_one_line_with_an_ellipsis()
    {
        var root = Root();

        Assert.Null(Setter(root, Wide + "TextBlock.viewerTitle", "TextWrapping"));
        Assert.Null(Setter(root, Wide + "TextBlock.viewerTitle", "MaxLines"));
        Assert.Equal("CharacterEllipsis", (string?)WithClass(root, "TextBlock", "viewerTitle").Attribute("TextTrimming"));
    }

    /// <summary>
    /// Beside the four buttons, a phone of 360 dp showed "Sessio…" for "Session 12". In portrait the
    /// name has the full width, above the buttons. In landscape all of it stays in one line.
    /// </summary>
    [Fact]
    public void A_portrait_viewer_has_the_name_above_the_buttons()
    {
        var root = Root();

        Assert.Equal("2", Setter(root, "Grid.viewerName", "Grid.ColumnSpan"));
        Assert.Equal("1", Setter(root, "StackPanel.viewerActions", "Grid.Row"));
        Assert.Equal("1", Setter(root, Wide + "Grid.viewerName", "Grid.ColumnSpan"));
        Assert.Equal("0", Setter(root, Wide + "StackPanel.viewerActions", "Grid.Row"));
    }

    /// <summary>
    /// The header buttons' MinHeight is a style, 36 in portrait as before and 44 in landscape, so
    /// none of them may set it on the element.
    /// </summary>
    [Fact]
    public void The_header_buttons_take_their_height_from_the_styles()
    {
        var root = Root();
        var actions = WithClass(root, "StackPanel", "viewerActions");

        Assert.Equal("36", Setter(root, "StackPanel.viewerActions > Button", "MinHeight"));
        Assert.Equal(4, actions.Elements(Avalonia + "Button").Count());
        Assert.All(actions.Elements(Avalonia + "Button"), b => Assert.Null(b.Attribute("MinHeight")));
    }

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
    [InlineData("StackPanel", "viewerActions", "Grid.Row")]
    [InlineData("StackPanel", "viewerActions", "Margin")]
    [InlineData("Grid", "viewerName", "Grid.ColumnSpan")]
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
    [InlineData("Panel", "viewerPlot", "Margin")]
    [InlineData("Grid", "viewerHeader", "VerticalAlignment")]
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
