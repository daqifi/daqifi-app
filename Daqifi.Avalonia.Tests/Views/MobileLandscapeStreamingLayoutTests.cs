using System.Xml.Linq;
using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #982: on a phone in landscape, while streaming 16 channels, the traces had about 21% of
/// the screen height. The full-width rate row and a legend strip of three rows took the rest. The
/// rate picker now sits in the device row, and the legend is in columns at the right of the
/// traces. The layout itself is checked by a headless capture (see the PR); these pin the parts a
/// build cannot see: the styles that move the rate picker, the local values that would beat them,
/// and the side legend's grid.
/// </summary>
/// <remarks>The markup is parsed, not searched: the comments in the view name the same classes.</remarks>
public class MobileLandscapeStreamingLayoutTests
{
    private const string View = "Daqifi.Avalonia/Views/MobileShellView.axaml";
    private const string WideStreaming = "views|MobileShellView.wide Border.shellRoot.streaming ";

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

    /// <summary>
    /// The rate picker must be in the same grid as the device bar and the stream button, or the
    /// wide style cannot put it in their row.
    /// </summary>
    [Fact]
    public void The_rate_picker_shares_the_device_row_grid()
    {
        var root = Root();
        var rate = WithClass(root, "Grid", "rateRow");

        Assert.Equal("{Binding IsStreaming}", (string?)rate.Attribute("IsVisible"));
        Assert.Same(WithClass(root, "Border", "deviceBar").Parent, rate.Parent);
        Assert.Same(WithClass(root, "Button", "streamToggle").Parent, rate.Parent);
        // A Grid puts a child in its last column when the index is past the end, so with two
        // columns the picker and the stream button were drawn on top of each other.
        Assert.Equal(3, ((string?)rate.Parent!.Attribute("ColumnDefinitions"))?.Split(',').Length);
        Assert.Equal(3, ((string?)rate.Parent!.Attribute("RowDefinitions"))?.Split(',').Length);
    }

    [Theory]
    [InlineData("Grid.Row", "0")]
    [InlineData("Grid.Column", "1")]
    [InlineData("Grid.ColumnSpan", "1")]
    public void Streaming_on_a_wide_screen_puts_the_rate_picker_in_the_device_row(string property, string value)
    {
        var root = Root();

        Assert.Equal(value, Setter(root, WideStreaming + "Grid.rateRow", property));
        Assert.Equal("2", Setter(root, "views|MobileShellView.wide Button.streamToggle", "Grid.Column"));
    }

    [Fact]
    public void Streaming_on_a_wide_screen_puts_the_legend_at_the_side() =>
        Assert.Equal("True", Setter(Root(), WideStreaming + "views|LivePlot", "LegendAtSide"));

    /// <summary>A local value beats every style setter, so the wide styles would do nothing.</summary>
    [Theory]
    [InlineData("Grid", "rateRow", "Grid.Row")]
    [InlineData("Grid", "rateRow", "Grid.Column")]
    [InlineData("Grid", "rateRow", "Margin")]
    [InlineData("TextBlock", "rateHint", "Grid.Row")]
    [InlineData("TextBlock", "rateHint", "Grid.Column")]
    [InlineData("TextBlock", "rateHint", "Margin")]
    [InlineData("TextBlock", "rateHint", "FontSize")]
    [InlineData("Border", "deviceBar", "Padding")]
    [InlineData("Button", "streamToggle", "MinWidth")]
    [InlineData("Panel", "plotArea", "Margin")]
    public void The_moved_elements_set_no_local_value_the_wide_styles_must_override(
        string element, string cssClass, string property) =>
        Assert.True(
            WithClass(Root(), element, cssClass).Attribute(property) is null,
            $"The {cssClass} {element} sets {property} locally, which beats the wide streaming style.");

    /// <summary>
    /// 16 channels on a 320 px phone in landscape: two columns of eight, not one column that runs
    /// off the bottom, and not a third column that takes the traces' width.
    /// </summary>
    [Fact]
    public void Sixteen_channels_at_the_side_take_two_even_columns() =>
        Assert.Equal((2, 8), LivePlot.SideLegendGrid(16, 220, 18));

    [Fact]
    public void Channels_that_fit_one_column_take_one() =>
        Assert.Equal((1, 4), LivePlot.SideLegendGrid(4, 220, 18));

    [Fact]
    public void A_plot_too_short_for_one_row_still_draws_every_channel() =>
        Assert.Equal((3, 1), LivePlot.SideLegendGrid(3, 5, 18));
}
