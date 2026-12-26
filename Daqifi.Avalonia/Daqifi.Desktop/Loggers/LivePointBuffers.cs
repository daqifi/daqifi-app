using Daqifi.Desktop.Helpers;
using OxyPlot;
using ChannelKey = (string deviceSerial, string channelName);

namespace Daqifi.Desktop.Logger;

/// <summary>
/// The points of the live plot: for each channel the list of every sample it still holds, and while the
/// plot follows a fixed window a reduced copy of that list to draw (issue #961). Owns how long the lists
/// get, how fine the copies are, and the newest X.
/// </summary>
/// <remarks>Not thread-safe: the caller holds <c>PlotModel.SyncRoot</c>, as for the series that draw the lists.</remarks>
internal sealed class LivePointBuffers
{
    /// <summary>
    /// The fewest points each channel keeps once it is full. With no window (Auto), or a window that
    /// holds fewer points than this, it is the whole history: a look back after a pause reaches this far.
    /// </summary>
    private const int LIVE_WINDOW_POINTS = 5000;

    /// <summary>
    /// How far a list may grow past <see cref="LIVE_WINDOW_POINTS"/> before its oldest points are dropped
    /// in one go. A list holds 5,000 to 5,249 points, so the time axis stretches by at most 5% before it
    /// snaps back, and the buffer copy happens once per 250 samples instead of on every sample. A longer
    /// list drops a twentieth of itself at a time, for the same reason.
    /// </summary>
    private const int LIVE_TRIM_BATCH = 250;

    /// <summary>
    /// The most points all channels hold together (issue #499). A fixed time window keeps every point
    /// inside it, so the history grows with window × rate, but never past this: 2,000,000 points are
    /// 32 MB, and up to 32 MB more for the copy a pause draws. Shared out evenly, never below
    /// <see cref="LIVE_WINDOW_POINTS"/> a channel. One channel at 1 kHz fills a 5 min window with 300,000
    /// points; at a higher rate, or with many channels, the left of a long window is empty.
    /// </summary>
    internal const int MAX_LIVE_POINTS = 2_000_000;

    /// <summary>The plot width the copies assume before the plot has been laid out (and in tests).</summary>
    internal const double DEFAULT_PLOT_WIDTH_PX = 1000;

    /// <summary>
    /// How many syncs (about one a redraw) a new plot width must hold before the reduced copies are
    /// built again for it: about a quarter of a second, so a drag of the window edge does not read
    /// every sample on each redraw (review of PR #963: about 21 ms a time at 1.9 million samples).
    /// </summary>
    internal const int WIDTH_SETTLE_SYNCS = 8;

    /// <summary>The time between two samples comes from this many blocks of a channel's newest samples.</summary>
    private const int INTERVAL_BLOCKS = 10;

    /// <summary>The number of sample intervals in one of those blocks.</summary>
    private const int INTERVAL_BLOCK_SIZE = 10;

    private readonly Dictionary<ChannelKey, LivePointReducer> _reducers = [];

    /// <summary>The column width of the reduced copies, in milliseconds; 0 while the plot draws the full lists.</summary>
    private double _columnMs;

    /// <summary>The followed span (ms) and the plot width (px) that <see cref="_columnMs"/> was made from.</summary>
    private double _spanMs, _widthPx;

    /// <summary>A new plot width and for how many syncs in a row it has held, while a resize settles.</summary>
    private double _settlingWidthPx;
    private int _settlingSyncs;

    /// <summary><see cref="MAX_LIVE_POINTS"/>, lower in tests so the budget is reached with few samples.</summary>
    public int MaxPoints { get; set; } = MAX_LIVE_POINTS;

    /// <summary>Every sample each channel holds, in X order. A gap in the line is a <see cref="DataPoint.Undefined"/>.</summary>
    public Dictionary<ChannelKey, List<DataPoint>> Points { get; } = [];

    /// <summary>The greatest X (elapsed ms) added so far, NaN when there is none: the live edge.</summary>
    public double LatestX { get; private set; } = double.NaN;

    /// <summary>True while the plot draws the reduced copies, false while it draws the full lists.</summary>
    public bool IsReduced => _columnMs > 0;

    /// <summary>What the plot draws for a channel while it follows the live edge.</summary>
    public List<DataPoint> Drawn(ChannelKey key) => IsReduced ? _reducers[key].Points : Points[key];

    /// <summary>Starts an empty list for a new channel.</summary>
    public void AddChannel(ChannelKey key)
    {
        Points.Add(key, []);
        var reducer = new LivePointReducer();
        reducer.Reset(_columnMs);
        _reducers.Add(key, reducer);

        // Each share of the budget is now smaller. A channel that went quiet gets no more samples, so
        // Trim would never cut it back: cut every list to its new share here, oldest points first.
        var share = Share;
        foreach (var points in Points.Values)
        {
            if (points.Count > share)
            {
                points.RemoveRange(0, points.Count - share);
            }
        }
    }

    /// <summary>Adds a sample, after a gap marker when <paramref name="followsGap"/> is true.</summary>
    public void Add(ChannelKey key, DataPoint point, bool followsGap)
    {
        // Not Math.Max, which returns NaN when either side is NaN.
        if (double.IsNaN(LatestX) || point.X > LatestX)
        {
            LatestX = point.X;
        }

        var points = Points[key];
        if (followsGap)
        {
            Add(key, points, DataPoint.Undefined);
        }

        Add(key, points, point);
        Trim(points);
    }

    /// <summary>Breaks every line once, where points were lost.</summary>
    public void BreakLines()
    {
        foreach (var (key, points) in Points)
        {
            Add(key, points, DataPoint.Undefined);
        }
    }

    private void Add(ChannelKey key, List<DataPoint> points, DataPoint point)
    {
        points.Add(point);
        if (IsReduced)
        {
            _reducers[key].Add(point);
        }
    }

    /// <summary>Forgets one channel.</summary>
    public void RemoveChannel(ChannelKey key)
    {
        Points.Remove(key);
        _reducers.Remove(key);
    }

    /// <summary>Forgets every channel and the live edge.</summary>
    public void Clear()
    {
        Points.Clear();
        _reducers.Clear();
        LatestX = double.NaN;
    }

    /// <summary>
    /// Keeps the reduced copies in step with the plot: a column is one pixel, the followed span over the
    /// plot width. A new span builds the copies again from the full lists at once. A resized plot (more
    /// than 2% wider or narrower) does so when the new width has held for <see cref="WIDTH_SETTLE_SYNCS"/>
    /// syncs; until then the copies keep the old column width. The copies also drop what the full lists
    /// trimmed.
    /// </summary>
    /// <param name="spanMs">The time the plot follows, or 0 to draw the full lists, which then stay short.</param>
    /// <param name="plotWidthPx">The width of the plot area; small or 0 before the plot is laid out.</param>
    public void Sync(double spanMs, double plotWidthPx)
    {
        var width = plotWidthPx >= 100 ? plotWidthPx : DEFAULT_PLOT_WIDTH_PX;
        var rebuild = spanMs != _spanMs;
        if (!rebuild && spanMs > 0 && Math.Abs(width / _widthPx - 1) > 0.02)
        {
            _settlingSyncs = width == _settlingWidthPx ? _settlingSyncs + 1 : 1;
            _settlingWidthPx = width;
            rebuild = _settlingSyncs >= WIDTH_SETTLE_SYNCS;
        }

        if (rebuild)
        {
            _spanMs = spanMs;
            _widthPx = width;
            _columnMs = spanMs > 0 ? spanMs / width : 0;
            _settlingSyncs = 0;
        }

        foreach (var (key, reducer) in _reducers)
        {
            var points = Points[key];
            if (rebuild)
            {
                reducer.Reset(_columnMs);
                if (IsReduced)
                {
                    reducer.AddRange(points);
                }
            }

            if (IsReduced)
            {
                var first = points.FirstOrDefault(p => !double.IsNaN(p.X));
                reducer.TrimBefore(points.Count > 0 ? first.X : double.MaxValue);
            }
        }
    }

    /// <summary>
    /// The time between two samples of the fastest channel in milliseconds, or null when no channel has
    /// two samples yet. A whole number of hertz, as the rate setting is: the ticks are not exact, and
    /// 0.9999 ms is 1 kHz, not a rate that needs a fourth decimal. 1005 Hz does need it (issue #1211).
    /// </summary>
    public double? SampleIntervalMs()
    {
        var fastest = double.PositiveInfinity;
        Span<double> blocks = stackalloc double[INTERVAL_BLOCKS];
        foreach (var points in Points.Values)
        {
            // The median block: a gap, or a reading that the channel's scale rejected, makes one block
            // longer and must not change the result.
            var size = Math.Min(INTERVAL_BLOCK_SIZE, points.Count - 1);
            var used = 0;
            for (var end = points.Count - 1; size > 0 && end >= size && used < blocks.Length; end -= size)
            {
                // False for NaN: a gap marker at an end of the block.
                if ((points[end].X - points[end - size].X) / size is > 0 and var interval)
                {
                    blocks[used++] = interval;
                }
            }

            if (used > 0)
            {
                blocks[..used].Sort();
                fastest = Math.Min(fastest, blocks[(used - 1) / 2]);
            }
        }

        return double.IsFinite(fastest)
            ? ElapsedTimeFormat.MS_PER_SECOND / Math.Max(1, Math.Round(ElapsedTimeFormat.MS_PER_SECOND / fastest))
            : null;
    }

    /// <summary>The most points one channel may hold: an even share of the budget, never below the floor.</summary>
    private int Share => Math.Max(LIVE_WINDOW_POINTS, MaxPoints / Math.Max(1, Points.Count));

    /// <summary>
    /// Drops a list's oldest points once a batch of them has left the followed span (issue #499), or the
    /// list is past its share of the budget. In batches, not one point per sample: RemoveAt(0) on a full
    /// list moved the whole buffer on every sample.
    /// </summary>
    private void Trim(List<DataPoint> points)
    {
        var removable = points.Count - LIVE_WINDOW_POINTS;
        if (removable < LIVE_TRIM_BATCH)
        {
            return;
        }

        // With no span, everything past the floor may go. A gap marker (NaN X) at the batch edge counts
        // as old.
        var batch = Math.Min(removable, Math.Max(LIVE_TRIM_BATCH, points.Count / 20));
        if (points.Count <= Share && points[batch - 1].X >= LatestX - _spanMs)
        {
            return;
        }

        points.RemoveRange(0, batch);
    }
}
