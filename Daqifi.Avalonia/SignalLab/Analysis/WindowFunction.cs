namespace Daqifi.SignalLab.Analysis;

/// <summary>The window functions the spectrum offers.</summary>
public enum WindowKind
{
    /// <summary>The usual choice: good for finding a frequency and for noise.</summary>
    Hann,

    /// <summary>For a small signal next to a large one: its side lobes are 92 dB down.</summary>
    BlackmanHarris,

    /// <summary>For the amplitude of a sine: correct to 0.1 % at any frequency.</summary>
    FlatTop,

    /// <summary>No window. Only for a signal that repeats exactly in the frame, or a short pulse.</summary>
    Rectangular
}

/// <summary>
/// One window function for one frame length: its values, and what it does to the spectrum of a sine.
/// </summary>
/// <remarks>
/// Each window is a sum of cosines, so its spectrum has a closed form (<see cref="Lobe"/>). That gives
/// the exact place and height of a sine between two bins, and how far its side lobes reach, for each
/// window with the same code.
/// </remarks>
public sealed class WindowFunction
{
    // w[n] = c0 + c1 cos(2 pi n / N) + c2 cos(4 pi n / N) + ...
    private readonly double[] _terms;
    private readonly double[] _sideLobeLimits;

    public WindowFunction(WindowKind kind, int length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 2);
        Kind = kind;
        _terms = kind switch
        {
            WindowKind.Hann => [0.5, -0.5],
            WindowKind.BlackmanHarris => [0.35875, -0.48829, 0.14128, -0.01168],
            WindowKind.FlatTop => [0.21557895, -0.41663158, 0.277263158, -0.083578947, 0.006947368],
            WindowKind.Rectangular => [1.0],
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        Values = new double[length];
        double sum = 0, sumOfSquares = 0;
        for (var n = 0; n < length; n++)
        {
            var w = 0.0;
            for (var m = 0; m < _terms.Length; m++) { w += _terms[m] * Math.Cos(2 * Math.PI * m * n / length); }
            Values[n] = w;
            sum += w;
            sumOfSquares += w * w;
        }

        Sum = sum;
        NoiseBandwidthBins = length * sumOfSquares / (sum * sum);
        _sideLobeLimits = MakeSideLobeLimits(length);
    }

    public WindowKind Kind { get; }

    internal double[] Values { get; }

    /// <summary>The sum of the values: what the window multiplies the height of a sine by.</summary>
    internal double Sum { get; }

    /// <summary>The equivalent noise bandwidth, in bins. The power of a band is the sum of its bins divided by this.</summary>
    public double NoiseBandwidthBins { get; }

    /// <summary>Half the width of the main lobe, in bins: a sine shows in this many bins on each side.</summary>
    public int HalfLobeBins => _terms.Length;

    /// <summary>
    /// The lowest bin that a sine can be measured in. Below it, the lobe of the sine lies over the one at its
    /// negative frequency and over 0 Hz, and what comes out depends on where in its cycle the frame starts. The
    /// same number of bins below half of the sample rate is the highest one.
    /// </summary>
    /// <remarks>From the largest errors at any phase: at this bin 0.005 bin and 0.1 %, one bin lower up to 1 bin and 40 %.
    /// Without a window the side lobes are high everywhere, so there it is 2 % and gets better slowly.</remarks>
    public int LowestBin => Math.Max(3, HalfLobeBins);

    /// <summary>
    /// How high a sine of height 1 is, at <paramref name="offset"/> bins from its frequency. It is 1 at 0.
    /// </summary>
    internal double Lobe(double offset)
    {
        // At a whole number of bins one of the terms is 0 / 0. The limit there is that term's own height.
        var nearest = Math.Round(offset);
        if (Math.Abs(offset - nearest) < 1e-9)
        {
            var m = (int)Math.Abs(nearest);
            if (m >= _terms.Length) { return 0; }
            return m == 0 ? 1 : Math.Abs(_terms[m] / 2 / _terms[0]);
        }

        return Math.Abs(Math.Sin(Math.PI * offset)) * SideLobes(offset);
    }

    /// <summary>
    /// The highest that the side lobes of a sine of height 1 can be at <paramref name="distance"/> bins
    /// from its highest bin, or farther.
    /// </summary>
    internal double SideLobeLimit(int distance) => _sideLobeLimits[Math.Min(distance, _sideLobeLimits.Length - 1)];

    // The lobes do not only get lower with the distance: with some windows the sum below goes through 0.
    // So the limit is the highest value from here outwards. The sine is up to half a bin from its bin.
    private double[] MakeSideLobeLimits(int length)
    {
        const int steps = 4;
        var limits = new double[length];
        var highest = 0.0;
        for (var distance = length - 1; distance > HalfLobeBins; distance--)
        {
            for (var step = 0; step < steps; step++)
            {
                highest = Math.Max(highest, SideLobes(distance - 0.5 + (double)step / steps));
            }

            limits[distance] = highest;
        }

        Array.Fill(limits, 1, 0, Math.Min(length, HalfLobeBins + 1));
        return limits;
    }

    // The height of the side lobes without the sine that makes them go up and down.
    private double SideLobes(double offset)
    {
        var sum = _terms[0] / offset;
        for (var m = 1; m < _terms.Length; m++) { sum += _terms[m] * offset / (offset * offset - m * m); }
        return Math.Abs(sum / (Math.PI * _terms[0]));
    }

    /// <summary>
    /// How far a sine is from the highest bin (0 to 0.5), from the height of its higher neighbour as a
    /// part of the height of the highest bin.
    /// </summary>
    internal double OffsetFromRatio(double neighbourRatio)
    {
        // The ratio grows from Lobe(1) at offset 0 to 1 at offset 0.5.
        double low = 0, high = 0.5;
        if (neighbourRatio <= Lobe(1)) { return 0; }
        if (neighbourRatio >= 1) { return 0.5; }
        for (var i = 0; i < 40; i++)
        {
            var middle = (low + high) / 2;
            if (Lobe(1 - middle) / Lobe(middle) < neighbourRatio) { low = middle; } else { high = middle; }
        }

        return (low + high) / 2;
    }
}
