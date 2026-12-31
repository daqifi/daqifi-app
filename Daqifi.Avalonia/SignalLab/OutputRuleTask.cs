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
    private readonly double[] _values = new double[BlockSize];
    private readonly long[] _ticks = new long[BlockSize];
    private readonly long[] _positions = new long[rules.Count];

    /// <summary>The run, or null when no stream runs.</summary>
    private OutputRuleSet? _run;
    private bool? _level;

    /// <summary>
    /// No sample came since the last level for silence. The link is possibly dead, so nobody knows if the board got it.
    /// </summary>
    public bool IsSilent { get; private set; }

    /// <summary>Starts to look, from the next sample on.</summary>
    public void Begin(SignalLabEngine engine)
    {
        lock (_gate)
        {
            for (var i = 0; i < rules.Count; i++) { _positions[i] = engine.RingOf(rules[i].Signal).Written; }
            _run = new OutputRuleSet(rules.Select(r => r.Rule), silence);
            _level = null;
            IsSilent = false;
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
            var hasSamples = false;
            for (var i = 0; i < rules.Count; i++)
            {
                var ring = engine.RingOf(rules[i].Signal);
                var count = 0;
                while ((count = ring.ReadFrom(ref _positions[i], _values, _ticks)) > 0)
                {
                    hasSamples = true;
                    foreach (var value in _values.AsSpan(0, count)) { run.AddValue(i, value); }
                }
            }

            KeepWorkerAwake();
            if (hasSamples) { IsSilent = false; }
            if (run.TakeLevel() is not { } level) { return; }
            _level = level;
            IsSilent = !hasSamples;
        }

        changed();
    }

    /// <summary>No sample wakes the worker when the samples stop, and that is what a rule must find out.</summary>
    private void KeepWorkerAwake() => NextAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
}
