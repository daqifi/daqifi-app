using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using OxyPlot;
using OxyPlot.Series;
using Xunit;
using AnalogChannel = Daqifi.Desktop.Channel.AnalogChannel;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #803: the Live Graph legend cuts a long channel name with an ellipsis, and its tooltip
/// said only "Click to show/hide channel", so the full name showed nowhere. The tooltip of a legend
/// row now starts with the full name, then the device label when the row shows one.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class LegendToolTipTests
{
    private const string LiveGraph = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/LiveGraphPane.axaml";
    private const string LoggedData = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/LoggedDataPanePrototype.axaml";

    /// <summary>31 characters: longer than a legend row shows.</summary>
    private const string LongName = "Garage door light sensor, north";

    public LegendToolTipTests() => Daqifi.Desktop.App.InitializeMobile();

    [Fact]
    public void One_device_shows_the_full_name_and_the_hint()
    {
        var row = Assert.Single(LegendChannelViewModel.CreateRows([new FakeChannel(LongName, "SN1")], []));

        Assert.Equal($"{LongName}\n{LegendChannelViewModel.ToggleHint}", row.ToolTipText);
    }

    [Fact]
    public void Two_devices_add_the_device_label()
    {
        var bench = new SerialStreamingDevice("COM9") { DeviceSerialNo = "SN1", FriendlyName = "Bench Nq1" };
        var other = new SerialStreamingDevice("COM10") { DeviceSerialNo = "SN2", FriendlyName = "Kiln" };

        var rows = LegendChannelViewModel.CreateRows(
            [new FakeChannel(LongName, "SN1", 0), new FakeChannel("AI0", "SN2", 0)], [bench, other]);

        Assert.Equal($"{LongName}\nBench Nq1\n{LegendChannelViewModel.ToggleHint}", rows[0].ToolTipText);
        Assert.Equal($"AI0\nKiln\n{LegendChannelViewModel.ToggleHint}", rows[1].ToolTipText);
    }

    /// <summary>
    /// The legend rows are made again only when the set of channels changes, so a rename in the
    /// Channels drawer must reach the open row, until the legend replaces it.
    /// </summary>
    [Fact]
    public void A_channel_rename_updates_the_tooltip_until_the_row_is_disposed()
    {
        var channel = new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(5)) { Name = "AI5" };
        var row = new LegendChannelViewModel(channel);
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        channel.Name = LongName;

        Assert.Equal([nameof(LegendChannelViewModel.ToolTipText), nameof(LegendChannelViewModel.AutomationName)], raised);
        Assert.Equal(LongName, row.AutomationName);
        Assert.StartsWith(LongName + "\n", row.ToolTipText);

        row.Dispose();
        raised.Clear();
        channel.Name = "AI5";

        Assert.Empty(raised);
    }

    /// <summary>A device rename changes the device line, so the tooltip changes with it.</summary>
    [Fact]
    public void A_device_rename_updates_the_tooltip()
    {
        var bench = new SerialStreamingDevice("COM9") { DeviceSerialNo = "SN1", FriendlyName = "Bench Nq1" };
        var other = new SerialStreamingDevice("COM10") { DeviceSerialNo = "SN2" };
        var rows = LegendChannelViewModel.CreateRows(
            [new FakeChannel("AI0", "SN1", 0), new FakeChannel("AI0", "SN2", 0)], [bench, other]);
        var raised = new List<string?>();
        rows[0].PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        bench.FriendlyName = "Oven";

        Assert.Contains(nameof(LegendChannelViewModel.ToolTipText), raised);
        Assert.Contains(nameof(LegendChannelViewModel.AutomationName), raised);
        Assert.Equal("AI0, Oven", rows[0].AutomationName);
        Assert.Equal($"AI0\nOven\n{LegendChannelViewModel.ToggleHint}", rows[0].ToolTipText);
    }

    /// <summary>
    /// The Logged Data chips group under a device header that names the device, so their tooltip
    /// has the full name and the hint only.
    /// </summary>
    [Fact]
    public void A_logged_data_chip_shows_the_full_name_and_the_hint()
    {
        var series = new LineSeries();
        var item = new LoggedSeriesLegendItem(LongName, LongName, "SN1", OxyColors.Red, true, series, new PlotModel());

        Assert.Equal($"{LongName}\n{LegendChannelViewModel.ToggleHint}", item.ToolTipText);
    }

    /// <summary>
    /// Issue #824: a Logged Data chip's name sat in a horizontal StackPanel with no width limit, so a
    /// long name was never trimmed: it made the legend wide, or was cut at an edge with no "…". The
    /// name now has a MaxWidth and an ellipsis. What it renders is HeadlessBench's
    /// <c>--scripted legend-chip-trim</c> (row LOGGED-LEGEND), which CI runs with the 31-character
    /// name: this row is the quick signal that one of the two attributes fell off.
    /// </summary>
    [Fact]
    public void A_logged_data_chip_name_is_bounded_and_ends_in_an_ellipsis()
    {
        var root = System.Xml.Linq.XDocument.Parse(BindingFacts.Source(LoggedData)).Root!;
        var name = Assert.Single(root.Descendants(), e =>
            e.Name.LocalName == "TextBlock"
            && (string?)e.Attribute("Text") == "{Binding ChannelName}"
            // The chip is the Button that toggles the series; the stats table shows the same name.
            && e.Ancestors().Any(a => a.Name.LocalName == "Button"
                                      && ((string?)a.Attribute("Command"))?.Contains("ToggleLoggedSeriesVisibilityCommand") == true));

        Assert.Equal("CharacterEllipsis", (string?)name.Attribute("TextTrimming"));
        Assert.Equal("legendName", (string?)name.Attribute("Classes"));
        // Two: the usual width, and the smaller one of a narrow window (#1279).
        var maxWidths = root.Descendants()
            .Where(e => e.Name.LocalName == "Style" && (string?)e.Attribute("Selector") == "TextBlock.legendName")
            .Select(s => Assert.Single(s.Elements(), x => (string?)x.Attribute("Property") == "MaxWidth"))
            .Select(x => double.Parse((string)x.Attribute("Value")!, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
        Assert.True(maxWidths.Count == 2 && maxWidths.TrueForAll(w => w > 0),
                    "the chip name must have a MaxWidth: its StackPanel gives it unlimited width, so TextTrimming alone never trims.");
    }

    /// <summary>
    /// Issue #1279: the VISIBLE RANGE table cuts a long name so that the numbers stay in the card.
    /// The row's tooltip shows the name and the device in full, then the source of the numbers.
    /// </summary>
    [Fact]
    public void A_statistics_row_tooltip_shows_the_full_name_the_device_and_the_source()
    {
        var item = new LoggedSeriesLegendItem(LongName, LongName, "SN1", OxyColors.Red, true, new LineSeries(), new PlotModel())
        {
            DeviceParts = "Kiln"
        };
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.VisibleStats = VisibleRangeStats.Empty;

        Assert.Contains(nameof(LoggedSeriesLegendItem.StatsToolTipText), raised);
        Assert.Equal($"{LongName}\nKiln\n{VisibleRangeStats.Empty.SourceDescription}", item.StatsToolTipText);
    }

    /// <summary>
    /// Compiled bindings check that ToolTipText exists, not that the row uses it: a tooltip put
    /// back to the literal hint builds green and hides the full name again.
    /// </summary>
    [Fact]
    public void Both_legends_take_their_tooltip_from_ToolTipText()
    {
        BindingFacts.AssertBinds(LiveGraph, "ToolTip.Tip=\"{Binding ToolTipText}\"");
        BindingFacts.AssertBinds(LoggedData, "ToolTip.Tip=\"{Binding ToolTipText}\"");
    }
}
