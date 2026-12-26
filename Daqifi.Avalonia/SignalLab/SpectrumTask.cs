using System.Diagnostics;
using System.Numerics;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>What the lab knows about the spectrum of a signal now.</summary>
/// <param name="Frame">The newest spectrum, or null when there is none yet.</param>
/// <param name="Collected">How many samples without a gap there are, up to <paramref name="Needed"/>.</param>
/// <param name="Needed">The samples that a frame of the chosen length needs.</param>
public sealed record SpectrumState(SpectrumFrame? Frame, int Collected, int Needed)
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
    private readonly int _tasksAtOnce;
    private SpectrumAnalyzer? _analyzer;
    private long _seen;
    private long _nextAt;
    private volatile SpectrumState _state;

    /// <param name="signal">The signal to transform.</param>
    /// <param name="settings">How to transform it.</param>
    /// <param name="tasksAtOnce">How many spectra are open, which share the worker thread.</param>
    public SpectrumTask(SignalKey signal, SpectrumSettings settings, int tasksAtOnce = 1)
    {
        Signal = signal;
        Settings = settings;
        _tasksAtOnce = tasksAtOnce;
        _values = new double[settings.Length];
        _ticks = new long[settings.Length];
        _state = new SpectrumState(null, 0, settings.Length);
    }

    public SignalKey Signal { get; }

    public SpectrumSettings Settings { get; }

    /// <summary>The newest result. Any thread can read it.</summary>
    public SpectrumState State => _state;

    protected override void Run(SignalLabEngine engine)
    {
        var now = Stopwatch.GetTimestamp();
        if (now < _nextAt) { return; }
        var ring = engine.RingOf(Signal);
        // Twice the frame: a longer copy must not run into the place where the device thread writes.
        ring.EnsureCapacity(2 * Settings.Length);
        var written = ring.Written;
        if (written == _seen) { return; }

        var count = ring.CopyNewest(_values, _ticks);
        var timing = SampleTiming.Read(_ticks.AsSpan(0, count));
        var usable = Math.Min(timing.UniformCount, Settings.Length);
        var newSamples = (int)Math.Min(written - _seen, usable);
        _seen = written;
        if (usable < ShortestFrame)
        {
            // A gap, or a new run: the average must not mix what was before it with what comes now.
            _analyzer = null;
            _state = new SpectrumState(_state.Frame, usable, Settings.Length);
            return;
        }

        var length = 1 << BitOperations.Log2((uint)usable);
        if (_analyzer?.Settings.Length != length) { _analyzer = new SpectrumAnalyzer(Settings with { Length = length }); }
        var frame = _analyzer.Add(_values.AsSpan(count - length, length), timing.RateHz, newSamples);
        _state = new SpectrumState(frame, usable, Settings.Length);
        _nextAt = now + Math.Max(Interval, (Stopwatch.GetTimestamp() - now) * CostFactor * _tasksAtOnce);
    }
}
