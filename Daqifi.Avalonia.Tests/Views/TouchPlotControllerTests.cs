using System.Xml.Linq;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1129: on the phone, the plot of a logged session did not move by touch. The stock OxyPlot
/// 2.2.1 controller binds touch to a tracker that never pans or zooms. These tests send the same touch
/// arguments that <c>PlotBase</c> (third_party/oxyplot-avalonia, PlotBase.Events.cs) makes from the
/// pointer events, to the session plot model on a 400 x 700 view.
/// </summary>
public class TouchPlotControllerTests
{
    private const string View = "Daqifi.Avalonia/Views/Mobile/LoggedSessionsMobileView.axaml";

    [Fact]
    public void A_one_finger_drag_to_the_left_shows_a_later_part_of_the_session()
    {
        // Zoomed in first: at full range the drag may show only a small margin past the data.
        var view = new FakePlotView(new TouchPlotController());
        var c = view.Center();
        view.Pinch(c + new ScreenVector(-50, 0), c + new ScreenVector(50, 0), c + new ScreenVector(150, 0));
        var before = view.TimeRange();
        var from = view.Center();
        var to = from + new ScreenVector(-100, 0);
        var timeUnderFinger = view.TimeAxis.InverseTransform(from.X);

        view.Drag(from, to);

        var after = view.TimeRange();
        Assert.True(after.Min > before.Min, $"The time axis did not pan: {before} -> {after}.");
        Assert.Equal(before.Max - before.Min, after.Max - after.Min, 6);
        // The time that was under the finger stays under it: the slop does not make the plot lag.
        Assert.Equal(timeUnderFinger, view.TimeAxis.InverseTransform(to.X), 6);
    }

    [Fact]
    public void A_finger_held_on_a_line_keeps_its_value_and_does_not_move_the_plot()
    {
        var view = new FakePlotView(new TouchPlotController());
        var before = view.TimeRange();
        var onLine = view.Series.Transform(view.Series.Points[3000]);
        var wobble = onLine + new ScreenVector(TouchPlotController.TouchSlop * 0.6, 0);

        view.Controller.HandleTouchStarted(view, FakePlotView.Still(onLine));
        view.Controller.HandleTouchDelta(view, new OxyTouchEventArgs([wobble], [onLine]));

        Assert.True(view.TrackerVisible);
        Assert.Equal(before, view.TimeRange());
    }

    [Fact]
    public void A_pinch_out_zooms_into_the_time_axis()
    {
        var view = new FakePlotView(new TouchPlotController());
        var before = view.TimeRange();

        var c = view.Center();
        view.Pinch(c + new ScreenVector(-50, 0), c + new ScreenVector(50, 0), c + new ScreenVector(100, 0));

        var after = view.TimeRange();
        Assert.True(after.Max - after.Min < (before.Max - before.Min) * 0.8,
            $"The time axis did not zoom in: {before} -> {after}.");
    }

    [Fact]
    public void A_touch_on_a_line_shows_its_value_and_the_release_hides_it()
    {
        var view = new FakePlotView(new TouchPlotController());
        var onLine = view.Series.Transform(view.Series.Points[3000]);

        view.Controller.HandleTouchStarted(view, FakePlotView.Still(onLine));
        Assert.True(view.TrackerVisible);

        view.Controller.HandleTouchCompleted(view, FakePlotView.Still(onLine));
        Assert.False(view.TrackerVisible);
    }

    [Fact]
    public void Reset_zoom_shows_the_whole_session_again()
    {
        var view = new FakePlotView(new TouchPlotController());
        var full = view.TimeRange();
        view.Drag(view.Center(), view.Center() + new ScreenVector(-100, 0));
        Assert.NotEqual(full, view.TimeRange());

        TouchPlotController.ResetZoom(view);
        view.Render();

        Assert.Equal(full, view.TimeRange());
        Assert.False(view.TrackerVisible);
    }

    /// <summary>
    /// The A16 run and the review of #1143: two left drags moved a 41 s session to 0:50-1:25, and the
    /// plot was empty. The data must stay in view, at full range and zoomed in, in both directions.
    /// </summary>
    [Theory]
    [InlineData(-300, 0, false)]
    [InlineData(300, 0, false)]
    [InlineData(-300, 0, true)]
    [InlineData(300, 0, true)]
    [InlineData(0, -300, false)]
    [InlineData(0, 300, false)]
    [InlineData(0, -300, true)]
    public void Repeated_drags_cannot_move_the_data_out_of_view(double dx, double dy, bool zoomedIn)
    {
        var view = new FakePlotView(new TouchPlotController());
        if (zoomedIn)
        {
            var c = view.Center();
            view.Pinch(c + new ScreenVector(-50, -50), c + new ScreenVector(50, 50), c + new ScreenVector(150, 150));
        }

        for (var i = 0; i < 10; i++) { view.Drag(view.Center(), view.Center() + new ScreenVector(dx, dy)); }

        foreach (var key in new[] { PlotModelFactory.TIME_AXIS_KEY, PlotModelFactory.ANALOG_AXIS_KEY })
        {
            var axis = view.ActualModel.Axes.Single(a => a.Key == key);
            var span = axis.ActualMaximum - axis.ActualMinimum;
            var margin = TouchPlotController.EmptyMarginShare * Math.Min(span, axis.DataMaximum - axis.DataMinimum);
            Assert.True(axis.ActualMinimum >= axis.DataMinimum - margin - 1e-9 || axis.ActualMaximum >= axis.DataMaximum,
                $"{key}: {axis.ActualMinimum}..{axis.ActualMaximum} shows too much before the data {axis.DataMinimum}.");
            Assert.True(axis.ActualMaximum <= axis.DataMaximum + margin + 1e-9 || axis.ActualMinimum <= axis.DataMinimum,
                $"{key}: {axis.ActualMinimum}..{axis.ActualMaximum} shows too much after the data {axis.DataMaximum}.");
            Assert.True(axis.ActualMinimum < axis.DataMaximum && axis.ActualMaximum > axis.DataMinimum,
                $"{key}: no data in view.");
        }
    }

    /// <summary>
    /// Review of #1143: a fractional value axis whose view is exactly the data and its margins. Here
    /// high - low rounds to the span while high - span is one step below low, so a clamp with those
    /// bounds in that order threw ArgumentException and ended the app.
    /// </summary>
    [Fact]
    public void A_view_as_wide_as_the_data_and_its_margins_does_not_throw()
    {
        const double dataMin = -0.0010922561189039715, dataMax = 0.013366390524677602;
        var margin = TouchPlotController.EmptyMarginShare * (dataMax - dataMin);
        var low = dataMin - margin;
        var high = dataMax + margin;
        var span = high - low;
        Assert.True(high - span < low, "The case no longer reproduces the rounding; pick other values.");

        var kept = TouchPlotController.KeptViewMinimum(low, span, dataMin, dataMax);

        Assert.InRange(kept, high - span, low);
    }

    /// <summary>Random views and data never make the clamp throw, and the result keeps data in view.</summary>
    [Fact]
    public void Kept_view_minimum_never_throws_and_keeps_data_in_view()
    {
        var random = new Random(1143);
        for (var i = 0; i < 100_000; i++)
        {
            var dataMin = (random.NextDouble() - 0.5) * Math.Pow(10, random.Next(-6, 6));
            var dataMax = dataMin + random.NextDouble() * Math.Pow(10, random.Next(-6, 6));
            var span = (dataMax - dataMin) * (0.01 + random.NextDouble() * 2) + double.Epsilon;
            var min = dataMin + (random.NextDouble() - 0.5) * 10 * span;

            var kept = TouchPlotController.KeptViewMinimum(min, span, dataMin, dataMax);

            Assert.True(kept <= dataMax && kept + span >= dataMin - 1e-12 * Math.Abs(dataMin),
                $"{min}+{span} over {dataMin}..{dataMax} kept {kept}");
        }
    }

    /// <summary>
    /// The cause of #1129. If this fails, OxyPlot has fixed its touch binding, and
    /// <see cref="TouchPlotController"/> can go.
    /// </summary>
    [Fact]
    public void The_stock_controller_does_not_pan_by_touch()
    {
        var view = new FakePlotView(new PlotController());
        var before = view.TimeRange();

        view.Drag(view.Center(), view.Center() + new ScreenVector(-100, 0));

        Assert.Equal(before, view.TimeRange());
    }

    /// <summary>The desktop mouse, wheel and key gestures stay the stock ones.</summary>
    [Fact]
    public void Every_gesture_that_is_not_touch_keeps_its_stock_command()
    {
        static List<(OxyInputGesture Gesture, IViewCommand Command)> NotTouch(PlotController c) =>
            c.InputCommandBindings.Where(b => b.Gesture is not OxyTouchGesture)
                .Select(b => (b.Gesture, b.Command)).ToList();

        var stock = NotTouch(new PlotController());
        var touch = NotTouch(new TouchPlotController());

        Assert.Equal(stock.Count, touch.Count);
        Assert.All(stock, s => Assert.Contains(touch, t => t.Gesture.Equals(s.Gesture) && t.Command == s.Command));
    }

    [Fact]
    public void The_session_plot_uses_the_touch_controller_and_resets_on_a_double_tap()
    {
        XNamespace oxy = "http://oxyplot.org/avalonia";
        XNamespace views = "using:Daqifi.Avalonia.Views";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;

        var plot = Assert.Single(root.Descendants(oxy + "PlotView"));
        Assert.Equal("SessionPlot", (string?)plot.Attribute(x + "Name"));
        Assert.Equal("OnSessionPlotDoubleTapped", (string?)plot.Attribute("DoubleTapped"));
        var controller = Assert.Single(plot.Elements(oxy + "PlotView.Controller"));
        var touch = Assert.Single(controller.Elements(views + nameof(TouchPlotController)));
        Assert.Null(touch.Attribute(nameof(TouchPlotController.KeepsDataInView)));

        // The visible way back (the double tap is not discoverable). Its caption must not be the
        // legend's "Show all" / "Hide all" (#1137), which shows hidden channels and keeps the zoom.
        var reset = Assert.Single(root.Descendants(Avalonia + "Button"),
            b => (string?)b.Attribute(x + "Name") == "ResetZoomButton");
        Assert.Equal("OnResetZoom", (string?)reset.Attribute("Click"));
        Assert.Equal("Reset zoom", (string?)reset.Attribute("Content"));
        Assert.Equal("Reset zoom", (string?)reset.Attribute("AutomationProperties.Name"));
        Assert.Equal("Reset zoom", (string?)reset.Attribute("ToolTip.Tip"));
        Assert.DoesNotContain(root.Descendants(Avalonia + "Button"),
            b => (string?)b.Attribute("Content") is "Show all" or "Hide all");

        // The app's tracker colours, not OxyPlot's white-on-yellow default.
        var tracker = Assert.Single(plot.Elements(oxy + "PlotView.DefaultTrackerTemplate"))
            .Descendants(oxy + "TrackerControl").Single();
        Assert.Equal("{DynamicResource SurfaceActive}", (string?)tracker.Attribute("Background"));
        Assert.Equal("{DynamicResource TextPrimary}",
            (string?)tracker.Descendants(Avalonia + "TextBlock").Single().Attribute("Foreground"));
    }

    /// <summary>
    /// #1174: on a Windows touch screen the desktop plots did not pan or zoom by touch, because they
    /// used the stock controller. They now use the touch controller, with no data clamp, as the mouse.
    /// </summary>
    [Theory]
    [InlineData(DesktopView, "{Binding DbLogger.PlotModel}")]
    [InlineData(LiveGraphView, "{Binding Plotter.PlotModel}")]
    public void The_desktop_plots_use_the_touch_controller_with_no_data_clamp(string view, string model)
    {
        XNamespace oxy = "http://oxyplot.org/avalonia";
        XNamespace views = "using:Daqifi.Avalonia.Views";
        var root = XDocument.Parse(BindingFacts.Source(view)).Root!;

        var plot = Assert.Single(root.Descendants(oxy + "PlotView"), p => (string?)p.Attribute("Model") == model);
        var controller = Assert.Single(plot.Elements(oxy + "PlotView.Controller"));
        var touch = Assert.Single(controller.Elements(views + nameof(TouchPlotController)));
        Assert.Equal("False", (string?)touch.Attribute(nameof(TouchPlotController.KeepsDataInView)));
    }

    [Fact]
    public void The_logged_data_overview_keeps_its_own_pointer_handling()
    {
        XNamespace oxy = "http://oxyplot.org/avalonia";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = XDocument.Parse(BindingFacts.Source(DesktopView)).Root!;

        var overview = Assert.Single(root.Descendants(oxy + "PlotView"),
            p => (string?)p.Attribute(x + "Name") == "OverviewPlot");
        Assert.Empty(overview.Elements(oxy + "PlotView.Controller"));
    }

    [Fact]
    public void On_the_desktop_plot_a_one_finger_drag_pans_and_a_pinch_zooms()
    {
        var view = new FakePlotView(new TouchPlotController { KeepsDataInView = false });
        var full = view.TimeRange();
        var c = view.Center();

        view.Pinch(c + new ScreenVector(-50, 0), c + new ScreenVector(50, 0), c + new ScreenVector(150, 0));
        var zoomed = view.TimeRange();
        Assert.True(zoomed.Max - zoomed.Min < (full.Max - full.Min) * 0.8,
            $"The time axis did not zoom in: {full} -> {zoomed}.");

        var from = view.Center();
        var to = from + new ScreenVector(-100, 0);
        var timeUnderFinger = view.TimeAxis.InverseTransform(from.X);
        view.Drag(from, to);

        var panned = view.TimeRange();
        Assert.True(panned.Min > zoomed.Min, $"The time axis did not pan: {zoomed} -> {panned}.");
        Assert.Equal(zoomed.Max - zoomed.Min, panned.Max - panned.Min, 6);
        Assert.Equal(timeUnderFinger, view.TimeAxis.InverseTransform(to.X), 6);
    }

    /// <summary>
    /// The desktop series hold only the points of the visible time range (DatabaseLogger
    /// UpdateSeriesFromMemory), so the axis data range is the view. With the phone's clamp, a fast
    /// drag stopped 10 % past the view and the plot fell behind the finger.
    /// </summary>
    [Fact]
    public void On_the_desktop_plot_a_fast_drag_is_not_held_at_the_edge_of_the_visible_points()
    {
        var view = new FakePlotView(new TouchPlotController { KeepsDataInView = false });
        var c = view.Center();
        view.Pinch(c + new ScreenVector(-50, 0), c + new ScreenVector(50, 0), c + new ScreenVector(150, 0));
        view.KeepOnlyVisiblePoints();

        var from = view.Center();
        var to = from + new ScreenVector(-150, 0);
        var timeUnderFinger = view.TimeAxis.InverseTransform(from.X);
        view.Drag(from, to);

        Assert.Equal(timeUnderFinger, view.TimeAxis.InverseTransform(to.X), 6);
    }

    private const string DesktopView = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/LoggedDataPanePrototype.axaml";
    private const string LiveGraphView = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/LiveGraphPane.axaml";

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";

    private sealed class FakePlotView : IPlotView
    {
        private const double Width = 400, Height = 700;

        public FakePlotView(IPlotController controller)
        {
            Controller = controller;
            ActualModel = new PlotModelFactory().CreateMainPlotModel();
            Series = new LineSeries
            {
                XAxisKey = PlotModelFactory.TIME_AXIS_KEY,
                YAxisKey = PlotModelFactory.ANALOG_AXIS_KEY,
            };
            // 60 s at 100 Hz, as in the issue's seeded session (time in ms).
            for (var i = 0; i < 6000; i++) { Series.Points.Add(new DataPoint(i * 10, Math.Sin(i / 100.0))); }
            ActualModel.Series.Add(Series);
            Render();
        }

        public IPlotController Controller { get; }
        public LineSeries Series { get; }
        public bool TrackerVisible { get; private set; }

        public PlotModel ActualModel { get; }
        Model IView.ActualModel => ActualModel;
        public IController ActualController => Controller;
        public OxyRect ClientArea => new(0, 0, Width, Height);

        public void Render() => SvgExporter.ExportToString(ActualModel, Width, Height, isDocument: false);

        public Axis TimeAxis => ActualModel.Axes.Single(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);

        public (double Min, double Max) TimeRange() => (TimeAxis.ActualMinimum, TimeAxis.ActualMaximum);

        public ScreenPoint Center() => ActualModel.PlotArea.Center;

        /// <summary>The arguments of a touch down or up: PlotBase.OnPointerPressed and OnPointerReleased.</summary>
        public static OxyTouchEventArgs Still(ScreenPoint p) =>
            new() { Position = p, DeltaTranslation = new ScreenVector(0, 0), DeltaScale = new ScreenVector(1, 1) };

        /// <summary>A small first move (inside the slop), then the rest of the way.</summary>
        public void Drag(ScreenPoint from, ScreenPoint to)
        {
            var first = from + (to - from) * 0.05;
            Controller.HandleTouchStarted(this, Still(from));
            Controller.HandleTouchDelta(this, new OxyTouchEventArgs([first], [from]));
            Render();
            Controller.HandleTouchDelta(this, new OxyTouchEventArgs([to], [first]));
            Render();
            Controller.HandleTouchCompleted(this, Still(to));
        }

        /// <summary>The first finger stays still; the second finger moves away from it.</summary>
        public void Pinch(ScreenPoint still, ScreenPoint from, ScreenPoint to)
        {
            Controller.HandleTouchStarted(this, Still(still));
            Controller.HandleTouchDelta(this, new OxyTouchEventArgs([still, to], [still, from]));
            Render();
            Controller.HandleTouchCompleted(this, Still(still));
        }

        /// <summary>Drops the points outside the time axis view, as the desktop Logged Data plot does.</summary>
        public void KeepOnlyVisiblePoints()
        {
            var (min, max) = TimeRange();
            Series.Points.RemoveAll(p => p.X < min || p.X > max);
            Render();
        }

        public void HideTracker() => TrackerVisible = false;
        public void ShowTracker(TrackerHitResult trackerHitResult) => TrackerVisible = true;
        public void InvalidatePlot(bool updateData = true) { }
        public void SetClipboardText(string text) { }
        public void SetCursorType(CursorType cursorType) { }
        public void HideZoomRectangle() { }
        public void ShowZoomRectangle(OxyRect rectangle) { }
    }
}
