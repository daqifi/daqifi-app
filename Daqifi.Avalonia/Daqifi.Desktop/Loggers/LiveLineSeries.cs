using OxyPlot;
using OxyPlot.Series;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// A live plot line that can draw one list of points and give tracker values from another (issue
/// #961, review of PR #963). The plot draws a reduced copy of each series, so a sample that is not a
/// column's first, lowest, highest or last is not in the drawn list. Without this, the tracker
/// snapped to a drawn point near the pointer and showed the wrong time and value.
/// </summary>
public sealed class LiveLineSeries : LineSeries
{
    /// <summary>
    /// Every sample of the series, which the tracker reads while the series draws a reduced copy.
    /// Null when the tracker reads the drawn points (Auto, and a held view, which draws every sample).
    /// </summary>
    public List<DataPoint>? TrackerPoints { get; set; }

    /// <inheritdoc />
    public override TrackerHitResult? GetNearestPoint(ScreenPoint point, bool interpolate)
    {
        if (TrackerPoints is not { } points || ReferenceEquals(points, ItemsSource))
        {
            return base.GetNearestPoint(point, interpolate);
        }

        if (interpolate && (!CanTrackerInterpolatePoints || ActualColor.IsInvisible() || StrokeThickness <= 0))
        {
            return null;
        }

        var result = (interpolate ? GetNearestInterpolatedPointInternal(points, point) : null)
            ?? GetNearestPointInternal(points, point);
        if (result is null)
        {
            return null;
        }

        // The helpers look the item up by index in ItemsSource, which is the drawn list, not this one.
        result.Item = result.DataPoint;
        result.Text = StringHelper.Format(
            ActualCulture,
            TrackerFormatString,
            result.Item,
            Title,
            XAxis.Title ?? DefaultXAxisTitle,
            XAxis.GetValue(result.DataPoint.X),
            YAxis.Title ?? DefaultYAxisTitle,
            YAxis.GetValue(result.DataPoint.Y));
        return result;
    }
}
