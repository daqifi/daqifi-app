using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Debug mode lives in the Settings drawer, not in the top bar (#1121). The top bar is in every
/// screenshot of the window, and a bug icon labelled DEBUG beside Settings and Help made the app
/// look unfinished to a new user. The switch must stay reachable for support, and the CONSOLE
/// button must stay in the top bar while debug mode is on. The compiler checks the binding names;
/// it does not check where a control sits, so these rows pin the placement.
/// </summary>
public class DebugModePlacementTests
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/MainWindow.axaml";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XElement Root() =>
        XDocument.Parse(BindingFacts.Source(View)).Root
        ?? throw new InvalidOperationException($"{View} has no root element.");

    private static string? Attr(XElement e, XName name) => e.Attribute(name)?.Value;

    /// <summary>The top bar: the panel that holds the Settings button.</summary>
    private static XElement TopBar() =>
        Root().Descendants().Single(e => Attr(e, Xaml + "Name") == "SettingsButton").Parent!;

    [Fact]
    public void The_top_bar_has_no_debug_mode_toggle()
    {
        var bar = TopBar();

        Assert.DoesNotContain(bar.Descendants(), e => Attr(e, "IsChecked")?.Contains("IsDebugModeEnabled") == true);
        Assert.DoesNotContain(bar.Descendants(), e => Attr(e, "AutomationProperties.Name") == "Debug mode");
        Assert.DoesNotContain(bar.Descendants(), e => Attr(e, "Text") == "DEBUG");
    }

    [Fact]
    public void The_settings_drawer_has_the_debug_mode_switch()
    {
        var debug = Root().Descendants().Single(e => Attr(e, "AutomationProperties.Name") == "Debug mode");

        Assert.Equal("ToggleSwitch", debug.Name.LocalName);
        Assert.Equal("{Binding IsDebugModeEnabled, Mode=TwoWay}", Attr(debug, "IsChecked"));
        Assert.Contains(debug.Ancestors(), e => Attr(e, "IsVisible") == "{Binding IsAppSettingsOpen}");
    }

    /// <summary>
    /// The console stays one click away for support, and only while debug mode is on. A deleted
    /// <c>IsVisible</c> binding would show it to every user, which no compiler check sees.
    /// </summary>
    [Fact]
    public void The_console_button_stays_in_the_top_bar_while_debug_mode_is_on()
    {
        var console = TopBar().Elements().Single(e => Attr(e, "AutomationProperties.Name") == "Debug console");

        Assert.Equal("{Binding IsDebugModeEnabled}", Attr(console, "IsVisible"));
    }

    /// <summary>
    /// The log summary (message counts and latencies) and the two hidden texts for UI tests are for
    /// support, too. Every customer saw the button, and a screen reader could read the texts (#1901).
    /// </summary>
    [Theory]
    [InlineData("LiveGraphPane.axaml", "AutomationProperties.Name", "Log summary (debug)")]
    [InlineData("LiveGraphPane.axaml", "AutomationProperties.AutomationId", "PlotStatsText")]
    [InlineData("LoggedDataPanePrototype.axaml", "AutomationProperties.AutomationId", "LoggedSessionStatsText")]
    public void What_only_support_needs_shows_only_while_debug_mode_is_on(string view, string attribute, string value)
    {
        var control = XDocument.Parse(BindingFacts.Source($"Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/{view}"))
            .Descendants().Single(e => Attr(e, attribute) == value);

        Assert.Equal("{Binding IsDebugModeEnabled}", Attr(control, "IsVisible"));
    }
}
