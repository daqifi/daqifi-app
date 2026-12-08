using OxyPlot;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Keeps a reduced copy of one live series for drawing (issue #961): for each column of X (one pixel
/// of the plot wide), the first, lowest, highest and last sample, in X order. A line through these
/// points looks the same at that width as the line through every sample, and every peak stays.
/// </summary>
/// <remarks>
/// <para>OxyPlot reads every point it is given on each redraw: once to find the axis range and once
/// to transform and decimate. A 5 min window at 7746 Hz is about a million points, and that cost the
/// UI thread about 45 ms a redraw. The reduced copy holds at most four points a column, so a redraw
/// costs what a few thousand points cost, however many samples the window holds.</para>
/// <para>Built as the samples arrive, O(1) a sample: the columns are fixed in X (column n covers
/// <c>[n·w, (n+1)·w)</c>), so a column is final once a sample lands past it, and only the newest
/// column is written again. A column of four samples or fewer keeps them all, so a sparse series is
/// drawn exactly as before. Every point it holds is a real sample, so the tracker reads real values.
/// A gap marker (NaN X) is kept as it is, so the line still breaks there.</para>
/// <para>Not thread-safe: the caller holds <c>PlotModel.SyncRoot</c>, as for the full point list.</para>
/// </remarks>
public sealed class LivePointReducer
{
    private const int KEPT_A_COLUMN = 4;

    private readonly DataPoint[] _openFirstPoints = new DataPoint[KEPT_A_COLUMN];
    private long _openColumn = long.MinValue;
    private int _openStart;
    private int _openCount;
    private DataPoint _min;
    private DataPoint _max;
    private DataPoint _last;

    /// <summary>The reduced points, in X order: what the plot draws.</summary>
    public List<DataPoint> Points { get; } = [];

    /// <summary>The width of one column in X (milliseconds), or 0 when no width is set yet.</summary>
    public double ColumnWidth { get; private set; }

    /// <summary>Drops every point and starts again with columns <paramref name="columnWidth"/> wide.</summary>
    public void Reset(double columnWidth)
    {
        ColumnWidth = columnWidth;
        Points.Clear();
        _openColumn = long.MinValue;
        _openCount = 0;
    }

    /// <summary>Adds the samples of <paramref name="points"/> in order, as <see cref="Add"/> does.</summary>
    public void AddRange(List<DataPoint> points)
    {
        foreach (var point in points)
        {
            Add(point);
        }
    }

    /// <summary>Adds the next sample. X must not go back, apart from gap markers (NaN X).</summary>
    public void Add(DataPoint point)
    {
        if (double.IsNaN(point.X))
        {
            // A gap: the open column is final, and the line breaks here.
            _openColumn = long.MinValue;
            Points.Add(point);
            return;
        }

        var column = (long)Math.Floor(point.X / ColumnWidth);
        if (column != _openColumn)
        {
            _openColumn = column;
            _openStart = Points.Count;
            _openCount = 0;
        }

        if (_openCount < KEPT_A_COLUMN)
        {
            _openFirstPoints[_openCount] = point;
        }

        if (_openCount == 0 || point.Y < _min.Y)
        {
            _min = point;
        }

        if (_openCount == 0 || point.Y > _max.Y)
        {
            _max = point;
        }

        _last = point;
        _openCount++;
        WriteOpenColumn();
    }

    /// <summary>
    /// Drops the points before <paramref name="x"/>: the full list dropped its samples before there.
    /// A gap marker in front of the first kept point goes with them.
    /// </summary>
    public void TrimBefore(double x)
    {
        var count = 0;
        while (count < Points.Count && (double.IsNaN(Points[count].X) || Points[count].X < x))
        {
            count++;
        }

        if (count == 0)
        {
            return;
        }

        Points.RemoveRange(0, count);
        _openStart = Math.Max(0, _openStart - count);
    }

    /// <summary>Writes the open column again: all of its samples while it has four or fewer, else first, min, max and last.</summary>
    private void WriteOpenColumn()
    {
        Points.RemoveRange(_openStart, Points.Count - _openStart);
        if (_openCount <= KEPT_A_COLUMN)
        {
            for (var i = 0; i < _openCount; i++)
            {
                Points.Add(_openFirstPoints[i]);
            }

            return;
        }

        var first = _openFirstPoints[0];
        var (low, high) = _min.X <= _max.X ? (_min, _max) : (_max, _min);
        Points.Add(first);
        Points.Add(low);
        Points.Add(high);
        Points.Add(_last);
    }
}
