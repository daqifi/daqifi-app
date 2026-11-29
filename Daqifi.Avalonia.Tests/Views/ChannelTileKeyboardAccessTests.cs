using System.Text.RegularExpressions;
using System.Xml.Linq;
using Daqifi.Desktop.View.Prototype;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Pins how a keyboard or screen-reader user switches a channel on the desktop Channels tab.
///
/// <para>
/// The tile was a <c>Border</c> with a <c>Tapped</c> trigger. A <c>Border</c> takes no keyboard
/// focus and has no automation role, so Tab never reached a tile, Space and Enter did nothing, and
/// VoiceOver could not press it. Now a <c>ChannelTileToggle</c> lies under the tile content. It runs
/// the same <c>ToggleChannelCommand</c> the tap ran, Button's own key handling gives it Space and
/// Enter, and its name says the channel and its state.
/// </para>
///
/// <para>
/// Every head builds green if the toggle loses its command, its state binding or its name, and
/// the test project cannot host a control to press it. So these rows read the markup. Parsed, not
/// searched, because the comments in the view name the same attributes.
/// </para>
/// </summary>
public class ChannelTileKeyboardAccessTests
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml";

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace Prototype = "using:Daqifi.Desktop.View.Prototype";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XElement Root() =>
        XDocument.Parse(BindingFacts.Source(View)).Root
        ?? throw new InvalidOperationException($"{View} has no root element.");

    private static XElement Template() => Assert.Single(
        Root().Descendants(Avalonia + "DataTemplate"),
        e => (string?)e.Attribute(X + "Key") == "ChannelTileTemplate");

    private static XElement TileToggle() => Assert.Single(Template().Descendants(Prototype + nameof(ChannelTileToggle)));

    [Fact]
    public void The_tile_toggle_runs_the_command_the_tap_ran()
    {
        var toggle = TileToggle();

        Assert.Equal("{Binding $parent[UserControl].DataContext.ToggleChannelCommand}", (string?)toggle.Attribute("Command"));
        Assert.Equal("{Binding}", (string?)toggle.Attribute("CommandParameter"));
    }

    /// <summary>
    /// One way to switch a channel, not two: a <c>Tapped</c> trigger left beside the toggle would
    /// run the command twice on one click, and the channel would end where it started.
    /// </summary>
    [Fact]
    public void The_tile_has_no_second_click_path()
    {
        var triggers = Template().Descendants()
            .Where(e => e.Name.LocalName == "EventTriggerBehavior")
            .Select(e => (string?)e.Attribute("EventName"))
            .ToList();

        Assert.Empty(triggers);
    }

    /// <summary>
    /// <c>OneWay</c>: the state a screen reader reads is the channel's. A two-way binding would let
    /// the control write <c>IsActive</c>, which is read-only on the view-model.
    /// </summary>
    [Fact]
    public void The_tile_toggle_state_follows_IsActive_one_way() =>
        Assert.Equal("{Binding IsActive, Mode=OneWay}", (string?)TileToggle().Attribute("IsChecked"));

    /// <summary>
    /// The name a screen reader says, as "format | bound paths" for each naming style, in the order
    /// the styles are declared. Order is part of the rule: a later style wins, so each withDevice
    /// style must come after the style it replaces, and each :checked style after its unchecked
    /// one. With two boards connected each tile shows its device name, so the name carries it too:
    /// two AI0 tiles that both said "AI0, inactive" could not be told apart.
    /// </summary>
    [Fact]
    public void The_tile_toggle_is_named_for_its_channel_device_and_state()
    {
        var toggle = TileToggle();
        Assert.Contains("channelTileToggle", ((string?)toggle.Attribute("Classes"))?.Split(' ') ?? []);
        Assert.Equal("{Binding ShowDeviceLabel}", (string?)toggle.Attribute("Classes.withDevice"));
        Assert.Null(toggle.Attribute("AutomationProperties.Name"));

        var naming = Root().Descendants(Avalonia + "Style")
            .Where(s => ((string?)s.Attribute("Selector"))?.Contains("channelTileToggle") == true)
            .Select(s => ((string?)s.Attribute("Selector"), NameSetter(s)))
            .ToList();

        Assert.Equal(
            [
                ("prototype|ChannelTileToggle.channelTileToggle", "{}{0}, inactive | Name"),
                ("prototype|ChannelTileToggle.channelTileToggle:checked", "{}{0}, active | Name"),
                ("prototype|ChannelTileToggle.channelTileToggle.withDevice", "{}{0}, {1}, inactive | Name, DeviceName"),
                ("prototype|ChannelTileToggle.channelTileToggle.withDevice:checked", "{}{0}, {1}, active | Name, DeviceName"),
            ],
            naming);
    }

    /// <summary>The style's AutomationProperties.Name setter as "format | paths", from either binding form.</summary>
    private static string NameSetter(XElement style)
    {
        var setter = Assert.Single(
            style.Elements(Avalonia + "Setter"),
            s => (string?)s.Attribute("Property") == "AutomationProperties.Name");
        if ((string?)setter.Attribute("Value") is { } value)
        {
            var match = Regex.Match(value, @"^\{Binding (\w+), StringFormat='(.*)'\}$");
            Assert.True(match.Success, $"unexpected name binding {value}");
            return $"{match.Groups[2].Value} | {match.Groups[1].Value}";
        }

        var multi = Assert.Single(setter.Elements(Avalonia + "MultiBinding"));
        var paths = multi.Elements(Avalonia + "Binding").Select(b => (string?)b.Attribute("Path"));
        return $"{(string?)multi.Attribute("StringFormat")} | {string.Join(", ", paths)}";
    }

    /// <summary>
    /// The text and the stripe come after the toggle in the template, so they paint above it. If one of them takes the pointer, a click on it
    /// stops there and never reaches the toggle, so the click on the channel name does nothing.
    /// </summary>
    [Fact]
    public void Nothing_painted_above_the_toggle_takes_the_pointer()
    {
        var toggle = TileToggle();
        var above = toggle.Ancestors(Avalonia + "DataTemplate").First().Descendants()
            .Where(e => e.Name.LocalName is "TextBlock" or "Rectangle")
            .Where(toggle.IsBefore)
            .ToList();
        var painted = above
            .Where(e => !e.AncestorsAndSelf().Any(a => (string?)a.Attribute("IsHitTestVisible") == "False"))
            .Select(e => $"<{e.Name.LocalName} Text='{(string?)e.Attribute("Text")}' Fill='{(string?)e.Attribute("Fill")}'>")
            .ToList();

        Assert.True(above.Count >= 5, $"expected the stripe, the fill and the tile's text above the toggle, found {above.Count}.");
        Assert.True(painted.Count == 0,
            "These elements above the tile toggle take the pointer, so a click on them does not switch " +
            $"the channel:{Environment.NewLine}  {string.Join(Environment.NewLine + "  ", painted)}");
    }

    [Fact]
    public void The_focus_ring_shows_only_for_keyboard_focus()
    {
        var theme = Assert.Single(
            Root().Descendants(Avalonia + "ControlTheme"),
            e => (string?)e.Attribute(X + "Key") == "ChannelTileToggleTheme");
        var ring = Assert.Single(theme.Descendants(Avalonia + "Border"), e => (string?)e.Attribute(X + "Name") == "FocusRing");
        Assert.Equal("False", (string?)ring.Attribute("IsVisible"));

        var shown = Assert.Single(
            theme.Elements(Avalonia + "Style"),
            s => s.Elements(Avalonia + "Setter").Any(setter =>
                (string?)setter.Attribute("Property") == "IsVisible" && (string?)setter.Attribute("Value") == "True"));
        Assert.Equal("^:focus-visible /template/ Border#FocusRing", (string?)shown.Attribute("Selector"));
        Assert.Equal($"{{StaticResource {(string?)theme.Attribute(X + "Key")}}}", (string?)TileToggle().Attribute("Theme"));
    }

    /// <summary>
    /// Measured in a headless render: with Fluent's default focus adorner the tile showed a white rim
    /// INSIDE its border, over the type stripe, and the app's own ring was not drawn at all, because a
    /// Button and an ItemsControl both clip to their bounds and the ring lies outside the tile.
    /// </summary>
    [Fact]
    public void The_focus_ring_is_not_clipped_and_replaces_the_default_adorner()
    {
        var theme = Assert.Single(
            Root().Descendants(Avalonia + "ControlTheme"),
            e => (string?)e.Attribute(X + "Key") == "ChannelTileToggleTheme");
        string? Setter(string property) => theme.Elements(Avalonia + "Setter")
            .Where(s => (string?)s.Attribute("Property") == property)
            .Select(s => (string?)s.Attribute("Value"))
            .SingleOrDefault();

        Assert.Equal("{x:Null}", Setter("FocusAdorner"));
        Assert.Equal("False", Setter("ClipToBounds"));

        var lists = Root().Descendants(Avalonia + "ItemsControl")
            .Where(e => (string?)e.Attribute("ItemTemplate") == "{StaticResource ChannelTileTemplate}")
            .ToList();
        Assert.Equal(3, lists.Count);
        Assert.All(lists, list => Assert.Equal("False", (string?)list.Attribute("ClipToBounds")));
    }

    /// <summary>
    /// A <c>TextBox</c> peer takes its name only from the attribute: not from the label above it and
    /// not from its text. Without one, VoiceOver reads only "edit text".
    /// </summary>
    [Fact]
    public void Every_text_box_has_an_accessible_name()
    {
        var boxes = Root().Descendants(Avalonia + "TextBox").ToList();
        var unnamed = boxes
            .Where(e => string.IsNullOrWhiteSpace((string?)e.Attribute("AutomationProperties.Name")))
            .Select(e => (string?)e.Attribute("Text") ?? "(no Text)")
            .ToList();

        Assert.True(boxes.Count >= 3, $"{View}: expected the name, PWM frequency and scale-expression boxes, found {boxes.Count}.");
        Assert.True(unnamed.Count == 0, $"{View}: text boxes with no accessible name: {string.Join(", ", unnamed)}");
    }
}
