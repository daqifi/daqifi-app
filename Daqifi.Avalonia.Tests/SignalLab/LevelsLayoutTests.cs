using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Daqifi.SignalLab.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The graphs, the numbers and the table of BANDS and PEAKS on screens of all sizes, and the label under a finger.</summary>
public class LevelsLayoutTests
{
    private readonly BandPlot _plot = new();
    private readonly LevelTrendPlot _trend = new();
    private readonly Border _table = new();
    private readonly Button _choice = new();
    private readonly Border _view = new();

    public LevelsLayoutTests()
    {
        var all = new Grid { RowDefinitions = new RowDefinitions("*,Auto,*,Auto"), ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetRow(_choice, 1);
        Grid.SetRow(_trend, 2);
        all.Children.AddRange([_plot, _choice, _trend, _table]);
        _view.Child = all;
        _ = new LevelsLayout(_view, all, _plot, _trend, _table, _choice, 290);
    }

    [Theory]
    [InlineData(1100, 340, true, true, false)]  // a desktop: the table is at the right
    [InlineData(900, 180, false, true, false)]
    [InlineData(344, 480, true, true, false)]   // a high phone: the table is below
    [InlineData(344, 250, true, false, true)]   // an ordinary phone, upright
    [InlineData(560, 170, false, false, true)]  // and on its side
    public void TheTable_IsThere_OrAButtonForIt(double width, double height, bool hasTrend, bool hasTable, bool hasButton)
    {
        Resize(width, height);

        Assert.True(_plot.IsVisible);
        Assert.Equal((hasTrend, hasTable, hasButton), (_trend.IsVisible, _table.IsVisible, _choice.IsVisible));
    }

    [Fact]
    public void TheButton_ChangesBetweenTheTableAndTheGraphs()
    {
        Resize(344, 250);

        Press();
        Assert.Equal((false, false, true, "GRAPHS"), (_plot.IsVisible, _trend.IsVisible, _table.IsVisible, _choice.Content));

        // On its side the table stays. Where both have room, both show.
        Resize(560, 170);
        Assert.Equal((false, true), (_plot.IsVisible, _table.IsVisible));
        Resize(1100, 340);
        Assert.Equal((true, true, true, false), (_plot.IsVisible, _trend.IsVisible, _table.IsVisible, _choice.IsVisible));

        Resize(344, 250);
        Press();
        Assert.Equal((true, true, false, "TABLE"), (_plot.IsVisible, _trend.IsVisible, _table.IsVisible, _choice.Content));
    }

    [Fact]
    public void TheLabelUnderAFinger_Goes_WhenThePictureChanges()
    {
        Resize(344, 250);

        Touch();
        Resize(560, 170);
        Assert.Null(_plot.Pointer);

        Touch();
        _plot.Rows = [];
        Assert.Null(_plot.Pointer);

        // The user can choose another row in the table.
        Touch();
        Press();
        Assert.Null(_plot.Pointer);
        Press();

        Touch();
        _view.IsVisible = false;
        Assert.Null(_plot.Pointer);
    }

    [Fact]
    public void AFinger_ThatBeganInAListOverThePlot_ShowsNoLabel()
    {
        var finger = Finger();

        _plot.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, _plot, finger, _plot, default, 0, PointerPointProperties.None, KeyModifiers.None));
        Assert.Null(_plot.Pointer);

        finger.Capture(_plot);
        _plot.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, _plot, finger, _plot, default, 0, PointerPointProperties.None, KeyModifiers.None));
        Assert.NotNull(_plot.Pointer);
    }

    private static Pointer Finger() => new(Pointer.GetNextFreeId(), PointerType.Touch, true);

    private void Touch()
    {
        _plot.RaiseEvent(new PointerPressedEventArgs(_plot, Finger(), _plot, default, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        Assert.NotNull(_plot.Pointer);
    }

    private void Press() => _choice.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private void Resize(double width, double height)
    {
        _view.Measure(new Size(width, height));
        _view.Arrange(new Rect(0, 0, width, height));
        _view.Measure(new Size(width, height));
        _view.Arrange(new Rect(0, 0, width, height));
    }
}
