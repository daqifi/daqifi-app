using System.Diagnostics;
using System.Numerics;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>What the lab knows about the spectrum of a signal now.</summary>
/// <param name="Frame">The newest spectrum, or null when there is none yet.</param>
/// <param name="Collected">How many samples without a gap there are, up to <paramref name="Needed"/>.</param>
/// <param name="Needed">The samples that a frame of the chosen length needs.</param>
/// <param name="LostOneIn">Again and again a sample is missing, about one in this many, so the frame cannot fill. 0 when that is not so.</param>
public sealed record SpectrumState(SpectrumFrame? Frame, int Collected, int Needed, int LostOneIn = 0)
{
    /// <summary>True while the spectrum has fewer samples than the user asked for, so its bins are wider.</summary>
    public bool IsFilling => Collected < Needed;
}

/// <summary>Keeps the spectrum of one live signal up to date.</summary>
/// <remarks>
/// A frame of 4096 samples takes 4 s to fill at 1 kHz. Until then the task uses the longest frame that
/// the samples fill, so the user sees a rough spectrum at once and it gets finer.
/// </remarks>
public sealed class SpectrumTask : LabTask
{
    /// <summary>The shortest frame that is worth a look.</summary>
    internal const int ShortestFrame = 256;

    /// <summary>The time between two frames: 20 in a second.</summary>
    private static readonly long Interval = Stopwatch.Frequency / 20;

    /// <summary>A frame that is slow to compute waits this many times its own cost for the next one.</summary>
    private const int CostFactor = 10;

    private readonly double[] _values;
    private readonly long[] _ticks;
    private SpectrumAnalyzer? _analyzer;
    private long _seen;
    private long _lastTicks;
    private volatile SpectrumState _state;

    /// <param name="signal">The signal to transform.</param>
    /// <param name="settings">How to transform it.</param>
    public SpectrumTask(SignalKey signal, SpectrumSettings settings)
    {
        Signal = signal;
        Settings = settings;
        _values = new double[settings.Length];
        _ticks = new long[settings.Length];
        _state = new SpectrumState(null, 0, settings.Length);
    }

    public SignalKey Signal { get; }

    public SpectrumSettings Settings { get; }

    /// <summary>The newest result. Any thread can read it.</summary>
    public SpectrumState State => _state;

    /// <summary>How the spectrum changed in the last 30 s. Each frame alone, without the average.</summary>
    public Spectrogram OverTime { get; } = new(columns: 600, ticksPerColumn: TimeSpan.TicksPerSecond / 20);

    protected override void Run(SignalLabEngine engine)
    {
        var now = Stopwatch.GetTimestamp();
        if (now < NextAt) { return; }
        var ring = engine.RingOf(Signal);
        // Twice the frame: a longer copy must not run into the place where the device thread writes.
        ring.EnsureCapacity(2 * Settings.Length);
        var written = ring.Written;
        if (written == _seen) { return; }

        var count = ring.CopyNewest(_values, _ticks);
        var timing = SampleTiming.Read(_ticks.AsSpan(0, count));
        var usable = Math.Min(timing.UniformCount, Settings.Length);
        // After one gap the frame fills. With two in the time of one frame, the next one is on its way.
        var gaps = usable < count ? SampleTiming.CountGaps(_ticks.AsSpan(0, count)) : 0;
        var lostOneIn = gaps > 1 ? count / gaps : 0;
        var came = written - _seen;
        var newSamples = (int)Math.Min(came, usable);
        _seen = written;
        if (usable < ShortestFrame)
        {
            // A gap, or a new run: the average must not mix what was before it with what comes now.
            _analyzer = null;
            _state = new SpectrumState(_state.Frame, usable, Settings.Length, lostOneIn);
            return;
        }

        // As many samples came as the time says, so there is no gap since the frame before.
        var newest = _ticks[count - 1];
        var expected = (newest - _lastTicks) / (double)TimeSpan.TicksPerSecond * timing.RateHz;
        var isContinuous = _analyzer is not null && Math.Abs(expected - came) < 2 + 0.01 * came;
        _lastTicks = newest;

        var length = 1 << BitOperations.Log2((uint)usable);
        if (_analyzer?.Settings.Length != length) { _analyzer = new SpectrumAnalyzer(Settings with { Length = length }); }
        var frame = _analyzer.Add(_values.AsSpan(count - length, length), timing.RateHz, newSamples);
        OverTime.Add(_ticks[count - length / 2], _analyzer.NewestPower, timing.RateHz, isContinuous);
        _state = new SpectrumState(frame, usable, Settings.Length, lostOneIn);
        NextAt = now + Math.Max(Interval, (Stopwatch.GetTimestamp() - now) * CostFactor);
    }
}
