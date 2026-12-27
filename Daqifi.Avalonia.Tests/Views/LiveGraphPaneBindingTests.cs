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
        Assert.Equal("{Binding IsLogToDeviceMode}", (string?)note.Attribute("IsVisible"));
        var gates = Gates(note);
        Assert.Contains("{Binding !IsLogging}", gates);
        Assert.Contains("{Binding !!ConnectedDevices.Count}", gates);
    }

    /// <summary>
    /// Issue #860: each empty state with a device has its own headline, under the gates of that
    /// state only. Before, one "NO CHANNELS STREAMING" headline covered all three states, so for
    /// the 2-3 s before the first sample it showed next to the LIVE chip. The starting headline is
    /// tied to <c>IsLogging</c> alone, not to the channel count, so no "NO CHANNELS" text can show
    /// while a stream runs. The rendered result is checked by the HeadlessBench LIVE-FIRST row.
    /// </summary>
    [Theory]
    [InlineData("NO CHANNELS STREAMING", "{Binding !IsLogging}", "{Binding !ActiveInputChannels.Count}")]
    [InlineData("READY TO STREAM", "{Binding !IsLogging}", "{Binding !!ActiveInputChannels.Count}")]
    [InlineData("STARTING STREAM", "{Binding IsLogging}", null)]
    public void Each_empty_state_has_its_own_headline(string headline, string sessionGate, string? channelGate)
    {
        var title = EmptyStateText(headline);
        Assert.Equal("emptyTitle", (string?)title.Attribute("Classes"));

        var gates = Gates(title);
        Assert.Contains("{Binding !!ConnectedDevices.Count}", gates);
        Assert.Contains(sessionGate, gates);
        Assert.DoesNotContain(sessionGate == "{Binding IsLogging}" ? "{Binding !IsLogging}" : "{Binding IsLogging}", gates);
        if (channelGate is null)
        {
            Assert.DoesNotContain(gates, g => g.Contains("ActiveInputChannels", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains(channelGate, gates);
        }
    }

    /// <summary>
    /// Issue #860: the starting state shows a progress bar and one body line, in the same panel as
    /// its headline, so they show and hide together. The body line is "waiting" until the first
    /// sample is overdue, then a troubleshooting hint; never both, never neither.
    /// </summary>
    [Fact]
    public void The_starting_state_shows_progress_and_the_waiting_line_or_the_hint()
    {
        var panel = EmptyStateText("STARTING STREAM").Parent!;
        Assert.Equal("{Binding IsLogging}", (string?)panel.Attribute("IsVisible"));

        var progress = panel.Elements().Single(e => e.Name.LocalName == "ProgressBar");
        Assert.Equal("True", (string?)progress.Attribute("IsIndeterminate"));
        Assert.Null(progress.Attribute("IsVisible"));

        var waiting = panel.Elements().Single(e => e.Name.LocalName == "TextBlock"
                                                   && (string?)e.Attribute("Text") == "Waiting for the first sample from the device.");
        Assert.Equal(
            ["!IsFirstSampleOverdue", "!IsLogToDeviceMode"],
            waiting.Descendants().Select(e => (string?)e.Attribute("Path")).OfType<string>());

        // The words depend on the connection (#1262), so the view model gives them.
        var hint = panel.Elements().Single(e => e.Name.LocalName == "TextBlock"
                                                && (string?)e.Attribute("Text") == "{Binding FirstSampleOverdueHint}");
        Assert.Equal("{Binding IsFirstSampleOverdue}", (string?)hint.Attribute("IsVisible"));
        Assert.Equal("emptyBody", (string?)hint.Attribute("Classes"));

        // A log to the SD card has its own headline and line: no sample comes here (#1641).
        Assert.Equal("{Binding !IsLogToDeviceMode}", (string?)EmptyStateText("STARTING STREAM").Attribute("IsVisible"));
        foreach (var text in new[] { "STARTING LOG", "Waiting for the device to start the log on its SD card." })
        {
            var line = panel.Elements().Single(e => (string?)e.Attribute("Text") == text);
            Assert.Equal("{Binding IsLogToDeviceMode}", (string?)line.Attribute("IsVisible"));
        }
    }

    /// <summary>
    /// Issue #888: with no input channel on, the CHANNELS legend says "No device connected." when
    /// no device is connected (after a USB drop, "No inputs selected." was wrong), and the old
    /// line only with a device. Both sit under the no-channel gate, so neither shows over the list.
    /// </summary>
    [Theory]
    [InlineData("No device connected.", "{Binding !ConnectedDevices.Count}")]
    [InlineData("No inputs selected.", "{Binding !!ConnectedDevices.Count}")]
    public void The_legend_empty_line_says_whether_a_device_is_connected(string text, string deviceGate)
    {
        var line = EmptyStateText(text);
        Assert.Equal(deviceGate, (string?)line.Attribute("IsVisible"));
        Assert.Equal("{Binding !ActiveInputChannels.Count}", (string?)line.Parent!.Attribute("IsVisible"));
        Assert.Equal(2, Gates(line).Count);
    }

    [Fact]
    public void A_retained_trace_offers_an_input_picker_uncovered_by_the_empty_legend()
    {
        var button = EmptyStateButton("ChooseRetainedTraceInput");
        Assert.Equal("{Binding ChooseChannelsCommand}", (string?)button.Attribute("Command"));
        Assert.Contains("{Binding !ActiveInputChannels.Count}", Gates(button));
        var gates = button.Descendants().Select(e => (string?)e.Attribute("Path")).OfType<string>();
        Assert.Equal(["!!ConnectedDevices.Count", "Plotter.HasPlotData", "!IsLogging"], gates);

        // A transparent scroll viewer in front of the empty state would swallow the click.
        var list = button.Document!.Descendants()
            .Single(e => (string?)e.Attribute("ItemsSource") == "{Binding LegendChannels}");
        Assert.Contains("{Binding !!ActiveInputChannels.Count}", Gates(list));
    }

    private static List<string> Gates(XElement element) =>
        element.AncestorsAndSelf()
            .Select(a => (string?)a.Attribute("IsVisible"))
            .OfType<string>()
            .ToList();

    private static XElement EmptyStateText(string text) =>
        XDocument.Parse(BindingFacts.Source(View)).Descendants()
            .Single(e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute("Text") == text);

    private static readonly XName AutomationName = "AutomationProperties.Name";

    private static XElement EmptyStateButton(string automationId) =>
        XDocument.Parse(BindingFacts.Source(View)).Descendants()
            .Single(e => e.Name.LocalName == "Button"
                         && (string?)e.Attribute("AutomationProperties.AutomationId") == automationId);
}
