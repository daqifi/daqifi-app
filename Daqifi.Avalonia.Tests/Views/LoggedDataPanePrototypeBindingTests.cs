using System.Xml.Linq;
using Avalonia.Controls;
using Daqifi.Desktop.View.Prototype;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards what makes <c>LoggedDataPanePrototype.axaml</c>'s 102 bindings the XAML compiler's business
/// rather than nobody's (issue #327). The compiler owns the member names; what it cannot see is the
/// declarations being dropped or repointed, or an escape hatch reopened beneath them.
/// </summary>
public class LoggedDataPanePrototypeBindingTests
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/LoggedDataPanePrototype.axaml";

    /// <summary>
    /// Delete <c>x:CompileBindings</c> and all 102 bindings go back on reflection with every head still
    /// green: <c>x:DataType</c> alone changes nothing while <c>AvaloniaUseCompiledBindingsByDefault</c>
    /// is <c>false</c> (#326). Parsed, not searched: the comment in the view names both attributes.
    /// </summary>
    [Theory]
    [InlineData("DataType", "vm:DaqifiViewModel")]
    [InlineData("CompileBindings", "True")]
    public void The_pane_declares_its_data_type(string attribute, string value) =>
        BindingFacts.AssertRootDeclares(View, attribute, value);

    /// <summary>
    /// Two nested scopes are claims the compiler trusts without checking them against the object the
    /// template will meet: OxyPlot's <c>PlotBase.ShowTracker</c> assigns a <c>TrackerHitResult</c>, and
    /// a <c>ListBoxItem</c>'s DataContext is its item from <c>LoggingSessions</c>. Pinned so a
    /// plausible-looking repoint cannot quietly re-scope them.
    ///
    /// <para>
    /// Read from the parsed markup, not the raw text, so a copy of either tag in a comment cannot
    /// stand in for the live declaration (Qodo round 1 on PR #396). Every non-root <c>x:DataType</c>
    /// in the file is listed, so a third one appearing is a failure too, not a silent addition.
    /// </para>
    /// </summary>
    [Fact]
    public void The_nested_scopes_name_what_the_runtime_assigns()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;

        var nested = root.Descendants()
            .Where(element => element.Attribute(x + "DataType") is not null)
            .Select(element =>
                $"{element.Parent?.Name.LocalName}/{element.Name.LocalName}"
                + $"[{element.Attribute("TargetType")?.Value}] {element.Attribute(x + "DataType")!.Value}")
            .OrderBy(declaration => declaration, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(
            [
                "ListBox.ItemContainerTheme/ControlTheme[ListBoxItem] logger:LoggingSession",
                "PlotView.DefaultTrackerTemplate/ControlTemplate[] oxycore:TrackerHitResult",
            ],
            nested);
    }

    [Fact]
    public void The_view_opens_no_escape_hatch() => BindingFacts.AssertNoEscapeHatch(View);

    /// <summary>
    /// The session drawer's NAME box must not bind its text to <c>LoggingSession.Name</c> (#681).
    /// That getter returns "Session {ID}" for an empty name, so a binding filled the box again the
    /// moment the user emptied it, with the caret at the start, and the next name typed was saved as
    /// "Pump testSession 2". The code-behind shows the name instead, and only when an edit ends: on
    /// LostFocus, on Enter, or when the drawer closes.
    ///
    /// <para>
    /// Markup only. What the box does under real key events is HeadlessBench's
    /// <c>--scripted session-name-box</c> (row LOGGED-NAME), which CI runs; this row is the quick
    /// signal that the binding came back, or that one of the two handlers that end an edit fell off.
    /// </para>
    /// </summary>
    [Fact]
    public void The_session_name_box_is_not_bound_to_the_name_getter_and_ends_an_edit_on_leave_and_enter()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var box = XDocument.Parse(BindingFacts.Source(View)).Root!
            .Descendants()
            .Single(element => element.Attribute(x + "Name")?.Value == "SessionNameTextBox");

        Assert.Equal("TextBox", box.Name.LocalName);
        Assert.Null(box.Attribute("Text"));
        Assert.DoesNotContain(box.Elements(), element => element.Name.LocalName == "TextBox.Text");
        // TextChanging, not TextChanged: TextChanged arrives later, through the dispatcher, after the
        // pane's own write has ended, so the handler cannot tell that write from typing. Two such
        // deferred events saved names the user never typed (#681, and in review of #684 an empty
        // name over a saved one on a tab switch).
        Assert.Equal("OnSessionNameChanged", box.Attribute("TextChanging")?.Value);
        Assert.Null(box.Attribute("TextChanged"));
        Assert.Equal("OnSessionNameLostFocus", box.Attribute("LostFocus")?.Value);
        Assert.Equal("OnSessionNameKeyDown", box.Attribute("KeyDown")?.Value);
    }

    /// <summary>
    /// With a session open the plot area gets 3/4 of the height (#771). With none open it is only as
    /// high as its empty state, so the session list fills the pane (#806): at 800 x 600 the list
    /// showed one row under a 350 px area that said only "No session selected".
    /// </summary>
    [Fact]
    public void The_plot_row_is_three_quarters_with_a_session_open_and_fits_the_empty_state_without()
    {
        Assert.Equal(new GridLength(3, GridUnitType.Star), LoggedDataPanePrototype.PlotRowHeight(sessionOpen: true));
        Assert.Equal(GridLength.Auto, LoggedDataPanePrototype.PlotRowHeight(sessionOpen: false));
    }

    /// <summary>
    /// The code-behind sizes the plot row from the "nothing open" panel's IsVisible (#806), so that
    /// panel must stay named and keyed on IsSessionOpen. The badge shows only for an open session,
    /// or it would take most of the short area.
    /// </summary>
    [Fact]
    public void The_no_session_state_drives_the_plot_row_and_hides_the_badge()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var noSession = root.Descendants()
            .Single(element => element.Attribute(x + "Name")?.Value == "NoSessionOpenState");

        Assert.Equal("{Binding !DbLogger.IsSessionOpen}", noSession.Attribute("IsVisible")?.Value);
        var badge = noSession.Parent!.Elements()
            .Single(element => element.Attribute("Classes")?.Value == "emptyBadge");
        Assert.Equal("{Binding DbLogger.IsSessionOpen}", badge.Attribute("IsVisible")?.Value);
    }

    /// <summary>
    /// A session that could not be read leaves none open, so the user clicked a session and read "NO
    /// SESSION SELECTED". The same panel must say what occurred instead, with one text or the other.
    /// </summary>
    [Fact]
    public void A_session_that_cannot_be_read_does_not_say_that_none_is_selected()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var noSession = XDocument.Parse(BindingFacts.Source(View)).Root!.Descendants()
            .Single(element => element.Attribute(x + "Name")?.Value == "NoSessionOpenState");
        string? ShownWith(string title) => noSession.Descendants()
            .SingleOrDefault(element => element.Attribute("Text")?.Value == title)?
            .Parent!.Attribute("IsVisible")?.Value;

        Assert.Equal("{Binding DbLogger.SessionOpenFailed}", ShownWith("SESSION NOT LOADED"));
        Assert.Equal("{Binding !DbLogger.SessionOpenFailed}", ShownWith("NO SESSION SELECTED"));
    }

    /// <summary>
    /// Issue #986: the segments said APP LOGS and DEVICE LOGS, which a new user reads as the app's
    /// diagnostic log. The empty state said "Start logging", but since #845 START records nothing;
    /// it must name the Live Graph's REC switch. The AutomationIds stay, so tests and tools still
    /// find the tabs.
    /// </summary>
    [Fact]
    public void The_segments_and_the_empty_state_use_the_words_the_user_sees_elsewhere()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        string? Segment(string name) => root.Descendants()
            .Single(element => element.Attribute(x + "Name")?.Value == name)
            .Attribute("Content")?.Value;

        Assert.Equal("ON THIS COMPUTER", Segment("AppLogsTab"));
        Assert.Equal("DAQiFi SD CARD", Segment("DeviceLogsTab"));

        // The words are the view model's, because they follow the recording (#1265):
        // NoSessionsStateTests has them.
        var empty = root.Descendants()
            .Single(element => element.Attribute("Text")?.Value == "{Binding LoggedData.NoSessionsTitle}")
            .Parent!;
        Assert.Equal("{Binding !LoggedData.HasLoggingSessions}", empty.Attribute("IsVisible")?.Value);
        Assert.Equal("{Binding LoggedData.NoSessionsText}", empty.Elements()
            .Single(element => element.Attribute("Classes")?.Value == "emptyBody")
            .Attribute("Text")?.Value);
        Assert.Contains("REC ON", BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/LiveGraphPane.axaml"),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #1195: the status-bar import also takes a CSV export of this app (#1125), but it said
    /// IMPORT SD LOG. Its name must not say SD only, and its tooltip must name both kinds of file.
    /// </summary>
    [Fact]
    public void The_import_button_names_both_kinds_of_file_it_takes()
    {
        var import = XDocument.Parse(BindingFacts.Source(View)).Root!.Descendants()
            .Single(element => element.Attribute("Command")?.Value == "{Binding LoggedData.ImportSdCardLogFileCommand}");

        Assert.Equal("↑  IMPORT FILE", import.Attribute("Content")?.Value);
        Assert.Equal("Import an SD card log or a CSV export of this app", import.Attribute(XName.Get("ToolTip.Tip"))?.Value);
    }

    /// <summary>
    /// Issue #1268: the drawer's INFORMATION box shows the duration text of the session row, and a
    /// dash when the duration is not known.
    /// </summary>
    [Fact]
    public void The_drawer_shows_the_duration_of_the_row_or_a_dash()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var values = XDocument.Parse(BindingFacts.Source(View)).Root!.Descendants()
            .Single(element => element.Attribute(x + "Name")?.Value == "SessionDrawer").Descendants()
            .Single(element => element.Attribute("Text")?.Value == "DURATION")
            .ElementsAfterSelf()
            .Select(element => (element.Attribute("Text")?.Value, element.Attribute("IsVisible")?.Value));

        Assert.Equal(
            [
                ("{Binding LoggedData.SelectedLoggingSession.DurationDisplay}", "{Binding LoggedData.SelectedLoggingSession.HasDurationDisplay}"),
                ("—", "{Binding !LoggedData.SelectedLoggingSession.HasDurationDisplay}"),
            ],
            values);
    }
}
