using System.Globalization;
using System.Xml.Linq;
using Daqifi.Desktop.View.Prototype;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The Logged Data VISIBLE RANGE statistics show whole rows only (#1148): each box is a whole
/// number of rows, and the wheel moves one row per notch, so no row is cut and none is skipped.
/// </summary>
public class StatsRowFitTests
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/LoggedDataPanePrototype.axaml";
    private const double Row = LoggedDataPanePrototype.StatsRowHeight;

    [Fact]
    public void Every_stats_box_is_a_whole_number_of_rows()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        // The row of the numbers, and the one under it that says what changed from a compared session.
        foreach (var toolTip in new[] { "{Binding StatsToolTipText}", "{Binding Change.ToolTipText}" })
        {
            var rowGrid = root.Descendants().Single(e => e.Name.LocalName == "Grid" && (string?)e.Attribute("ToolTip.Tip") == toolTip);
            Assert.Equal(Row, double.Parse((string)rowGrid.Attribute("Height")!, CultureInfo.InvariantCulture));
        }

        var heights = root.Descendants()
            .Where(e => e.Name.LocalName == "Style" && (string?)e.Attribute("Selector") == "ScrollViewer#StatsScroll")
            .SelectMany(s => s.Elements().Where(x => (string?)x.Attribute("Property") == "MaxHeight"))
            .Select(x => double.Parse((string)x.Attribute("Value")!, CultureInfo.InvariantCulture))
            .ToList();
        Assert.Equal(3, heights.Count);
        Assert.All(heights, h => Assert.Equal(0, h % Row));
    }

    /// <summary>
    /// Issue #1279: a long channel name pushed the numbers out of the card. The name column is what
    /// the numbers leave, and the name ends in an ellipsis. What it renders is HeadlessBench's
    /// <c>--scripted legend-chip-trim</c> (row LOGGED-LEGEND, check stats-names), which CI runs.
    /// </summary>
    [Fact]
    public void The_numbers_come_first_and_the_name_gets_the_rest()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var card = root.Descendants().Single(e => e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "RangeCard"));
        Assert.Equal("True", (string?)card.Attribute("ClipToBounds"));

        var tables = card.Descendants().Where(e => e.Name.LocalName == "Grid"
            && e.Elements().Any(t => ((string?)t.Attribute("Classes"))?.StartsWith("stat", StringComparison.Ordinal) == true)).ToList();
        Assert.Equal(3, tables.Count);
        Assert.All(tables, t => Assert.Equal("*,Auto,Auto,Auto,Auto", (string?)t.Attribute("ColumnDefinitions")));

        var name = card.Descendants().Single(e => (string?)e.Attribute("Text") == "{Binding ChannelName}");
        Assert.Equal("CharacterEllipsis", (string?)name.Attribute("TextTrimming"));
    }

    [Theory]
    [InlineData(1)] // the 720x480 minimum
    [InlineData(2)] // a short plot area, e.g. 1920x1080 at 150 %
    [InlineData(6)] // a tall plot area
    public void Single_wheel_notches_show_every_row_of_sixteen(int rowsInView)
    {
        var maxOffset = (16 - rowsInView) * Row;
        var seen = new HashSet<int>();
        double offset = 0, remainder = 0;
        for (var notch = 0; notch < 20; notch++)
        {
            Assert.Equal(0, offset % Row);
            for (var r = 0; r < rowsInView; r++)
            {
                seen.Add((int)(offset / Row) + r);
            }
            (offset, remainder) = LoggedDataPanePrototype.StatsWheelStep(offset, maxOffset, deltaY: -1, remainder);
        }
        Assert.Equal(Enumerable.Range(0, 16), seen.Order());
        Assert.Equal(maxOffset, offset);

        (offset, _) = LoggedDataPanePrototype.StatsWheelStep(offset, maxOffset, deltaY: 1, 0);
        Assert.Equal(maxOffset - Row, offset);
    }

    [Fact]
    public void Touchpad_fractions_add_up_to_whole_rows()
    {
        double offset = 0, remainder = 0;
        var offsets = new List<double>();
        for (var i = 0; i < 4; i++)
        {
            (offset, remainder) = LoggedDataPanePrototype.StatsWheelStep(offset, 14 * Row, deltaY: -0.3, remainder);
            offsets.Add(offset);
        }
        Assert.Equal([0, 0, 0, Row], offsets);
    }

    [Fact]
    public void A_step_from_between_rows_lands_on_a_row_edge_inside_the_list()
    {
        Assert.Equal(4 * Row, LoggedDataPanePrototype.StatsWheelStep(50, 14 * Row, -1, 0).Offset);
        Assert.Equal(0, LoggedDataPanePrototype.StatsWheelStep(0, 14 * Row, 3, 0).Offset);
    }
}
