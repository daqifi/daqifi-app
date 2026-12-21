using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Pins the disabled look of the scale expression box (issue #1151). While SCALING is off the box
/// is disabled, and Fluent's <c>TextBox:disabled</c> style painted the TextBox's own template
/// border grey over the frame, so the box drew as a solid grey bar.
///
/// <para>
/// A style that does not apply builds green and renders the grey bar again, so these rows pin the
/// two halves that must meet: the shared style in Components.axaml, and the class on the frame of
/// each channel view's box. Parsed, not searched, because the comments name the same class.
/// </para>
/// </summary>
public class ScaleExpressionDisabledLookTests
{
    private const string Components = "Daqifi.Avalonia/Daqifi.Desktop/Resources/Components.axaml";
    private const string DesktopView = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml";
    private const string MobileView = "Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml";

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";

    private static XElement Root(string file) =>
        XDocument.Parse(BindingFacts.Source(file)).Root
        ?? throw new InvalidOperationException($"{file} has no root element.");

    private static string? Setter(XElement style, string property) =>
        style.Elements(Avalonia + "Setter")
            .Where(s => (string?)s.Attribute("Property") == property)
            .Select(s => (string?)s.Attribute("Value"))
            .SingleOrDefault();

    private static XElement Style(string selector) =>
        Assert.Single(Root(Components).Descendants(Avalonia + "Style"),
                      s => (string?)s.Attribute("Selector") == selector);

    /// <summary>The frame around the one TextBox bound to the scale expression.</summary>
    private static XElement ExpressionFrame(string view)
    {
        var box = Assert.Single(
            Root(view).Descendants(Avalonia + "TextBox"),
            t => ((string?)t.Attribute("Text"))?.StartsWith("{Binding SelectedChannel.ScaleExpression", StringComparison.Ordinal) == true);
        return box.Parent ?? throw new InvalidOperationException($"{view}: the expression box has no parent.");
    }

    [Fact]
    public void A_disabled_framed_field_keeps_its_TextBox_transparent()
    {
        var style = Style("Border.drawerTextField TextBox:disabled /template/ Border#PART_BorderElement");
        Assert.Equal("Transparent", Setter(style, "Background"));
        Assert.Equal("Transparent", Setter(style, "BorderBrush"));
    }

    [Fact]
    public void A_disabled_framed_field_dims_like_a_disabled_button() =>
        Assert.Equal("0.4", Setter(Style("Border.drawerTextField:disabled"), "Opacity"));

    [Theory]
    [InlineData(DesktopView)]
    [InlineData(MobileView)]
    public void The_expression_frame_is_a_drawerTextField_disabled_while_scaling_is_off_or_locked(string view)
    {
        var frame = ExpressionFrame(view);
        Assert.Equal(Avalonia + "Border", frame.Name);
        Assert.Contains("drawerTextField", ((string?)frame.Attribute("Classes"))?.Split(' ') ?? []);
        // Off, or locked by a recording (#1276).
        var enabled = Assert.Single(
            Assert.Single(frame.Elements(Avalonia + "Border.IsEnabled")).Elements(Avalonia + "MultiBinding"));
        Assert.Equal("{x:Static BoolConverters.And}", (string?)enabled.Attribute("Converter"));
        Assert.Equal(
            ["SelectedChannel.IsScalingActive", "!SelectedChannel.IsScalingLocked"],
            enabled.Elements(Avalonia + "Binding").Select(b => (string?)b.Attribute("Path")));
    }
}
