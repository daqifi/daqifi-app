namespace Daqifi.SignalLab.Analysis;

/// <summary>Round numbers for the lines of an axis.</summary>
public static class AxisScale
{
    /// <summary>The smallest of 1, 2, 5, 10, 20, 50... that gives at most <paramref name="most"/> steps in <paramref name="span"/>.</summary>
    public static double Step(double span, int most)
    {
        if (!(span > 0) || !double.IsFinite(span)) { return 1; }
        var raw = span / Math.Max(1, most);
        var decade = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        // The small allowance is for a span that is a round number already: 0.1 has no exact form.
        foreach (var factor in (ReadOnlySpan<double>)[1, 2, 5])
        {
            if (raw <= factor * decade * (1 + 1e-9)) { return factor * decade; }
        }

        return 10 * decade;
    }

    /// <summary>The multiples of <paramref name="step"/> from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static IEnumerable<double> Lines(double from, double to, double step)
    {
        var last = (long)Math.Floor(to / step + 1e-9);
        for (var n = (long)Math.Ceiling(from / step - 1e-9); n <= last; n++) { yield return n * step; }
    }

    /// <summary>The lines 1, 2 and 5 of each decade, with whether each one starts its decade.</summary>
    public static IEnumerable<(double Value, bool IsDecade)> LogLines(double from, double to)
    {
        for (var decade = Math.Pow(10, Math.Floor(Math.Log10(from))); decade <= to; decade *= 10)
        {
            foreach (var factor in (int[])[1, 2, 5])
            {
                var value = factor * decade;
                if (value >= from * (1 - 1e-9) && value <= to * (1 + 1e-9)) { yield return (value, factor == 1); }
            }
        }
    }
}

/// <summary>
/// The value axis of a picture that changes all the time. It grows at once, so nothing is cut, and gets
/// smaller only after the values were small for a while, so it does not jump with each frame.
/// </summary>
public sealed class SteadyRange(double holdSeconds = 2)
{
    private double _smallSince = double.NaN;

    public double Low { get; private set; } = double.NaN;

    public double High { get; private set; } = double.NaN;

    /// <summary>Forgets the range, for another signal or another unit.</summary>
    public void Reset() => Low = High = _smallSince = double.NaN;

    /// <summary>Takes the range that fits the newest values, already in round numbers.</summary>
    public void Fit(double low, double high, double nowSeconds)
    {
        if (double.IsNaN(Low))
        {
            (Low, High) = (low, high);
            return;
        }

        var isSmaller = low > Low || high < High;
        Low = Math.Min(Low, low);
        High = Math.Max(High, high);
        if (!isSmaller)
        {
            _smallSince = double.NaN;
            return;
        }

        if (double.IsNaN(_smallSince)) { _smallSince = nowSeconds; }
        if (nowSeconds - _smallSince < holdSeconds) { return; }
        (Low, High) = (low, high);
        _smallSince = double.NaN;
    }
}
