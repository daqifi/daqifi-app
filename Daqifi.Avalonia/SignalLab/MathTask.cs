using Daqifi.Desktop.Channel;
using Daqifi.SignalLab.Analysis;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.SignalLab;

/// <summary>Computes one math channel: one value for each frame of the device.</summary>
/// <remarks>
/// The samples of one frame have the same device time, so the inputs are joined by their time. A frame
/// in which an input has no sample gives no value. The result goes into a ring like a real channel, so
/// the rest of the lab can use it, and to <see cref="SignalLabEngine.MathSampleReady"/>.
/// </remarks>
public sealed class MathTask : LabTask
{
    private const int BlockSize = 512;

    private readonly object _gate = new();
    private readonly MathExpression _expression;
    private readonly Input[] _inputs;
    private readonly double[] _row;
    private long _lastTicks;
    private long _shortestInterval = long.MaxValue;
    private long _computed;
    private long _rejected;
    private DataSample? _latest;

    /// <param name="output">The name of the math channel, on the device of its inputs.</param>
    /// <param name="expression">The formula. The task must be its only user.</param>
    /// <param name="inputs">The signal for each of <see cref="MathExpression.Inputs"/>, in the same order.</param>
    /// <param name="color">The colour of its trace, as a sample has it.</param>
    public MathTask(SignalKey output, MathExpression expression, IReadOnlyList<SignalKey> inputs, string color)
    {
        if (inputs.Count != expression.Inputs.Count) { throw new ArgumentException("One signal for each input.", nameof(inputs)); }
        if (inputs.Any(i => i.DeviceSerial != output.DeviceSerial))
        {
            throw new ArgumentException("All inputs must be on one device: two devices have two clocks.", nameof(inputs));
        }

        Output = output;
        Color = color;
        _expression = expression;
        _inputs = [.. inputs.Zip(expression.Pulses, (key, pulses) => new Input(key, pulses))];
        _row = new double[_inputs.Length];
    }

    public SignalKey Output { get; }

    public string Color { get; }

    /// <summary>How many values the formula gave.</summary>
    public long Computed => Interlocked.Read(ref _computed);

    /// <summary>For how many frames the formula had no valid result.</summary>
    public long Rejected => Interlocked.Read(ref _rejected);

    /// <summary>The newest value, or null.</summary>
    public DataSample? Latest => Volatile.Read(ref _latest);

    /// <summary>Starts with the next sample. The rings can still have samples of the run before this one.</summary>
    internal override void Start(SignalLabEngine engine)
    {
        foreach (var input in _inputs) { input.GoToEnd(engine); }
    }

    /// <summary>Waits for the block that is computed now, so no value comes after this.</summary>
    internal override void Stop()
    {
        lock (_gate) { base.Stop(); }
    }

    protected override void Run(SignalLabEngine engine)
    {
        while (true)
        {
            lock (_gate)
            {
                if (IsStopped || !ComputeBlock(engine)) { return; }
            }
        }
    }

    /// <summary>Gives the values that are still to come. The rest is a frame that did not arrive whole.</summary>
    internal override void EndRun(SignalLabEngine engine)
    {
        Run(engine);
        lock (_gate)
        {
            // Without this, a rest with a late time would hold back a new run whose clock starts at zero.
            foreach (var input in _inputs) { input.GoToEnd(engine); }
            _lastTicks = 0;
            _shortestInterval = long.MaxValue;
        }
    }

    internal override void StartRun()
    {
        Volatile.Write(ref _latest, null);
        Interlocked.Exchange(ref _computed, 0);
        Interlocked.Exchange(ref _rejected, 0);
    }

    // One block for each lock, so Stop() on the UI thread waits for less than a millisecond.
    private bool ComputeBlock(SignalLabEngine engine)
    {
        foreach (var input in _inputs)
        {
            if (!input.Fill(engine)) { return false; }
        }

        var output = engine.RingOf(Output);
        while (true)
        {
            var newest = long.MinValue;
            foreach (var input in _inputs) { newest = Math.Max(newest, input.Ticks); }
            var isWhole = true;
            foreach (var input in _inputs)
            {
                if (!input.SkipBefore(newest)) { return true; }
                isWhole &= input.Ticks == newest;
            }

            if (!isWhole) { continue; }
            for (var i = 0; i < _inputs.Length; i++) { _row[i] = _inputs[i].Value; }
            Emit(engine, output, newest, _expression.Evaluate(_row));

            var blockIsDone = false;
            foreach (var input in _inputs) { blockIsDone |= !input.Advance(); }
            if (blockIsDone) { return true; }
        }
    }

    private void Emit(SignalLabEngine engine, SampleRing output, long ticks, double value)
    {
        if (double.IsNaN(value))
        {
            Interlocked.Increment(ref _rejected);
            return;
        }

        var interval = ticks - _lastTicks;
        if (_lastTicks != 0 && interval > 0) { _shortestInterval = Math.Min(_shortestInterval, interval); }
        var followsGap = _lastTicks != 0 && interval > 3 * _shortestInterval;
        // The next run can have a lower rate. Then only its first interval looks like a gap, not each one.
        if (followsGap) { _shortestInterval = long.MaxValue; }
        var sample = new DataSample
        {
            DeviceSerialNo = Output.DeviceSerial,
            ChannelName = Output.Name,
            Type = ChannelType.Analog,
            Color = Color,
            TimestampTicks = ticks,
            Value = value,
            // The unit of a result is not known: it is volts only for some formulas.
            IsScaled = true,
            FollowsGap = followsGap,
        };
        _lastTicks = ticks;
        output.Append(ticks, value);
        Interlocked.Increment(ref _computed);
        Volatile.Write(ref _latest, sample);
        engine.MathSampleReady?.Invoke(sample);
    }

    /// <summary>One input, read in blocks.</summary>
    private sealed class Input(SignalKey key, PulseLevels? pulses)
    {
        private PulseFrequency? _frequency = NewFrequency(pulses);
        private readonly double[] _values = new double[BlockSize];
        private readonly long[] _ticks = new long[BlockSize];
        private long _position;
        private int _at;
        private int _count;

        public long Ticks => _ticks[_at];

        public double Value => _values[_at];

        public void GoToEnd(SignalLabEngine engine)
        {
            _position = engine.RingOf(key).Written;
            _at = _count = 0;
            _frequency = NewFrequency(pulses);
        }

        public bool Fill(SignalLabEngine engine)
        {
            if (_at < _count) { return true; }
            _count = engine.RingOf(key).ReadFrom(ref _position, _values, _ticks);
            _at = 0;
            for (var i = 0; _frequency is not null && i < _count; i++) { _values[i] = _frequency.Next(_ticks[i], _values[i]); }
            return _count > 0;
        }

        /// <summary>Goes to the first sample that is not before <paramref name="ticks"/>. False when the block has none.</summary>
        public bool SkipBefore(long ticks)
        {
            while (_at < _count && _ticks[_at] < ticks) { _at++; }
            return _at < _count;
        }

        public bool Advance() => ++_at < _count;

        private static PulseFrequency? NewFrequency(PulseLevels? pulses) => pulses is { } levels ? new PulseFrequency(levels) : null;
    }
}
