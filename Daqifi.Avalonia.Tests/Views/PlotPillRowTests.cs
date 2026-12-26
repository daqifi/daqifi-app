using Avalonia;
using Avalonia.Controls;
using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>The buttons under the live trace of the phone: REC first, then the tools that have room.</summary>
public class PlotPillRowTests
{
    private readonly Border _far = new() { Width = 50, Height = 44 };
    private readonly Border _near = new() { Width = 50, Height = 44 };
    private readonly Border _rest = new() { Child = new Border { Width = 120, Height = 40 } };

    [Theory]
    [InlineData(300, true, true, 120)]
    [InlineData(220, true, true, 120)]
    [InlineData(219, false, true, 120)]
    [InlineData(170, false, true, 120)]
    [InlineData(169, false, false, 120)]
    [InlineData(100, false, false, 100)]
    public void Tools_show_only_beside_the_whole_rest(double available, bool far, bool near, double rest)
    {
        var row = Row();
        Lay(row, available);
        Assert.Equal((far, near, rest), (_far.IsVisible, _near.IsVisible, _rest.Bounds.Width));
        Assert.Equal(row.Bounds.Width, _rest.Bounds.Right);
    }

    [Fact]
    public void Tools_come_back_when_there_is_room_again()
    {
        var row = Row();
        Lay(row, 100);
        Assert.False(_near.IsVisible);
        Lay(row, 300);
        Assert.Equal((0.0, 50.0, 100.0), (_far.Bounds.X, _near.Bounds.X, _rest.Bounds.X));
        Assert.True(_far.IsVisible && _near.IsVisible);
    }

    /// <summary>The button of an open spectrum is the way back to the trace.</summary>
    [Fact]
    public void Tool_that_is_kept_stays_and_the_rest_gets_what_is_left()
    {
        var row = Row();
        PlotPillRow.SetIsKept(_near, true);
        Lay(row, 130);
        Assert.Equal((false, true, 80), (_far.IsVisible, _near.IsVisible, _rest.Bounds.Width));

        PlotPillRow.SetIsKept(_near, false);
        Assert.False(row.IsMeasureValid);
        Lay(row, 130);
        Assert.False(_near.IsVisible);
    }

    /// <summary>LIVE comes into a row that is full: the rest cannot get wider, and the tool must still go.</summary>
    [Fact]
    public void Tool_goes_when_the_rest_gets_more_in_the_same_width()
    {
        var live = new Border { Width = 50, Height = 44, IsVisible = false };
        var rest = new DockPanel { Children = { live, new Border { Width = 66, Height = 44 } } };
        var row = new PlotPillRow { Children = { _near, rest }, Contents = "REC" };
        Lay(row, 116);
        Assert.True(_near.IsVisible);

        live.IsVisible = true;
        row.Contents = "LIVE REC";
        Lay(row, 116);
        Assert.False(_near.IsVisible);
        Assert.Equal(116, rest.Bounds.Width);
    }

    private PlotPillRow Row() => new() { Children = { _far, _near, _rest } };

    private static void Lay(PlotPillRow row, double available)
    {
        row.Measure(new Size(available, 44));
        row.Arrange(new Rect(row.DesiredSize));
    }
}
