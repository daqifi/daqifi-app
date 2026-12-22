using System.Xml.Linq;
using Avalonia.Interactivity;
using Daqifi.Avalonia.Views.Mobile;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1217: the phone empty states used three designs. Live Graph had no badge and a Title Case
/// title, the Logged Data badge icon was white, and Channels had a hint line with no action. Every
/// phone tab now shows the one <see cref="MobileEmptyState"/> control. These tests parse the markup,
/// so a comment cannot hide an element; this project builds no controls. That the Scan for devices
/// button shows Live Graph and starts a scan in the real shell is checked by AvaloniaCapture
/// (<c>CheckEmptyStateScanGoesToLiveGraph</c>).
/// </summary>
public class MobileEmptyStateTests
{
    private const string Control = "Daqifi.Avalonia/Views/Mobile/MobileEmptyState.axaml";

    private static XElement Root(string view) => XDocument.Parse(BindingFacts.Source(view)).Root!;

    /// <summary>Every phone view: <c>Daqifi.Avalonia/Views</c> holds only the phone views.</summary>
    public static TheoryData<string> PhoneViews()
    {
        var root = BindingFacts.RepoRoot();
        return new(Directory.EnumerateFiles(Path.Combine(root, "Daqifi.Avalonia", "Views"), "*.axaml", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(path => path != Control)
            .Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// No phone view builds an empty state of its own: the emptyBadge, emptyTitle and emptyBody
    /// classes are used only in the shared control. A copy is how the white icon and the missing
    /// badge came in.
    /// </summary>
    [Theory]
    [MemberData(nameof(PhoneViews))]
    public void A_phone_view_uses_the_shared_empty_state(string view)
    {
        var copies = Root(view).Descendants()
            .Where(e => ((string?)e.Attribute("Classes") ?? "").Split(' ')
                .Any(c => c is "emptyBadge" or "emptyTitle" or "emptyBody"))
            .Select(e => e.Name.LocalName)
            .ToList();

        Assert.True(copies.Count == 0,
            $"{view} builds its own empty state ({string.Join(", ", copies)}); use mobile:MobileEmptyState.");
    }

    /// <summary>The badge icon is grey, as on the desktop: it set no Foreground on Logged Data.</summary>
    [Fact]
    public void The_badge_icon_is_grey()
    {
        var badge = Assert.Single(Root(Control).Descendants(), e => (string?)e.Attribute("Classes") == "emptyBadge");
        var icon = Assert.Single(badge.Elements());
        Assert.Equal("Icon", icon.Name.LocalName);
        Assert.Equal("{DynamicResource TextTertiary}", (string?)icon.Attribute("Foreground"));
    }

    /// <summary>
    /// Each tab shows the state, and the tabs that need a device show the Scan for devices button.
    /// Live Graph has no button, because its Scan for devices button is on the same screen.
    /// </summary>
    [Theory]
    [InlineData("Daqifi.Avalonia/Views/MobileShellView.axaml", "{Binding PlotPlaceholderTitle}", false)]
    [InlineData("Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml", "NO DEVICE CONNECTED", true)]
    [InlineData("Daqifi.Avalonia/Views/Mobile/DeviceLogsMobileView.axaml", "NO DEVICE CONNECTED", true)]
    [InlineData("Daqifi.Avalonia/Views/Mobile/LoggedSessionsMobileView.axaml", "{Binding NoSessionsTitle}", false)]
    [InlineData("Daqifi.Avalonia/Views/Mobile/ProfilesMobileView.axaml", "NO PROFILES SAVED", false)]
    public void Each_tab_shows_the_shared_state(string view, string title, bool scan)
    {
        var state = Assert.Single(Root(view).Descendants(), e => e.Name.LocalName == nameof(MobileEmptyState));
        Assert.Equal(title, (string?)state.Attribute("Title"));
        Assert.False(string.IsNullOrEmpty((string?)state.Attribute("Icon")), $"{view}: the state has no icon.");
        Assert.False(string.IsNullOrEmpty((string?)state.Attribute("Body")), $"{view}: the state has no body.");
        Assert.Equal(scan, (string?)state.Attribute("ShowScanButton") == "True");
    }

    /// <summary>
    /// The button goes somewhere: it raises a bubbling <see cref="MobileEmptyState.ScanRequestedEvent"/>,
    /// and <c>MobileMainView</c> handles it by showing Live Graph and starting a scan. A tunnel or
    /// direct event would never reach the shell.
    /// </summary>
    [Fact]
    public void The_scan_button_raises_a_bubbling_request_to_the_shell()
    {
        var button = Assert.Single(Root(Control).Descendants(), e => e.Name.LocalName == "Button");
        Assert.Equal("Scan for devices", (string?)button.Attribute("Content"));
        Assert.Equal("OnScan", (string?)button.Attribute("Click"));

        Assert.Equal(RoutingStrategies.Bubble, MobileEmptyState.ScanRequestedEvent.RoutingStrategies);
        Assert.Contains(
            "AddHandler(Mobile.MobileEmptyState.ScanRequestedEvent, (_, _) => ShowStreamAndScan());",
            BindingFacts.Source("Daqifi.Avalonia/Views/MobileMainView.axaml.cs"),
            StringComparison.Ordinal);
    }
}
