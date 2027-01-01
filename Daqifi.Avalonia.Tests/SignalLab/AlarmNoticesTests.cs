using Daqifi.SignalLab.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The layout itself is a step of <c>signal-lab-look</c> in HeadlessBench.</summary>
public class AlarmNoticesTests
{
    [Theory]
    [InlineData(600, 50, 156)]                       // a high graph: about three notices
    [InlineData(240, 50, 80)]                        // a phone on its side: a third, so the next notice shows its edge
    [InlineData(120, 60, 60)]                        // never less than the newest one
    [InlineData(double.PositiveInfinity, 50, 156)]   // the desktop
    public void The_notices_take_a_third_of_the_graph_and_at_least_one_whole_notice(double graph, double notice, double expected) =>
        Assert.Equal(expected, AlarmNotices.HeightFor(graph, notice));
}
