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
        // The time to draw dashes grows with the length of the line. Two boards with eight noisy inputs of the same colours
        // held the window for three seconds at each zoom. Dashes that lie on each other cannot be seen, so such a line is solid.
        var dashes = Dashes;
        if (dashes is not null && HidesDashes(pointsToRender)) { Dashes = null; }
        try { RenderTrace(rc, pointsToRender); }
        finally { Dashes = dashes; }
    }

    /// <summary>
    /// Whether the line goes up and down so often that its dashes cover each other: it is this many times as long as it is wide.
    /// Only what is between the top and the bottom of the plot counts: with a part of the height in view, a few edges can be very
    /// long and still far from each other. A short piece keeps its dashes, or one steep edge between two gaps would be solid.
    /// </summary>
    private bool HidesDashes(IList<ScreenPoint> points)
    {
        const int timesAsLong = 100;
        const int shortWidth = 20;
        var longest = timesAsLong * Math.Max(shortWidth, points[^1].X - points[0].X);
        var length = 0.0;
        var plot = PlotModel.PlotArea;
        for (var i = 1; i < points.Count && length <= longest; i++)
        {
            var (from, to) = (points[i - 1], points[i]);
            var height = Math.Abs(to.Y - from.Y);
            var inView = Math.Abs(Math.Clamp(to.Y, plot.Top, plot.Bottom) - Math.Clamp(from.Y, plot.Top, plot.Bottom));
            if (inView > 0) { length += from.DistanceTo(to) * inView / height; }
            else if (height == 0 && from.Y >= plot.Top && from.Y <= plot.Bottom) { length += Math.Abs(to.X - from.X); }
        }

        return length > longest;
    }

    private void RenderTrace(IRenderContext rc, IList<ScreenPoint> pointsToRender)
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
