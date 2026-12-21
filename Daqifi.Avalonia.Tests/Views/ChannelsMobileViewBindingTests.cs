using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards what makes <c>ChannelsMobileView.axaml</c>'s 76 bindings the XAML compiler's business rather
/// than nobody's (issue #327). The compiler owns the member names — including the tile template's, whose
/// resource-dictionary shape infers nothing and so fails the build if its declaration is dropped. What it
/// cannot see is the root declarations being dropped, or an escape hatch reopened beneath them.
/// </summary>
public class ChannelsMobileViewBindingTests
{
    private const string View = "Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml";

    /// <summary>
    /// Delete <c>x:CompileBindings</c> and all 76 bindings go back on reflection with every head still
    /// green: <c>x:DataType</c> alone changes nothing while <c>AvaloniaUseCompiledBindingsByDefault</c>
    /// is <c>false</c> (#326). Parsed, not searched: the comment in the view names both attributes.
    /// </summary>
    [Theory]
    [InlineData("DataType", "vm:ChannelsPaneViewModel")]
    [InlineData("CompileBindings", "True")]
    public void The_view_declares_its_data_type(string attribute, string value) =>
        BindingFacts.AssertRootDeclares(View, attribute, value);

    [Fact]
    public void The_view_opens_no_escape_hatch() => BindingFacts.AssertNoEscapeHatch(View);

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";

    /// <summary>
    /// The channel settings must open on screen (#1022). The card was the last item of the channel
    /// list's scroll flow, after up to 32 tiles, and nothing scrolled to it, so on a phone the gear
    /// seemed to do nothing. It is now a page of its own over the list: a scroll viewer that is a
    /// direct child of the root grid, after the list (so it draws on top) and not inside it. Parsed,
    /// not searched: the comments in the view name the binding. The capture harness check
    /// <c>channel-settings-in-view</c> measures the same thing in pixels.
    /// </summary>
    [Fact]
    public void The_settings_open_as_a_page_over_the_channel_list_not_at_its_end()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var gated = Assert.Single(
            root.Descendants(),
            e => (string?)e.Attribute("IsVisible") == "{Binding IsSettingsOpen}");

        Assert.Equal(Avalonia + "ScrollViewer", gated.Name);
        var grid = Assert.Single(root.Elements(Avalonia + "Grid"));
        Assert.Same(grid, gated.Parent);
        var list = grid.Elements(Avalonia + "ScrollViewer").First();
        Assert.NotSame(gated, list);
        Assert.True(gated.IsAfter(list), "the settings page must come after the list, so it draws on top of it");

        // Hidden, not only covered: a covered list still takes the keyboard focus, so Tab and Enter
        // opened a channel the user could not see (#1032 review).
        Assert.Equal("{Binding !IsSettingsOpen}", (string?)list.Attribute("IsVisible"));
    }

    /// <summary>
    /// SCALING, PWM OUTPUT and the tile drive toggle must draw as switches (#1222). They were bare
    /// <c>ToggleButton</c>s with no content and no theme, which Fluent draws as a grey (off) or blue
    /// (on) square, with no name for TalkBack. Each must be a <c>ToggleSwitch</c> with the
    /// <c>mobileSwitch</c> class (no On/Off text, a 44 px touch target) and its own name. The
    /// capture harness, not this test, shows the pixels.
    /// </summary>
    [Theory]
    [InlineData("{Binding SelectedChannel.IsScalingActive}", "Scaling")]
    [InlineData("{Binding SelectedPinUsesPwm}", "PWM output")]
    [InlineData("{Binding Channel.IsDigitalOn}", "Drive output")]
    public void Each_on_off_control_is_a_named_switch(string isChecked, string name)
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var control = Assert.Single(root.Descendants(), e => (string?)e.Attribute("IsChecked") == isChecked);

        Assert.Equal(Avalonia + "ToggleSwitch", control.Name);
        Assert.Equal("mobileSwitch", (string?)control.Attribute("Classes"));
        Assert.Equal(name, (string?)control.Attribute("AutomationProperties.Name"));
        Assert.Contains(root.Descendants(Avalonia + "Style"),
            s => (string?)s.Attribute("Selector") == "ToggleSwitch.mobileSwitch");
        Assert.DoesNotContain(root.Descendants(), e => e.Name == Avalonia + "ToggleButton");
    }

    /// <summary>
    /// A tile must keep the space of its value line while its channel is off (#1287). All tiles of a
    /// section share one row height, so without it the first channel to go on moved the list below the
    /// finger. The placeholder shows exactly when the value does not, in the same font and size, and a
    /// screen reader does not read it. The capture harness check <c>channel-tiles-stay-put</c> measures
    /// the tiles in pixels.
    /// </summary>
    [Fact]
    public void A_tile_that_is_off_keeps_the_space_of_its_value_line()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var value = Assert.Single(root.Descendants(Avalonia + "TextBlock"),
            e => (string?)e.Attribute("Text") == "{Binding Value}");
        var line = value.Parent!;
        var placeholder = Assert.Single(line.Parent!.Elements(Avalonia + "TextBlock"),
            e => (string?)e.Attribute("IsVisible") == "{Binding !ShowValue}");

        Assert.Equal("{Binding ShowValue}", (string?)line.Attribute("IsVisible"));
        Assert.Equal("{x:Static vm:ChannelValueFormatter.NoValue}", (string?)placeholder.Attribute("Text"));
        Assert.Equal((string?)value.Attribute("Classes"), (string?)placeholder.Attribute("Classes"));
        Assert.Equal((string?)value.Attribute("FontSize"), (string?)placeholder.Attribute("FontSize"));
        Assert.Equal("Raw", (string?)placeholder.Attribute("AutomationProperties.AccessibilityView"));
    }
}
