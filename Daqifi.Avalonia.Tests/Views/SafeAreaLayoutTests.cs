using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia;
using Daqifi.Avalonia.Views.Mobile;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1124: on the iPhone a cold start in light mode flashed white, and in portrait pure black
/// bands showed above the top bar and below the tab bar.
///
/// <para>
/// The first half tests <see cref="SafeAreaLayout"/>, which gives each screen edge's inset to the
/// part of the shell at that edge. The insets are the ones an iPhone 17 Pro Max reports (62 pt at
/// the top and 34 pt at the bottom in portrait, 62 pt at each side and 21 pt at the bottom in
/// landscape). The second half reads the source, because this test project cannot host an Avalonia
/// top level (no lifetime), the way <see cref="KeyboardInsetTests"/> guards #589.
/// </para>
/// </summary>
public sealed class SafeAreaLayoutTests
{
    private const string MainView = "Daqifi.Avalonia/Views/MobileMainView.axaml";
    private const string MainCode = "Daqifi.Avalonia/Views/MobileMainView.axaml.cs";
    private const string InfoPlist = "Daqifi.Avalonia.iOS/Info.plist";
    private const string LaunchColour = "Daqifi.Avalonia.iOS/Assets.xcassets/LaunchBackground.colorset/Contents.json";
    private const string DesignTokens = "Daqifi.Avalonia/Daqifi.Desktop/Resources/DesignTokens.axaml";

    private static readonly Thickness Portrait = new(0, 62, 0, 34);
    private static readonly Thickness Landscape = new(62, 0, 62, 21);

    /// <summary>
    /// The top bar fills the status bar area: its controls start below the inset, its background
    /// starts at the screen edge.
    /// </summary>
    [Fact]
    public void The_top_bar_takes_the_top_inset() =>
        Assert.Equal(new Thickness(0, 62, 0, 0), SafeAreaLayout.TopBar(Portrait));

    /// <summary>
    /// The tab bar continues under the home indicator. Its buttons keep their full height above it.
    /// </summary>
    [Fact]
    public void The_tab_bar_takes_the_bottom_inset() =>
        Assert.Equal(new Thickness(0, 0, 0, 34), SafeAreaLayout.BottomNav(Portrait));

    /// <summary>
    /// In portrait the tab bar is below the content, so the content takes no bottom inset. If it
    /// did, a band of the shell background would show between the content and the tab bar.
    /// </summary>
    [Fact]
    public void In_portrait_the_content_takes_no_bottom_inset() =>
        Assert.Equal(new Thickness(0), SafeAreaLayout.Content(Portrait, landscape: false));

    /// <summary>
    /// In landscape the rail is at the left (the Dynamic Island side after a left turn) and reaches
    /// to the bottom edge; the content keeps clear of the right side and the home indicator.
    /// </summary>
    [Fact]
    public void In_landscape_the_rail_and_the_content_share_the_side_and_bottom_insets()
    {
        Assert.Equal(new Thickness(62, 0, 0, 21), SafeAreaLayout.SideNav(Landscape));
        Assert.Equal(new Thickness(0, 0, 62, 21), SafeAreaLayout.Content(Landscape, landscape: true));
        Assert.Equal(new Thickness(62, 0, 62, 0), SafeAreaLayout.TopBar(Landscape));
    }

    /// <summary>
    /// A right-hand drawer fills to the top, right and bottom edges; its content stays inside.
    /// </summary>
    [Fact]
    public void A_drawer_takes_the_top_right_and_bottom_insets() =>
        Assert.Equal(new Thickness(0, 0, 62, 21), SafeAreaLayout.Drawer(Landscape));

    /// <summary>No insets (desktop, the capture harness, Android before 15): nothing moves.</summary>
    [Fact]
    public void Zero_insets_change_nothing()
    {
        Assert.Equal(default, SafeAreaLayout.TopBar(default));
        Assert.Equal(default, SafeAreaLayout.SideNav(default));
        Assert.Equal(default, SafeAreaLayout.BottomNav(default));
        Assert.Equal(default, SafeAreaLayout.Content(default, landscape: true));
        Assert.Equal(default, SafeAreaLayout.Content(default, landscape: false));
        Assert.Equal(default, SafeAreaLayout.Drawer(default));
    }

    /// <summary>
    /// The top level must not pad the shell. If it does, the shell is inside the safe area again,
    /// the native window shows black outside it, and the insets are applied twice.
    /// </summary>
    [Fact]
    public void The_top_level_does_not_pad_the_shell()
    {
        var root = XDocument.Parse(BindingFacts.Source(MainView)).Root!;
        Assert.Equal("False", root.Attribute("TopLevel.AutoSafeAreaPadding")?.Value);
    }

    /// <summary>
    /// The shell reads the insets on every platform, not only on Android, and applies them when they
    /// change and when the orientation changes.
    /// </summary>
    [Fact]
    public void The_shell_applies_the_insets_on_every_platform_and_after_rotation()
    {
        var code = BindingFacts.CodeOnly(BindingFacts.Source(MainCode));
        Assert.Contains("_insets = _backSource?.InsetsManager;", code, StringComparison.Ordinal);
        Assert.Matches(@"OnSafeAreaChanged\(object\? sender, SafeAreaChangedArgs e\)\s*\{\s*ApplySafeArea\(\);", code);
        Assert.Matches(@"BottomNav\.IsVisible = !landscape;\s*ApplySafeArea\(\);", code);
        foreach (var part in new[] { "TopBar.Padding", "SideNav.Padding", "BottomNav.Padding", "ContentSlot.Margin",
                     "SettingsDrawer.Padding", "NotificationsDrawer.Padding", "LicensesOverlay.Padding" })
        {
            Assert.Contains(part + " =", code, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The launch screen names a colour, so iOS does not draw its white system background in light
    /// mode. ITMS-90475 needs the dictionary form, so the key stays a dict.
    /// </summary>
    [Fact]
    public void The_launch_screen_names_the_launch_background_colour()
    {
        var plist = XDocument.Parse(BindingFacts.Source(InfoPlist), LoadOptions.None);
        var dict = plist.Root!.Element("dict")!.Elements().ToList();
        var key = dict.FindIndex(e => e.Name == "key" && e.Value == "UILaunchScreen");
        Assert.True(key >= 0, "Info.plist has no UILaunchScreen key.");
        var launch = dict[key + 1];
        Assert.Equal("dict", launch.Name.LocalName);
        var entries = launch.Elements().ToList();
        var colour = entries.FindIndex(e => e.Name == "key" && e.Value == "UIColorName");
        Assert.True(colour >= 0, "UILaunchScreen names no UIColorName.");
        Assert.Equal("LaunchBackground", entries[colour + 1].Value);
    }

    /// <summary>
    /// The launch colour is the app's Surface colour, so the launch screen and the first frame of
    /// the app are one colour.
    /// </summary>
    [Fact]
    public void The_launch_background_is_the_surface_colour()
    {
        using var json = JsonDocument.Parse(BindingFacts.Source(LaunchColour));
        var components = json.RootElement.GetProperty("colors")[0].GetProperty("color").GetProperty("components");
        int Channel(string name) => Convert.ToInt32(components.GetProperty(name).GetString(), 16);
        var launch = $"#{Channel("red"):X2}{Channel("green"):X2}{Channel("blue"):X2}";

        var surface = Regex.Match(BindingFacts.Source(DesignTokens), @"x:Key=""Surface""\s+Color=""(#[0-9A-Fa-f]{6})""");
        Assert.True(surface.Success, "DesignTokens.axaml has no Surface brush.");
        Assert.Equal(surface.Groups[1].Value.ToUpperInvariant(), launch);
    }
}
