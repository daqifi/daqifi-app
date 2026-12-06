using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards what makes <c>LiveGraphPane.axaml</c>'s 40 bindings the XAML compiler's business rather
/// than nobody's (issue #327). The compiler owns the member names; what it cannot see is the
/// declarations being dropped, or an escape hatch reopened beneath them.
/// </summary>
public class LiveGraphPaneBindingTests
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/LiveGraphPane.axaml";

    /// <summary>
    /// Delete <c>x:CompileBindings</c> and all 40 bindings go back on reflection with every head still
    /// green: <c>x:DataType</c> alone changes nothing while <c>AvaloniaUseCompiledBindingsByDefault</c>
    /// is <c>false</c> (#326). Parsed, not searched: the comment in the view names both attributes.
    /// </summary>
    [Theory]
    [InlineData("DataType", "vm:DaqifiViewModel")]
    [InlineData("CompileBindings", "True")]
    public void The_pane_declares_its_data_type(string attribute, string value) =>
        BindingFacts.AssertRootDeclares(View, attribute, value);

    /// <summary>
    /// The tracker template's scope is a claim the compiler trusts without checking it against what
    /// <c>PlotBase.ShowTracker</c> actually assigns — a <c>TrackerHitResult</c>. Pinned so a
    /// plausible-looking repoint cannot quietly re-scope the three tracker bindings.
    /// </summary>
    [Fact]
    public void The_tracker_template_is_scoped_to_what_OxyPlot_assigns() =>
        BindingFacts.AssertBinds(View, "<ControlTemplate x:DataType=\"oxycore:TrackerHitResult\">");

    [Fact]
    public void The_view_opens_no_escape_hatch() => BindingFacts.AssertNoEscapeHatch(View);

    /// <summary>
    /// Issue #835: each empty-state button runs its command and sits under the visibility gates of
    /// its own state, and only that state. CHOOSE CHANNELS and START WITH AI0 show when no input
    /// channel is on; START shows when one is on; none of them shows during a session. The rendered
    /// result is checked end to end by the HeadlessBench LIVE-FIRST row; this pins the markup, so a
    /// button moved into the wrong panel fails here without a run of the rig.
    /// </summary>
    [Theory]
    [InlineData("ChooseChannelsButtonLiveGraph", "{Binding ChooseChannelsCommand}", "{Binding !ActiveInputChannels.Count}")]
    [InlineData("StartWithAi0ButtonLiveGraph", "{Binding StartWithFirstChannelCommand}", "{Binding !ActiveInputChannels.Count}")]
    [InlineData("StartLiveViewButtonLiveGraph", "{Binding StartLiveViewCommand}", "{Binding !!ActiveInputChannels.Count}")]
    public void Each_empty_state_button_runs_its_command_in_its_own_state(string automationId, string command, string channelGate)
    {
        var button = EmptyStateButton(automationId);
        Assert.Equal(command, (string?)button.Attribute("Command"));

        var gates = button.Ancestors()
            .Select(a => (string?)a.Attribute("IsVisible"))
            .OfType<string>()
            .ToList();
        Assert.Contains(channelGate, gates);
        Assert.Contains("{Binding !IsLogging}", gates);
        Assert.Contains("{Binding !!ConnectedDevices.Count}", gates);
    }

    /// <summary>
    /// Since #845 the start buttons start a live preview, which records nothing, and each says so
    /// to a screen reader; before, they recorded a session and said that.
    /// </summary>
    [Theory]
    [InlineData("StartWithAi0ButtonLiveGraph")]
    [InlineData("StartLiveViewButtonLiveGraph")]
    public void A_button_that_starts_the_live_view_says_it_records_nothing(string automationId)
    {
        var name = (string?)EmptyStateButton(automationId).Attribute(AutomationName);
        Assert.NotNull(name);
        Assert.Contains("records nothing", name, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Records a session", name, StringComparison.Ordinal);
    }

    [Fact]
    public void The_start_label_says_it_is_a_preview() =>
        Assert.Equal("START LIVE PREVIEW",
            (string?)EmptyStateButton("StartLiveViewButtonLiveGraph").Attribute("Content"));

    /// <summary>
    /// In Log to Device mode the start buttons switch the mode first (review of #839), and the
    /// empty state says so, only in that mode and only while no session runs.
    /// </summary>
    [Fact]
    public void The_mode_switch_is_announced_only_in_Log_to_Device_mode()
    {
        var note = XDocument.Parse(BindingFacts.Source(View)).Descendants()
            .Single(e => e.Name.LocalName == "TextBlock"
                         && ((string?)e.Attribute("Text"))?.StartsWith("Logging mode is Log to Device.", StringComparison.Ordinal) == true);
        var paths = note.Descendants().Where(e => e.Name.LocalName == "Binding")
            .Select(b => (string?)b.Attribute("Path"))
            .ToList();
        Assert.Equal(["IsLogToDeviceMode", "!IsLogging"], paths);
        Assert.Contains("{Binding !!ConnectedDevices.Count}",
            note.Ancestors().Select(a => (string?)a.Attribute("IsVisible")).OfType<string>());
    }

    private static readonly XName AutomationName = "AutomationProperties.Name";

    private static XElement EmptyStateButton(string automationId) =>
        XDocument.Parse(BindingFacts.Source(View)).Descendants()
            .Single(e => e.Name.LocalName == "Button"
                         && (string?)e.Attribute("AutomationProperties.AutomationId") == automationId);
}
