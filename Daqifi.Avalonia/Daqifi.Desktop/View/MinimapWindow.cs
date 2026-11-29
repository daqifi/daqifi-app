namespace Daqifi.Desktop.View;

/// <summary>
/// The arithmetic behind every drag on the minimap selection window, kept free of OxyPlot and
/// Avalonia so it can be tested on its own.
/// </summary>
public static class MinimapWindow
{
    /// <summary>
    /// Moves or resizes the selection window and keeps it inside the data range.
    /// </summary>
    /// <param name="mode">Pan moves the window; ResizeLeft/ResizeRight move one edge.</param>
    /// <param name="startMin">Window minimum when the drag started.</param>
    /// <param name="startMax">Window maximum when the drag started.</param>
    /// <param name="delta">How far the pointer has moved since the drag started, in data units.</param>
    /// <param name="fullMin">Data minimum.</param>
    /// <param name="fullMax">Data maximum.</param>
    /// <param name="minWidthFraction">A resize keeps the window at least this fraction of the data range wide.</param>
    /// <returns>
    /// A window with <c>fullMin &lt;= Min &lt;= Max &lt;= fullMax</c>. A pan keeps the width, or
    /// returns the whole data range when the window is at least as wide as the data. Null when
    /// <paramref name="mode"/> is not a drag, the data range is not finite, or an input is NaN.
    /// </returns>
    public static (double Min, double Max)? Clamp(
        MinimapInteractionController.DragMode mode,
        double startMin,
        double startMax,
        double delta,
        double fullMin,
        double fullMax,
        double minWidthFraction)
    {
        if (!double.IsFinite(fullMin) || !double.IsFinite(fullMax) || fullMax < fullMin
            || double.IsNaN(startMin) || double.IsNaN(startMax) || double.IsNaN(delta))
        {
            return null;
        }

        if (startMax < startMin)
        {
            (startMin, startMax) = (startMax, startMin);
        }

        var range = fullMax - fullMin;
        var minWidth = range * Math.Clamp(minWidthFraction, 0, 1);
        double min, max;

        // Each window is built so that fullMin <= min <= max <= fullMax holds even when a
        // bound and the minimum width disagree by rounding: the data range always wins.
        switch (mode)
        {
            case MinimapInteractionController.DragMode.Pan:
                var width = startMax - startMin;
                if (!(width < range))
                {
                    return (fullMin, fullMax);
                }

                min = Math.Max(fullMin, Math.Min(startMin + delta, fullMax - width));
                max = Math.Min(fullMax, min + width);
                break;

            case MinimapInteractionController.DragMode.ResizeLeft:
                max = Math.Min(fullMax, Math.Max(startMax, fullMin + minWidth));
                min = Math.Max(fullMin, Math.Min(startMin + delta, max - minWidth));
                break;

            case MinimapInteractionController.DragMode.ResizeRight:
                min = Math.Max(fullMin, Math.Min(startMin, fullMax - minWidth));
                max = Math.Min(fullMax, Math.Max(startMax + delta, min + minWidth));
                break;

            default:
                return null;
        }

        // An infinite start plus an opposite infinite delta is NaN; treat it like any NaN input.
        return double.IsNaN(min) || double.IsNaN(max) ? null : (min, max);
    }
}
