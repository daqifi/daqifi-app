using System;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// The plot controller for a plot that the user moves with a finger (issue #1129): a one-finger drag
/// pans, a pinch zooms, and a touch on a line shows the nearest recorded sample until the finger moves
/// more than <see cref="TouchSlop"/>. On the phone, a drag or a pinch cannot move the data out of view
/// (<see cref="KeepDataInView"/>). The left mouse button also shows the nearest recorded sample
/// (#1212). The other mouse, wheel and key bindings are the stock <see cref="PlotController"/>
/// bindings, so the desktop Live Graph and Logged Data plots (#1174) keep their mouse gestures and
/// get the touch gestures of a Windows touch screen.
/// </summary>
/// <remarks>
/// The stock controller cannot pan or zoom by touch in OxyPlot 2.2.1. Its constructor binds the touch
/// gesture two times, and the second binding (<see cref="PlotCommands.SnapTrackTouch"/>) replaces the
/// first (<see cref="PlotCommands.PanZoomByTouch"/>). The tracker manipulator of the second binding
/// turns off <c>SetHandledForPanOrZoom</c>, and <see cref="TouchManipulator.Started"/> enables pan and
/// zoom only when that flag is on. So every drag and pinch did nothing. This controller binds the touch
/// gesture to a manipulator that keeps the flag on.
/// <para>The stock trackers also give a point between two samples when no sample is within 20 px
/// of the finger (issue #1193) or the mouse (#1212). The ADC values are steps, so on a dense trace the
/// samples are rows with gaps between them, and a pointer in a gap got a time and a value that the
/// device did not record. The two manipulators here always show the nearest sample
/// (<see cref="ShowNearestSample"/>). Ctrl+click is still the stock command for a point on the line.</para>
/// </remarks>
// Downstream-only: upstream (WPF) has no touch plot.
public sealed class TouchPlotController : PlotController
{
    /// <summary>Pan and zoom with the finger, and show the value under the finger at touch-down.</summary>
    internal static readonly IViewCommand<OxyTouchEventArgs> PanZoomTrackTouch =
        new DelegatePlotCommand<OxyTouchEventArgs>((view, controller, args) =>
            controller.AddTouchManipulator(view,
                new PanZoomTrackerManipulator(view, controller as TouchPlotController),
                args));

    /// <summary>Show the nearest recorded sample while the mouse button is down.</summary>
    internal static readonly IViewCommand<OxyMouseDownEventArgs> NearestSampleTrack =
        new DelegatePlotCommand<OxyMouseDownEventArgs>((view, controller, args) =>
            controller.AddMouseManipulator(view, new NearestSampleManipulator(view), args));

    public TouchPlotController()
    {
        this.BindTouchDown(PanZoomTrackTouch);
        this.BindMouseDown(OxyMouseButton.Left, NearestSampleTrack);
    }

    /// <summary>
    /// True (the default): a drag or a pinch cannot move the data out of view
    /// (<see cref="KeepDataInView"/>). The desktop plots set it false (#1174), so that a finger moves
    /// them as the mouse does, with no clamp; each has a Reset zoom button. On the Logged Data plot the
    /// clamp is also wrong: its series hold only the points of the visible time range, so the data
    /// range there is the view and not the session, and the clamp would hold a drag at the view edge.
    /// </summary>
    public bool KeepsDataInView { get; set; } = true;

    /// <summary>
    /// True when the finger before the one that is down moved the plot. Two quick flicks start in one place within the
    /// time of a double tap, and Avalonia raises DoubleTapped for them too.
    /// </summary>
    internal bool LastTouchMoved { get; private set; }

    private bool _hasMoved;

    /// <summary>
    /// Shows all of the data again (the double tap on the session plot): resets every axis to its full
    /// range and hides the tracker.
    /// </summary>
    public static void ResetZoom(IPlotView view)
    {
        view.HideTracker();
        view.ActualModel?.ResetAllAxes();
        view.InvalidatePlot(false);
    }

    /// <summary>
    /// How far (device-independent pixels) one finger moves before the plot pans. A finger that is
    /// held still always moves a little; without this, that hid the value at once and moved the plot
    /// on each tap.
    /// </summary>
    internal const double TouchSlop = 10;

    /// <summary>
    /// How much empty space a drag or a pinch may show past each end of the data: this share of the
    /// visible range, or of the data's range when that is smaller (#1129). Before, a drag could move
    /// every line off the plot, and the recording looked empty.
    /// </summary>
    internal const double EmptyMarginShare = 0.1;

    /// <summary>
    /// Moves the axis' view back, with its span unchanged, so that the data stays in it: at most
    /// <see cref="EmptyMarginShare"/> of empty space past either end of the data, and, when the view
    /// is wider than the data, all of the data.
    /// </summary>
    internal static void KeepDataInView(Axis? axis)
    {
        if (axis is null || !axis.IsZoomEnabled) { return; }

        double dataMin = axis.DataMinimum, dataMax = axis.DataMaximum;
        double min = axis.ActualMinimum, span = axis.ActualMaximum - axis.ActualMinimum;
        if (!double.IsFinite(dataMin) || !double.IsFinite(dataMax) || dataMax < dataMin
            || !double.IsFinite(span) || span <= 0)
        {
            return;
        }

        var newMin = KeptViewMinimum(min, span, dataMin, dataMax);
        if (newMin != min) { axis.Zoom(newMin, newMin + span); }
    }

    /// <summary>
    /// The view minimum <see cref="KeepDataInView"/> moves to: between the lowest start that shows
    /// no more than the margin before the data and the highest that shows no more than it after.
    /// When the view is wider than the data and its margins, the two bounds change places.
    /// </summary>
    internal static double KeptViewMinimum(double min, double span, double dataMin, double dataMax)
    {
        var margin = EmptyMarginShare * Math.Min(span, dataMax - dataMin);
        var low = dataMin - margin;
        // Compared directly, not through high - low: when the view is exactly as wide as the data and
        // its margins, rounding can put high - span one step below low (review of #1143), and
        // Math.Clamp throws when its bounds are reversed.
        var other = dataMax + margin - span;
        return Math.Clamp(min, Math.Min(low, other), Math.Max(low, other));
    }

    /// <summary>
    /// How near (device-independent pixels) to a line a touch or a click must be to show a value: the
    /// stock trackers' distance.
    /// </summary>
    internal const double TrackerFiresDistance = 20;

    /// <summary>
    /// Shows the recorded sample of <paramref name="series"/> nearest to <paramref name="position"/>
    /// (issue #1193), never a point between two samples. Changes nothing when the pointer is not on
    /// the plot area. Shows no value when the nearest sample is out of view (a zoom between two
    /// samples).
    /// </summary>
    private static void ShowNearestSample(IPlotView view, Series? series, ScreenPoint position)
    {
        var model = view.ActualModel;
        if (series is null || model is null || !model.PlotArea.Contains(position.X, position.Y)) { return; }

        var hit = series.GetNearestPoint(position, interpolate: false);
        if (hit is null || !model.PlotArea.Contains(hit.Position.X, hit.Position.Y))
        {
            view.HideTracker();
            return;
        }

        hit.PlotModel = model;
        view.ShowTracker(hit);
        model.RaiseTrackerChanged(hit);
    }

    /// <summary>The line nearest to <paramref name="position"/>, or null when none is within <see cref="TrackerFiresDistance"/>.</summary>
    private static Series? LineNear(IPlotView view, ScreenPoint position) =>
        view.ActualModel?.GetSeriesFromPoint(position, TrackerFiresDistance);

    /// <summary>
    /// The left mouse button: the nearest recorded sample, on the line that was under the pointer first,
    /// until the button is up. It does what <see cref="TrackerManipulator"/> does for the stock
    /// <see cref="PlotCommands.SnapTrack"/>, but that type also shows a point between two samples.
    /// </summary>
    private sealed class NearestSampleManipulator(IPlotView view) : MouseManipulator(view)
    {
        private Series? _line;

        public override void Started(OxyMouseEventArgs e)
        {
            base.Started(e);
            Delta(e);
        }

        public override void Delta(OxyMouseEventArgs e)
        {
            base.Delta(e);
            e.Handled = true;
            _line ??= LineNear(PlotView, e.Position);
            ShowNearestSample(PlotView, _line, e.Position);
        }

        public override void Completed(OxyMouseEventArgs e)
        {
            base.Completed(e);
            e.Handled = true;
            PlotView.HideTracker();
            PlotView.ActualModel?.RaiseTrackerChanged(null);
        }
    }

    /// <summary>
    /// The touch manipulator: pan and zoom (<see cref="TouchManipulator"/>), and the nearest sample
    /// at touch-down. It does what <see cref="TouchTrackerManipulator"/> does, but that type has no way
    /// to stop the point between two samples.
    /// </summary>
    private sealed class PanZoomTrackerManipulator : TouchManipulator
    {
        private readonly TouchPlotController? _owner;
        private ScreenPoint _start;
        private bool _moving;

        public PanZoomTrackerManipulator(IPlotView view, TouchPlotController? owner) : base(view)
        {
            _owner = owner;
        }

        public override void Started(OxyTouchEventArgs e)
        {
            _start = e.Position;
            if (_owner is { } owner) { (owner.LastTouchMoved, owner._hasMoved) = (owner._hasMoved, false); }
            base.Started(e);
            ShowNearestSample(PlotView, LineNear(PlotView, e.Position), e.Position);
        }

        public override void Delta(OxyTouchEventArgs e)
        {
            if (!_moving)
            {
                var fromStart = e.Position - _start;
                var pinch = e.DeltaScale.X != 1 || e.DeltaScale.Y != 1;
                if (!pinch && fromStart.Length < TouchSlop)
                {
                    e.Handled = true;
                    return;
                }

                _moving = true;
                if (_owner is { } owner) { owner._hasMoved = true; }
                // Pan from where the finger went down, so the plot does not stay the slop behind it.
                if (!pinch) { e.DeltaTranslation = fromStart; }
            }

            base.Delta(e);
            PlotView.HideTracker();
            if (_owner is not { KeepsDataInView: true }) { return; }

            KeepDataInView(XAxis);
            KeepDataInView(YAxis);
        }

        public override void Completed(OxyTouchEventArgs e)
        {
            base.Completed(e);
            PlotView.HideTracker();
            PlotView.ActualModel?.RaiseTrackerChanged(null);
        }
    }
}
