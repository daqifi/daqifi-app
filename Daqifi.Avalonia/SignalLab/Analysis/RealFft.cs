using System.Numerics;

namespace Daqifi.SignalLab.Analysis;

/// <summary>
/// The Fourier transform of a real signal whose length is a power of two. It makes no object after the
/// constructor. An instance has its own work memory, so one thread at a time can use it.
/// </summary>
public sealed class RealFft
{
    // A real signal of N values is transformed as a complex one of N / 2: half of the work.
    private readonly int _half;
    private readonly int[] _bitReversed;
    private readonly double[] _cos;
    private readonly double[] _sin;
    private readonly double[] _re;
    private readonly double[] _im;

    public RealFft(int length)
    {
        if (length < 4 || !BitOperations.IsPow2(length))
        {
            throw new ArgumentException("The length must be a power of two, 4 or more.", nameof(length));
        }

        Length = length;
        _half = length / 2;
        _re = new double[_half];
        _im = new double[_half];

        // Each factor from its own angle. A product of the factor before it collects rounding errors.
        _cos = new double[_half];
        _sin = new double[_half];
        for (var k = 0; k < _half; k++) { (_sin[k], _cos[k]) = Math.SinCos(-2 * Math.PI * k / length); }

        _bitReversed = new int[_half];
        var bits = BitOperations.Log2((uint)_half);
        for (var i = 1; i < _half; i++) { _bitReversed[i] = (_bitReversed[i >> 1] >> 1) | ((i & 1) << (bits - 1)); }
    }

    public int Length { get; }

    /// <summary>The number of results: 0 Hz up to and with half of the sample rate.</summary>
    public int BinCount => _half + 1;

    /// <summary>
    /// Transforms <paramref name="input"/> and writes the square of the size of each result, with no
    /// scaling, to <paramref name="power"/>.
    /// </summary>
    public void Power(ReadOnlySpan<double> input, Span<double> power)
    {
        if (input.Length != Length) { throw new ArgumentException($"Needs {Length} values.", nameof(input)); }
        if (power.Length < BinCount) { throw new ArgumentException($"Needs room for {BinCount} results.", nameof(power)); }

        for (var i = 0; i < _half; i++)
        {
            var from = _bitReversed[i];
            _re[i] = input[2 * from];
            _im[i] = input[2 * from + 1];
        }

        Transform();

        power[0] = Square(_re[0] + _im[0]);
        power[_half] = Square(_re[0] - _im[0]);
        for (int k = 1, mirror = _half - 1; k <= mirror; k++, mirror--)
        {
            // The transform of the even values and that of the odd values, taken apart again.
            var evenRe = (_re[k] + _re[mirror]) / 2;
            var evenIm = (_im[k] - _im[mirror]) / 2;
            var oddRe = (_im[k] + _im[mirror]) / 2;
            var oddIm = (_re[mirror] - _re[k]) / 2;
            var turnedRe = oddRe * _cos[k] - oddIm * _sin[k];
            var turnedIm = oddRe * _sin[k] + oddIm * _cos[k];
            power[k] = Square(evenRe + turnedRe) + Square(evenIm + turnedIm);
            power[mirror] = Square(evenRe - turnedRe) + Square(evenIm - turnedIm);
        }
    }

    private void Transform()
    {
        var re = _re;
        var im = _im;
        for (var size = 2; size <= _half; size *= 2)
        {
            var step = size / 2;
            var turn = 2 * _half / size;
            for (var start = 0; start < _half; start += size)
            {
                for (int k = start, t = 0; k < start + step; k++, t += turn)
                {
                    var other = k + step;
                    var tr = re[other] * _cos[t] - im[other] * _sin[t];
                    var ti = re[other] * _sin[t] + im[other] * _cos[t];
                    re[other] = re[k] - tr;
                    im[other] = im[k] - ti;
                    re[k] += tr;
                    im[k] += ti;
                }
            }
        }
    }

    private static double Square(double x) => x * x;
}
