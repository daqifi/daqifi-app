using OxyPlot;
using OxyPlot.Series;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// The line of one channel. An analog channel draws as OxyPlot draws it. A digital channel has no
/// values between 0 and 1, so it holds each value until the next sample and changes with a vertical
/// edge at the time of the sample that has the new value (issue #1278).
/// </summary>
/// <remarks>
/// Not OxyPlot's <see cref="StairStepSeries"/>: that type ignores <see cref="LineSeries.Decimator"/>,
/// so the live plot would build geometry for every buffered sample on each redraw.
/// </remarks>
public class ChannelLineSeries : LineSeries
{
    private readonly List<ScreenPoint> _steps = [];

    /// <summary>True for a digital channel: draw steps, and give the tracker the held value.</summary>
    public bool IsDigital { get; init; }

    /// <summary>
    /// The label of the channel's device when the series was made, for the tracker and for the legend
    /// of a saved picture (issue #816). Null when it is not known.
    /// </summary>
    public string? DeviceLabel { get; init; }

    /// <summary>
    /// The place of a digital channel's lane among the others, lowest at the top. Channels with the
    /// same number keep the order in which the plot has them. The live plot needs it, because its
    /// series are in the order of the first samples and not in the order of the legend.
    /// </summary>
    public int LaneOrder { get; set; }

    /// <summary>
    /// The line of the open recording that this one, of another recording, is drawn under. It then has the lane of
    /// that line, and shows only while that line does (<see cref="PlotModelFactory.LayOutValueAxes"/>). Null for a
    /// line of the open recording.
    /// </summary>
    public LineSeries? Under { get; init; }

    /// <inheritdoc />
    protected override void RenderLine(IRenderContext rc, IList<ScreenPoint> pointsToRender)
    {
        if (!IsDigital)
        {
            base.RenderLine(rc, pointsToRender);
            return;
        }

        // Only a change adds points: the end of the held value, then the new value. This runs for each
        // point of each digital channel on each live redraw, so a point with the same value costs one test.
        _steps.Clear();
        _steps.Add(pointsToRender[0]);
        for (var i = 1; i < pointsToRender.Count; i++)
        {
            var point = pointsToRender[i];
            var last = _steps[^1];
            if (point.Y == last.Y && i < pointsToRender.Count - 1)
            {
                continue;
            }

            if (point.Y != last.Y && point.X != last.X)
            {
                _steps.Add(new ScreenPoint(point.X, last.Y));
            }

            _steps.Add(point);
        }

        // Not DrawReducedLine, which drops points nearer than 2 px and so slopes the edges of a narrow pulse.
        rc.DrawLine(_steps, GetSelectableColor(ActualColor), StrokeThickness,
            EdgeRenderingMode.GetActual(EdgeRenderingMode.PreferSharpness), ActualDashArray, LineJoin);
    }

    /// <inheritdoc />
    public override TrackerHitResult? GetNearestPoint(ScreenPoint point, bool interpolate) =>
        interpolate && IsDigital ? HeldValue(ActualPoints, point) : base.GetNearestPoint(point, interpolate);

    /// <summary>
    /// The value a digital channel holds at the pointer's time, or null before the first sample,
    /// after the last one, and in a gap. An interpolated value would read 0.4 on an edge.
    /// </summary>
    protected TrackerHitResult? HeldValue(List<DataPoint> points, ScreenPoint pointer)
    {
        var x = XAxis.InverseTransform(pointer.X);
        var held = DataPoint.Undefined;
        foreach (var sample in points)
        {
            if (sample.X > x)
            {
                return double.IsNaN(held.X) ? null : Describe(new TrackerHitResult
                {
                    Series = this,
                    DataPoint = new DataPoint(x, held.Y),
                    Position = new ScreenPoint(pointer.X, YAxis.Transform(held.Y))
                });
            }

            // A gap marker (NaN X) ends the stretch before it.
            held = sample;
        }

        return null;
    }

    /// <summary>Fills in the tracker text for <paramref name="result"/>'s data point.</summary>
    protected TrackerHitResult Describe(TrackerHitResult result)
    {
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
