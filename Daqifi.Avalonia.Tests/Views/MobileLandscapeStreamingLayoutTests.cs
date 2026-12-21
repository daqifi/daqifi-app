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
    private const string RoomyStreaming = "views|MobileShellView.wide.rateInRow Border.shellRoot.streaming ";

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";

    private static XElement Root() =>
        XDocument.Parse(BindingFacts.Source(View)).Root
        ?? throw new InvalidOperationException($"{View} has no root element.");

    private static XElement WithClass(XElement root, string element, string cssClass) =>
        Assert.Single(
            root.Descendants(Avalonia + element),
            e => ((string?)e.Attribute("Classes"))?.Split(' ').Contains(cssClass) == true);

    private static IReadOnlyList<XElement> AllWithClass(XElement root, string element, string cssClass)
    {
        var all = root.Descendants(Avalonia + element)
            .Where(e => ((string?)e.Attribute("Classes"))?.Split(' ').Contains(cssClass) == true)
            .ToList();
        Assert.NotEmpty(all);
        return all;
    }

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
    public void Streaming_on_a_roomy_wide_screen_puts_the_rate_picker_in_the_device_row(string property, string value)
    {
        var root = Root();

        Assert.Equal(value, Setter(root, RoomyStreaming + "Grid.rateRow", property));
        Assert.Equal("2", Setter(root, "views|MobileShellView.buttonInRow Button.streamToggle", "Grid.Column"));
    }

    /// <summary>
    /// #982 review: on a narrow landscape screen, or with large text, the rate picker in the device
    /// row drew DISCONNECT across it. The picker stays under the row unless the view is wide enough
    /// for the text size. Sizes are the view's own, without the side rail.
    /// </summary>
    [Theory]
    [InlineData(731, 320, 1.0, true)]     // Galaxy A16 landscape (820 x 360 window)
    [InlineData(785, 364, 1.0, true)]     // iPhone 17 Pro landscape
    [InlineData(480, 280, 1.0, false)]    // 568 x 320 window
    [InlineData(552, 280, 1.3, false)]    // 640 x 320 window at 1.3x text
    [InlineData(731, 320, 1.3, false)]    // the A16 at 1.3x text
    [InlineData(936, 400, 1.3, true)]
    [InlineData(384, 800, 1.0, false)]    // portrait
    public void The_rate_picker_joins_the_device_row_only_when_it_fits(
        double width, double height, double textScale, bool inRow) =>
        Assert.Equal(inRow, MobileShellView.PutsRateInDeviceRow(new global::Avalonia.Size(width, height), textScale));

    /// <summary>
    /// #1302: Android split screen and a pop-up window are wider than they are high, but too narrow
    /// for the device bar and the stream button in one row, and STOP RECORDING covered Disconnect.
    /// The button then goes under the bar. Sizes are the view's own. The bounds themselves are
    /// checked headless (small-window-controls in tools/parity-audit).
    /// </summary>
    [Theory]
    [InlineData(731, 320, true)]     // Galaxy A16 landscape (820 x 360 window)
    [InlineData(552, 320, true)]     // 640 x 360 window
    [InlineData(472, 320, false)]    // the large part of a landscape split screen
    [InlineData(384, 318, false)]    // split screen, half
    [InlineData(326, 318, false)]    // pop-up window
    [InlineData(296, 291, false)]    // split screen, less than half, beside the rail
    [InlineData(744, 1000, false)]   // tablet portrait
    public void The_stream_button_joins_the_device_row_only_when_it_fits(double width, double height, bool inRow) =>
        Assert.Equal(inRow, MobileShellView.PutsButtonInDeviceRow(new global::Avalonia.Size(width, height)));

    /// <summary>
    /// The row's styles must not follow the shape alone ("wide"): that is what put the button on
    /// top of Disconnect (#1302).
    /// </summary>
    [Fact]
    public void No_style_puts_the_stream_button_in_the_device_row_by_the_shape_alone() =>
        Assert.DoesNotContain(
            Root().Descendants(Avalonia + "Style"),
            s => (string?)s.Attribute("Selector") is { } selector
                 && selector.Contains("MobileShellView.wide", StringComparison.Ordinal)
                 && selector.Contains("Button.streamToggle", StringComparison.Ordinal));

    /// <summary>
    /// #982 review: Android changes the system font size in place (ConfigChanges.FontScale), with no
    /// resize, so the "rateInRow" test must follow the text size, not only the bounds. The view's
    /// BodyFontSize follows the FontSizeBody token through a dynamic resource; a static one would
    /// keep the size the view started with.
    /// </summary>
    [Fact]
    public void The_view_follows_the_body_text_size_dynamically() =>
        Assert.Equal("{DynamicResource FontSizeBody}", Setter(Root(), "views|MobileShellView", "BodyFontSize"));

    /// <summary>
    /// The same bounds (the A16 in landscape, 731 x 321), with the text size changed in place to
    /// 1.3x and back: the picker leaves the device row at 1.3x and returns to it at 1.0x.
    /// </summary>
    [Fact]
    public void An_in_place_text_size_change_moves_the_rate_picker_both_ways()
    {
        var bounds = new global::Avalonia.Size(731, 321);
        var resources = new global::Avalonia.Controls.ResourceDictionary();
        bool InRowAt(double scale)
        {
            Daqifi.Avalonia.Services.FontScale.Apply(resources, scale);
            return MobileShellView.PutsRateInDeviceRow(bounds, MobileShellView.TextScale((double)resources["FontSizeBody"]!));
        }

        Assert.True(InRowAt(1.0));
        Assert.False(InRowAt(1.3));
        Assert.True(InRowAt(1.0));
    }

    [Fact]
    public void Streaming_on_a_wide_screen_puts_the_legend_at_the_side() =>
        Assert.Equal("True", Setter(Root(), WideStreaming.Replace(".wide", ".buttonInRow", StringComparison.Ordinal) + "views|LivePlot", "LegendAtSide"));

    /// <summary>
    /// A local value beats every style setter, so the wide styles would do nothing. Every element
    /// with the class: the lowered-rate notice (#980) is a "rateHint" too, in the hint's place.
    /// </summary>
    [Theory]
    [InlineData("Grid", "rateRow", "Grid.Row")]
    [InlineData("Grid", "rateRow", "Grid.Column")]
    [InlineData("Grid", "rateRow", "Margin")]
    [InlineData("TextBlock", "rateHint", "Grid.Row")]
    [InlineData("TextBlock", "rateHint", "Grid.Column")]
    [InlineData("TextBlock", "rateHint", "Margin")]
    [InlineData("TextBlock", "rateHint", "FontSize")]
    // A local Wrap let the notice take two lines in landscape at 1.3x text, and the plot lost
    // all of its trace height (review of PR #1010).
    [InlineData("TextBlock", "rateNotice", "TextWrapping")]
    [InlineData("TextBlock", "rateNotice", "TextTrimming")]
    [InlineData("Border", "deviceBar", "Padding")]
    [InlineData("Button", "streamToggle", "MinWidth")]
    [InlineData("Button", "streamToggle", "FontSize")]
    [InlineData("Button", "disconnect", "Padding")]
    [InlineData("Button", "disconnect", "Grid.Row")]
    [InlineData("Button", "deviceSettings", "Grid.ColumnSpan")]
    [InlineData("Panel", "plotArea", "Margin")]
    public void The_moved_elements_set_no_local_value_the_wide_styles_must_override(
        string element, string cssClass, string property) =>
        Assert.All(
            AllWithClass(Root(), element, cssClass),
            e => Assert.True(
                e.Attribute(property) is null,
                $"A {cssClass} {element} sets {property} locally, which beats the wide streaming style."));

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

    /// <summary>
    /// #982 review: at 720 x 320 with 1.3x text, three 79 px columns left no room for any name.
    /// Columns that cannot hold the value, the unit and a short name send the legend to the strip.
    /// </summary>
    [Fact]
    public void Columns_too_narrow_for_a_name_do_not_fit() =>
        Assert.False(LivePlot.SideLegendFits(columnWidth: 79, widest: 140, widestValue: 72, minimumNameWidth: 47));

    [Fact]
    public void Columns_with_room_for_a_short_name_fit() =>
        Assert.True(LivePlot.SideLegendFits(columnWidth: 100, widest: 140, widestValue: 50, minimumNameWidth: 34));

    [Fact]
    public void Columns_as_wide_as_the_widest_label_fit() =>
        Assert.True(LivePlot.SideLegendFits(columnWidth: 80, widest: 80, widestValue: 50, minimumNameWidth: 36));

    [Fact]
    public void A_plot_too_short_for_one_row_still_draws_every_channel() =>
        Assert.Equal((3, 1), LivePlot.SideLegendGrid(3, 5, 18));
}
