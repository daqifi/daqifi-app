using System;
using OxyPlot;
using OxyPlot.Axes;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// The plot controller for a plot that the user moves with a finger (issue #1129): a one-finger drag
/// pans, a pinch zooms, and a touch on a line shows its value until the finger moves more than
/// <see cref="TouchSlop"/>. On the phone, a drag or a pinch cannot move the data out of view
/// (<see cref="KeepDataInView"/>). The mouse, wheel and key bindings are the stock
/// <see cref="PlotController"/> bindings, so the desktop Live Graph and Logged Data plots (#1174)
/// keep their mouse gestures and get the touch gestures of a Windows touch screen.
/// </summary>
/// <remarks>
/// The stock controller cannot pan or zoom by touch in OxyPlot 2.2.1. Its constructor binds the touch
/// gesture two times, and the second binding (<see cref="PlotCommands.SnapTrackTouch"/>) replaces the
/// first (<see cref="PlotCommands.PanZoomByTouch"/>). The tracker manipulator of the second binding
/// turns off <c>SetHandledForPanOrZoom</c>, and <see cref="TouchManipulator.Started"/> enables pan and
/// zoom only when that flag is on. So every drag and pinch did nothing. This controller binds the touch
/// gesture to a tracker manipulator that keeps the flag on.
/// </remarks>
// Downstream-only: upstream (WPF) has no touch plot.
public sealed class TouchPlotController : PlotController
{
    /// <summary>Pan and zoom with the finger, and show the value under the finger at touch-down.</summary>
    internal static readonly IViewCommand<OxyTouchEventArgs> PanZoomTrackTouch =
        new DelegatePlotCommand<OxyTouchEventArgs>((view, controller, args) =>
            controller.AddTouchManipulator(view,
                new PanZoomTrackerManipulator(view, controller is TouchPlotController { KeepsDataInView: true }),
                args));

    public TouchPlotController()
    {
        this.BindTouchDown(PanZoomTrackTouch);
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

    private sealed class PanZoomTrackerManipulator : TouchTrackerManipulator
    {
        private readonly bool _keepDataInView;
        private ScreenPoint _start;
        private bool _moving;

        public PanZoomTrackerManipulator(IPlotView view, bool keepDataInView) : base(view)
        {
            _keepDataInView = keepDataInView;
            SetHandledForPanOrZoom = true;
        }

        public override void Started(OxyTouchEventArgs e)
        {
            _start = e.Position;
            base.Started(e);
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
                // Pan from where the finger went down, so the plot does not stay the slop behind it.
                if (!pinch) { e.DeltaTranslation = fromStart; }
            }

            base.Delta(e);
            if (!_keepDataInView) { return; }

            KeepDataInView(XAxis);
            KeepDataInView(YAxis);
        }
    }
}
