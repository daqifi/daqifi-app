using Daqifi.Core.Channel;
using Daqifi.Core.Device;

namespace RecordingBench;

/// <summary>
/// The samples of a recording. The same seed gives the same samples, and any frame can be made again
/// from its number, so a reader can check what it reads with no copy of what was written. The ticks
/// come from Core's <see cref="TimestampProcessor"/> and the volts from Core's
/// <see cref="AnalogChannel"/>, so the bits are the ones a real recording has.
/// </summary>
internal sealed class Generator
{
    internal const int Channels = 16;
    private const uint Clock = 42_000_000;
    private static readonly DateTime Start = new(2026, 12, 23, 9, 0, 0, 123, DateTimeKind.Local);

    private readonly string _set;
    private readonly int _hz;
    private readonly int _resolution;
    private readonly double _noise;
    private readonly double[][] _volts;
    private readonly TimestampProcessor _clock = new();
    private uint _device = 4_000_000_000;
    private long _next;

    public Generator(string set, int hz)
    {
        _set = set;
        _hz = hz;
        (_resolution, _noise) = set == "wide" ? (262144, 6.0) : (4096, 1.5);
        _clock.SetTimestampFrequency("bench", Clock);
        _volts = new double[Channels][];
        if (set == "random") { return; }

        for (var c = 0; c < Channels; c++)
        {
            var channel = new AnalogChannel(c, (uint)(_resolution - 1))
            {
                PortRange = set == "wide" ? 10 : 5,
                CalibrationSlope = 1.0 + 0.0037 * Math.Sin(c + 1),
                CalibrationOffset = 0.00213 * Math.Cos(3 * c + 1),
                InternalScaleM = 1.0,
            };
            _volts[c] = new double[_resolution];
            for (var n = 0; n < _resolution; n++)
            {
                var volts = channel.GetScaledValue(set == "wide" ? n - _resolution / 2 : n);
                // "x * 12.34 + 5" and two that are not a line, as a user can write them.
                _volts[c][n] = set != "scaled" ? volts
                    : (c % 3) switch { 0 => volts * 12.34 + 5, 1 => volts * volts * 3.7, _ => Math.Log(volts + 1.5) * 100 };
            }
        }
    }

    public int Hz => _hz;

    /// <summary>Fills the next frames: one tick for each frame, and <see cref="Channels"/> values for each.</summary>
    public void Next(Span<long> ticks, Span<double> values)
    {
        for (var i = 0; i < ticks.Length; i++, _next++)
        {
            // Now and then the stream has a gap, and now and then one tick of jitter.
            var cycles = Clock / (uint)_hz;
            if (_next % 200_003 == 200_002) { cycles *= 1 + (uint)(_next % 97); }
            if (_next % 30_011 == 30_010) { cycles += 42; }
            if (_next == 0) { _clock.ProcessTimestamp("bench", _device); }
            _device = unchecked(_device + cycles);
            ticks[i] = Ticks(_clock.ProcessTimestamp("bench", _device).Timestamp);
            Frame(_next, values.Slice(i * Channels, Channels));
        }
    }

    private long _offset = long.MinValue;

    // Core starts the clock at the present time. The set must be the same each run, so it is moved.
    private long Ticks(DateTime timestamp)
    {
        if (_offset == long.MinValue) { _offset = Start.Ticks - timestamp.Ticks; }
        return timestamp.Ticks + _offset;
    }

    /// <summary>The values of frame <paramref name="f"/>, from its number alone.</summary>
    public void Frame(long f, Span<double> values)
    {
        var t = (double)f / _hz;
        for (var c = 0; c < Channels; c++)
        {
            var random = Mix((ulong)f * Channels + (ulong)c);
            if (_set == "random")
            {
                values[c] = BitConverter.UInt64BitsToDouble((random >> 2) | 0x3000000000000000UL);
                continue;
            }

            values[c] = _volts[c][Count(t, c, random)];
        }
    }

    /// <summary>The ADC counts of the same frames, which the app does not get: Core gives it volts.</summary>
    public void Counts(long first, Span<int> counts)
    {
        for (var i = 0; i < counts.Length; i++)
        {
            var (f, c) = (first + i / Channels, i % Channels);
            counts[i] = Count((double)f / _hz, c, Mix((ulong)f * Channels + (ulong)c));
        }
    }

    // The inputs of a real test: sines from 0.01 Hz to 400 Hz, ramps, steps, and quiet inputs.
    private int Count(double t, int c, ulong random)
    {
        var level = (c % 4) switch
        {
            0 => 0.5 + 0.42 * Math.Sin(2 * Math.PI * t * (0.01 + c * c * 1.7)),
            1 => 0.1 + 0.8 * (t * (0.02 + c * 0.003) % 1.0),
            2 => (long)(t * 0.5) % 2 == 0 ? 0.2 + c * 0.01 : 0.7,
            _ => 0.05 * c + 0.02,
        };
        return Math.Clamp((int)Math.Round(level * (_resolution - 1) + _noise * Gauss(random)), 0, _resolution - 1);
    }

    private static readonly float[] GaussTable = MakeGauss();

    private static double Gauss(ulong random) => GaussTable[(int)(random >> 48)];

    private static float[] MakeGauss()
    {
        var random = new Random(42);
        var table = new float[65536];
        for (var i = 0; i < table.Length; i++)
        {
            table[i] = (float)(Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));
        }

        return table;
    }

    private static ulong Mix(ulong z)
    {
        z = unchecked(z * 0x9E3779B97F4A7C15UL + 0x632BE59BD9B4E019UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        return z ^ (z >> 31);
    }
}
