using System.Globalization;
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
        .Element(XName.Get("CoverGrid", "using:Daqifi.Avalonia.Views"))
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
    [InlineData("IsVisible", "{Binding ShowBusyOverlay}")]
    [InlineData("IsVisible", "{Binding IsViewerOpen}")]
    [InlineData("DataContext", "{Binding ConfirmOverlay}")] // The ConfirmQuestion control.
    public void Every_overlay_spans_the_banner_row(string attribute, string binding)
    {
        var overlay = Assert.Single(PaneGrid().Elements(), e => (string?)e.Attribute(attribute) == binding);

        Assert.Equal("2", (string?)overlay.Attribute("Grid.RowSpan"));
    }

    [Fact]
    public async Task The_close_button_clears_the_status()
    {
        var appLogs = new LoggedSessionsMobileViewModel(() => Array.Empty<LoggingSession>(),
            action => { action(); return Task.CompletedTask; });
        await Eventually.True(() => appLogs.Loaded && !appLogs.IsBusy);

        appLogs.StatusMessage = "Exported 1 session to Session 5.csv.";
        appLogs.DismissStatusCommand.Execute(null);

        Assert.Equal(string.Empty, appLogs.StatusMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_picker_that_does_not_open_says_what_to_do_next(bool all)
    {
        var session = new LoggingSession { ID = 5, Name = "Session 5" };
        var appLogs = new LoggedSessionsMobileViewModel(() => [session],
            action => { action(); return Task.CompletedTask; })
        {
            SaveFileResolver = _ => throw new InvalidOperationException("no picker"),
            SaveFolderResolver = () => throw new InvalidOperationException("no picker"),
        };
        await Eventually.True(() => appLogs.Loaded && !appLogs.IsBusy);

        await (all ? appLogs.ExportAllCommand.ExecuteAsync(null) : appLogs.ExportSessionCommand.ExecuteAsync(session));

        Assert.EndsWith(" Nothing was exported. Try again.", appLogs.StatusMessage);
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

    /// <summary>
    /// Review of PR #1133: the banner cannot scroll, and a 240-character file name pushed the
    /// recovery text below a landscape phone screen. A long name is cut in the middle, so the
    /// whole message, the recovery text included, stays short.
    /// </summary>
    [Fact]
    public void A_long_file_name_is_cut_in_the_middle_and_the_recovery_text_stays()
    {
        var name = "Bench run " + new string('W', 230) + " (2).csv";

        var message = LoggedSessionsMobileViewModel.SingleExportStatus(
            StorageExportWriter.ReplaceOutcome.EarlierContentLost, name);
        var shown = LoggedSessionsMobileViewModel.ShownName(name);

        Assert.Equal(LoggedSessionsMobileViewModel.MaxShownNameLength, shown.Length);
        Assert.StartsWith("Bench run W", shown, StringComparison.Ordinal);
        Assert.EndsWith("WWW (2).csv", shown, StringComparison.Ordinal);
        Assert.Contains("…", shown, StringComparison.Ordinal);
        Assert.Equal(
            $"Couldn't export to {shown}, and its earlier content could not be put back. {LoggedSessionsMobileViewModel.ExportRetryHint}",
            message);
    }

    [Fact]
    public void A_long_folder_name_and_file_name_in_an_export_all_are_cut_too()
    {
        var folder = new string('F', 200);
        var file = new string('R', 200) + ".csv";

        Assert.Equal(
            $"Exported 1 session to the folder {LoggedSessionsMobileViewModel.ShownName(folder)} as {LoggedSessionsMobileViewModel.ShownName(file)}.",
            LoggedSessionsMobileViewModel.ExportAllStatus([file], 1, folder));
    }

    [Theory]
    [InlineData("Session 5.csv")]
    [InlineData("0123456789012345678901234567890123456789")] // exactly the limit
    public void A_name_that_fits_is_shown_whole(string name) =>
        Assert.Equal(name, LoggedSessionsMobileViewModel.ShownName(name));

    /// <summary>The cut is by text element, so it never splits an emoji or a combined letter.</summary>
    [Fact]
    public void The_cut_never_splits_a_text_element()
    {
        var name = string.Concat(Enumerable.Repeat("\U0001F600e\u0301", 40)) + ".csv";

        var shown = new StringInfo(LoggedSessionsMobileViewModel.ShownName(name));

        Assert.Equal(LoggedSessionsMobileViewModel.MaxShownNameLength, shown.LengthInTextElements);
        Assert.StartsWith(shown.SubstringByTextElements(0, 27), name, StringComparison.Ordinal);
        Assert.EndsWith(shown.SubstringByTextElements(28, 12), name, StringComparison.Ordinal);
    }
}
