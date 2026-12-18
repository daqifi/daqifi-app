using OxyPlot;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// The plot controller for a plot that the user moves with a finger (issue #1129): a one-finger drag
/// pans, a pinch zooms, and a touch on a line shows its value until the finger moves more than
/// <see cref="TouchSlop"/>. The mouse, wheel and key bindings are the stock
/// <see cref="PlotController"/> bindings.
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
            controller.AddTouchManipulator(view, new PanZoomTrackerManipulator(view), args));

    public TouchPlotController()
    {
        this.BindTouchDown(PanZoomTrackTouch);
    }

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

    private sealed class PanZoomTrackerManipulator : TouchTrackerManipulator
    {
        private ScreenPoint _start;
        private bool _moving;

        public PanZoomTrackerManipulator(IPlotView view) : base(view)
        {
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
        }
    }
}
