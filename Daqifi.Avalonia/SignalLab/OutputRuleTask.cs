using System.Diagnostics;
using Daqifi.Core.Automation;

namespace Daqifi.SignalLab;

/// <summary>Looks at each sample of the signals that switch one output, and says which level it must get.</summary>
/// <remarks>
/// It gives a level to nobody: the UI thread takes it with <see cref="TakeLevel"/>, because the state of a pin
/// belongs there. A level that nobody took yet is replaced by the next one, so after <see cref="EndNow"/> no older
/// level can come out.
/// </remarks>
/// <param name="rules">The rules of the output, each with the key of the samples it looks at.</param>
/// <param name="silence">How long without a value until a rule is blind.</param>
/// <param name="changed">Called on the worker thread when there is a level to take.</param>
internal sealed class OutputRuleTask(
    IReadOnlyList<(SignalKey Signal, OutputRule Rule)> rules, TimeSpan silence, Action changed) : LabTask
{
    private const int BlockSize = 512;

    private readonly object _gate = new();
    /// <summary>Each signal one time, so that its rules look at the same samples.</summary>
    private readonly Source[] _sources =
        [.. rules.Select((rule, index) => (rule.Signal, Index: index)).GroupBy(r => r.Signal, r => r.Index).Select(g => new Source(g.Key, [.. g]))];

    /// <summary>The run, or null when no stream runs.</summary>
    private OutputRuleSet? _run;
    private bool? _level;

    /// <summary>The time stamp before which no level comes out.</summary>
    private long _heldUntil;

    /// <summary>The time stamp just before the last samples were looked at.</summary>
    private long _seenAt;

    /// <summary>
    /// No sample came since the last level for silence. The link is possibly dead, so nobody knows if the board got it.
    /// </summary>
    public bool IsSilent { get; private set; }

    /// <summary>Starts to look, from the next sample on.</summary>
    public void Begin(SignalLabEngine engine)
    {
        lock (_gate)
        {
            foreach (var source in _sources) { source.Position = engine.RingOf(source.Signal).Written; }
            _seenAt = Stopwatch.GetTimestamp();
            _run = new OutputRuleSet(rules.Select(r => r.Rule), silence);
            _level = null;
            IsSilent = false;
            _heldUntil = 0;
            KeepWorkerAwake();
        }

        engine.Wake();
    }

    /// <summary>Stops looking. What is left to take is the level for that, if the rules have one.</summary>
    public void EndNow()
    {
        lock (_gate)
        {
            if (_run is not { } run) { return; }
            run.End();
            _level = run.TakeLevel();
            _run = null;
            NextAt = 0;
        }
    }

    /// <summary>The level that the output must get now, one time, or null.</summary>
    public bool? TakeLevel()
    {
        lock (_gate)
        {
            var level = _level;
            _level = null;
            return level;
        }
    }

    protected override void Run(SignalLabEngine engine)
    {
        lock (_gate)
        {
            if (_run is not { } run) { return; }
            var before = Stopwatch.GetTimestamp();
            var hasSamples = AddSamples(engine, run);
            if (hasSamples) { _seenAt = before; }
            KeepWorkerAwake();
            var now = Stopwatch.GetTimestamp();
            if (hasSamples && IsSilent)
            {
                // A WiFi link that was dead gives the board the level for silence only now, together with these samples.
                // The next one at once would be a pulse of some milliseconds, which is bad for a relay.
                IsSilent = false;
                _heldUntil = now + (long)(OutputRuleSet.MinimumSwitchInterval.TotalSeconds * Stopwatch.Frequency);
            }

            if (now < _heldUntil) { return; }
            if (run.TakeLevel() is not { } level) { return; }
            _level = level;
            // A level can also come out between two samples, when the minimum time between two switches held it back.
            IsSilent = !hasSamples && Stopwatch.GetElapsedTime(_seenAt) >= silence;
        }

        changed();
    }

    /// <summary>
    /// Gives the rules the new samples of all signals in the order of their time. Two rules can want different levels,
    /// and the later crossing wins. Returns whether there was one.
    /// </summary>
    private bool AddSamples(SignalLabEngine engine, OutputRuleSet run)
    {
        // The stream goes on meanwhile. What comes after this moment waits for the next time: here one signal could
        // have it already and another one not yet.
        var until = _sources.Max(s => engine.RingOf(s.Signal).NewestTicks) ?? long.MinValue;
        foreach (var source in _sources) { source.Fill(engine); }

        var hasSamples = false;
        while (_sources.Where(s => s.HasSample).MinBy(s => s.Ticks) is { } next && next.Ticks <= until)
        {
            hasSamples = true;
            foreach (var rule in next.Rules) { run.AddValue(rule, next.Value); }
            next.Advance(engine);
        }

        foreach (var source in _sources) { source.GiveBack(); }
        return hasSamples;
    }

    /// <summary>One signal, with the samples that its rules did not see yet.</summary>
    private sealed class Source(SignalKey signal, int[] rules)
    {
        private readonly double[] _values = new double[BlockSize];
        private readonly long[] _ticks = new long[BlockSize];
        private int _count;
        private int _next;

        public SignalKey Signal { get; } = signal;

        public int[] Rules { get; } = rules;

        /// <summary>The number of the first sample in its ring that is not here yet.</summary>
        public long Position { get; set; }

        public bool HasSample => _next < _count;

        public double Value => _values[_next];

        public long Ticks => _ticks[_next];

        public void Fill(SignalLabEngine engine)
        {
            var position = Position;
            _count = engine.RingOf(Signal).ReadFrom(ref position, _values, _ticks);
            (Position, _next) = (position, 0);
        }

        public void Advance(SignalLabEngine engine)
        {
            if (++_next == _count && _count == BlockSize) { Fill(engine); }
        }

        /// <summary>The samples that nobody took are read again the next time.</summary>
        public void GiveBack()
        {
            Position -= _count - _next;
            _count = _next = 0;
        }
    }

    /// <summary>No sample wakes the worker when the samples stop, and that is what a rule must find out.</summary>
    private void KeepWorkerAwake() => NextAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
}
