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

    /// <inheritdoc />
    protected override void RenderLine(IRenderContext rc, IList<ScreenPoint> pointsToRender)
    {
        if (!IsDigital)
        {
            base.RenderLine(rc, pointsToRender);
            return;
        }

        _steps.Clear();
        foreach (var point in pointsToRender)
        {
            if (_steps.Count > 0)
            {
                AddStep(new ScreenPoint(point.X, _steps[^1].Y));
            }

            AddStep(point);
        }

        // Not DrawReducedLine, which drops points nearer than 2 px and so slopes the edges of a narrow pulse.
        rc.DrawLine(_steps, GetSelectableColor(ActualColor), StrokeThickness,
            EdgeRenderingMode.GetActual(EdgeRenderingMode.PreferSharpness), ActualDashArray, LineJoin);
    }

    /// <summary>Adds a corner, or makes the last horizontal stretch longer when the value did not change.</summary>
    private void AddStep(ScreenPoint point)
    {
        if (_steps.Count > 1 && _steps[^1].Y == point.Y && _steps[^2].Y == point.Y)
        {
            _steps[^1] = point;
        }
        else if (_steps.Count == 0 || !_steps[^1].Equals(point))
        {
            _steps.Add(point);
        }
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
