using System.Xml.Linq;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #1123: on the phone, the result of an Export, a Share or a Delete in Logged Data was the last item
/// of the scrolled session list. With more than about three sessions it was below the screen, so a
/// good export looked like nothing occurred. Its failures also said "see logs", and the phone app has
/// no place to read the logs. The result is now a banner pinned below the list, with a close button,
/// and every failure says what to do next.
/// </summary>
/// <remarks>The markup is parsed, not searched: the comments in the view name the same members.</remarks>
public class MobileLoggedDataStatusBannerTests
{
    private const string View = "Daqifi.Avalonia/Views/Mobile/LoggedSessionsMobileView.axaml";
    private const string ViewModel = "Daqifi.Avalonia/Views/Mobile/LoggedSessionsMobileViewModel.cs";

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XElement PaneGrid() =>
        (XDocument.Parse(BindingFacts.Source(View)).Root
         ?? throw new InvalidOperationException($"{View} has no root element."))
        .Element(Avalonia + "Grid")
        ?? throw new InvalidOperationException($"{View} has no root Grid.");

    private static bool BindsStatusMessage(XElement element) =>
        element.Attributes().Any(a => a.Value.Contains("{Binding StatusMessage", StringComparison.Ordinal));

    [Fact]
    public void The_status_banner_is_pinned_below_the_list_and_not_inside_its_ScrollViewer()
    {
        var pane = PaneGrid();
        var banner = Assert.Single(pane.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == "StatusBanner");

        Assert.Same(pane, banner.Parent);
        Assert.Equal("*,Auto", (string?)pane.Attribute("RowDefinitions"));
        Assert.Equal("1", (string?)banner.Attribute("Grid.Row"));
        Assert.True(BindsStatusMessage(banner), "The banner must show and hide with StatusMessage.");
        Assert.Contains(banner.Descendants(Avalonia + "TextBlock"), BindsStatusMessage);
        Assert.Contains(banner.Descendants(Avalonia + "Button"),
            b => (string?)b.Attribute("Command") == "{Binding DismissStatusCommand}");

        var list = Assert.Single(pane.Elements(Avalonia + "ScrollViewer"));
        Assert.Null(list.Attribute("Grid.Row"));
        Assert.DoesNotContain(list.DescendantsAndSelf(), BindsStatusMessage);
    }

    /// <summary>The overlays must still cover the whole pane, the banner row included.</summary>
    [Theory]
    [InlineData("{Binding ShowBusyOverlay}")]
    [InlineData("{Binding IsViewerOpen}")]
    [InlineData("{Binding ConfirmOverlay.IsOpen}")]
    public void Every_overlay_spans_the_banner_row(string isVisible)
    {
        var overlay = Assert.Single(PaneGrid().Elements(), e => (string?)e.Attribute("IsVisible") == isVisible);

        Assert.Equal("2", (string?)overlay.Attribute("Grid.RowSpan"));
    }

    [Fact]
    public async Task The_close_button_clears_the_status()
    {
        var appLogs = new LoggedSessionsMobileViewModel(() => Array.Empty<LoggingSession>(),
            action => { action(); return Task.CompletedTask; });
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!appLogs.Loaded || appLogs.IsBusy)
        {
            Assert.True(DateTime.UtcNow < deadline, "the APP LOGS load never finished");
            await Task.Delay(10);
        }

        appLogs.StatusMessage = "Exported 1 session to Session 5.csv.";
        appLogs.DismissStatusCommand.Execute(null);

        Assert.Equal(string.Empty, appLogs.StatusMessage);
    }

    /// <summary>The phone app has no log view, so no message of this pane may send the user to one.</summary>
    [Fact]
    public void No_message_of_the_pane_says_see_logs()
    {
        var code = string.Join('\n', BindingFacts.Source(ViewModel).Split('\n')
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

        Assert.DoesNotContain("see logs", code, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_failed_export_all_says_what_to_do_next()
    {
        Assert.EndsWith(LoggedSessionsMobileViewModel.ExportRetryHint,
            LoggedSessionsMobileViewModel.ExportAllStatus([], 2, "Documents"));
        Assert.EndsWith(LoggedSessionsMobileViewModel.ExportRetryHint,
            LoggedSessionsMobileViewModel.ExportAllStatus(["Run.csv"], 2, "Documents"));
    }
}
