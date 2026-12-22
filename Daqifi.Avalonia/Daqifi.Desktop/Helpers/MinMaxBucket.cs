using OxyPlot;

namespace Daqifi.Desktop.Helpers;

/// <summary>
/// The points that stand for all samples of one channel in one part of the time range: the lowest and
/// the highest, so that a pulse of one sample still shows. A struct, used again for each part.
/// </summary>
internal struct MinMaxBucket
{
    private DataPoint _lowest;
    private DataPoint _highest;
    private DataPoint _lastChange;
    private bool _hasPoints;

    /// <summary>Adds the next sample, in time order.</summary>
    public void Add(DataPoint point)
    {
        if (!_hasPoints)
        {
            _lowest = _highest = _lastChange = point;
            _hasPoints = true;
            return;
        }

        if (point.Y != _lastChange.Y) { _lastChange = point; }
        if (point.Y < _lowest.Y) { _lowest = point; }
        if (point.Y > _highest.Y) { _highest = point; }
    }

    /// <summary>
    /// Writes the points in time order to <paramref name="output"/>, one when the value never moved, and
    /// starts again. Writes nothing for a part with no sample.
    /// </summary>
    /// <param name="output">The reduced line.</param>
    /// <param name="holdsValue">
    /// True for a digital channel, whose line holds each value until the next point (issue #1278): when
    /// the signal changed back after the later extreme, that change is a third point. Without it, a pulse
    /// would last until the next part that has a sample.
    /// </param>
    public void MoveTo(List<DataPoint> output, bool holdsValue)
    {
        if (!_hasPoints) { return; }

        _hasPoints = false;
        var (earlier, later) = _lowest.X <= _highest.X ? (_lowest, _highest) : (_highest, _lowest);
        output.Add(earlier);
        if (later.Y != earlier.Y) { output.Add(later); }
        // The value and not only the time: the change back can have the timestamp of the pulse.
        if (holdsValue && (_lastChange.X > later.X || _lastChange.Y != later.Y)) { output.Add(_lastChange); }
    }
}
