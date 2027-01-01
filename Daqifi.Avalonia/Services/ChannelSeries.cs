namespace Daqifi.Avalonia.Services;

/// <summary>
/// A fixed-capacity rolling buffer of the latest samples for one channel, each with the time it was
/// plotted, safe to append from the Core receive thread and snapshot from the UI render timer.
/// </summary>
public sealed class ChannelSeries
{
    /// <summary>
    /// How many samples one <see cref="Block"/> sums up. The blocks start at sample 0, 16, 32, ...
    /// counted from the first sample this series took.
    /// </summary>
    public const int BlockSize = 16;

    /// <summary>
    /// A summary of the samples in one block of <see cref="BlockSize"/> (fewer in the newest block,
    /// which is still filling), kept as each sample is added. The live plot reads a block summary
    /// instead of its samples, so a redraw does not go through all 240,000 samples of 16 channels
    /// at 1 kHz (#1016).
    /// </summary>
    /// <remarks>
    /// <see cref="Min"/> and <see cref="Max"/> are of the finite samples only (positive and negative
    /// infinity when there is none), and <see cref="MinAt"/> and <see cref="MaxAt"/> are where in the
    /// block they first occur. <see cref="MaxStep"/> is the longest time from one sample to the next,
    /// including from the sample before the block to the block's first sample.
    /// <see cref="HasBackwardStep"/> is true when one of those steps goes back in time: a frame
    /// that arrived out of order can carry an older timestamp (#1029 review).
    /// </remarks>
    public struct Block
    {
        public double Min;
        public double Max;
        public int MinAt;
        public int MaxAt;
        public double MaxStep;
        public bool HasNonFinite;
        public bool HasBackwardStep;
        /// <summary>
        /// Bit k is set when sample k of the block is a scaled value, so the live plot's cursor gives
        /// each sample its own unit (#1230).
        /// </summary>
        public ushort ScaledMask;
        /// <summary>Two bits for each sample: its <see cref="ChannelSeries.ScaledDecimals"/> - 3.</summary>
        internal uint DecimalsCode;
    }

    private readonly double[] _buffer;
    private readonly double[] _times;
    private readonly Block[] _blocks;
    private readonly object _gate = new();
    private int _count;
    private int _head;
    // Every sample this series has taken, and the time of the last one.
    private long _taken;
    private double _lastTime;

    // The shared axis describes the run so far. The legend describes just the latest value.
    internal readonly record struct Units(bool HasScaledData, bool LatestIsScaled);
    private Units _units;

    public ChannelSeries(string name, uint colorArgb, int capacity, bool isDigital = false)
    {
        Name = name;
        IsDigital = isDigital;
        ColorArgb = ChannelColorArgb = colorArgb;
        _buffer = new double[capacity];
        _times = new double[capacity];
        _blocks = new Block[BlockCapacity];
    }

    /// <summary>The name in the legend. It changes on the UI thread, when the user renames the channel.</summary>
    public string Name { get; internal set; }
    /// <summary>A digital input: its values are 0 and 1, and the live plot gives it a lane (#1313).</summary>
    public bool IsDigital { get; }
    /// <summary>0xAARRGGBB. It changes on the UI thread, when the user gives the channel another colour.</summary>
    public uint ColorArgb { get; internal set; }
    /// <summary>The colour that the channel had when <see cref="ColorArgb"/> was made from it.</summary>
    internal uint ChannelColorArgb { get; set; }
    /// <summary>
    /// The decimals, 3 to 6, of the scaled samples that <see cref="Append"/> takes from now on
    /// (<c>DataSample.ScaledDecimals</c>). Set on the thread that appends.
    /// </summary>
    internal int ScaledDecimals { get; set; }
    /// <summary>The unit of the last scaled sample, or null. A volatile write on the thread that appends.</summary>
    internal string? ScaledUnit { get => Volatile.Read(ref _scaledUnit); set => Volatile.Write(ref _scaledUnit, value); }
    private string? _scaledUnit;
    public double Latest { get; private set; }
    /// <summary>Largest number of samples this series can hold — the size a
    /// <see cref="CopyTo"/> destination needs to be to take all of them.</summary>
    public int Capacity => _buffer.Length;

    /// <summary>
    /// Largest number of blocks the buffered samples can touch — the size a
    /// <see cref="CopyTo(double[], double[], Block[], out int)"/> block destination needs to be.
    /// </summary>
    public int BlockCapacity => _buffer.Length / BlockSize + 2;

    /// <summary>
    /// Adds <paramref name="value"/>, plotted at <paramref name="seconds"/> after the stream started.
    /// </summary>
    /// <remarks>
    /// The time is the sample's device time, so the live plot can show a time axis (#796) and can
    /// tell a real pause in the data from WiFi delivering the samples in bursts (#799).
    /// </remarks>
    public void Append(double value, double seconds, bool isScaled = false)
    {
        lock (_gate)
        {
            _buffer[_head] = value;
            _times[_head] = seconds;
            _head = (_head + 1) % _buffer.Length;
            if (_count < _buffer.Length) { _count++; }
            Latest = value;
            _units = new Units(_units.HasScaledData || isScaled, isScaled);

            ref var block = ref _blocks[(int)(_taken / BlockSize % _blocks.Length)];
            var at = (int)(_taken % BlockSize);
            var step = _taken > 0 ? seconds - _lastTime : 0;
            if (at == 0)
            {
                block = new Block
                {
                    Min = double.PositiveInfinity, Max = double.NegativeInfinity, MinAt = -1, MaxAt = -1,
                    MaxStep = step,
                };
            }
            else if (!(step <= block.MaxStep))
            {
                block.MaxStep = step;
            }
            if (step < 0) { block.HasBackwardStep = true; }
            if (isScaled)
            {
                block.ScaledMask |= (ushort)(1 << at);
                block.DecimalsCode |= (uint)(Math.Clamp(ScaledDecimals, 3, 6) - 3) << (2 * at);
            }
            if (!double.IsFinite(value))
            {
                block.HasNonFinite = true;
            }
            else
            {
                if (value < block.Min) { block.Min = value; block.MinAt = at; }
                if (value > block.Max) { block.Max = value; block.MaxAt = at; }
            }
            _taken++;
            _lastTime = seconds;
        }
    }

    /// <summary>
    /// Copies the buffered samples oldest→newest into <paramref name="destination"/>, and their times
    /// into <paramref name="times"/>, and returns how many were written. If a destination is shorter
    /// than <see cref="Capacity"/> only the newest samples that fit in both are copied.
    /// </summary>
    /// <remarks>
    /// The caller owns the destinations and is meant to reuse them. This used to return a fresh
    /// <c>double[]</c>, and with the plot calling it once per channel per redraw that made the
    /// live plot the app's largest allocator (#122). The two block copies also replace a
    /// modulo-per-element loop: the ring wraps at most once, so where it wraps is arithmetic
    /// done once rather than a division per sample.
    /// </remarks>
    public int CopyTo(double[] destination, double[] times)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(times);
        lock (_gate)
        {
            var count = Math.Min(_count, Math.Min(destination.Length, times.Length));
            var start = (_head - count + _buffer.Length) % _buffer.Length;
            var beforeWrap = Math.Min(count, _buffer.Length - start);
            Array.Copy(_buffer, start, destination, 0, beforeWrap);
            Array.Copy(_buffer, 0, destination, beforeWrap, count - beforeWrap);
            Array.Copy(_times, start, times, 0, beforeWrap);
            Array.Copy(_times, 0, times, beforeWrap, count - beforeWrap);
            return count;
        }
    }

    /// <summary>
    /// Copies the buffered samples and their times, as <see cref="CopyTo(double[], double[])"/>
    /// does, and the summary of each block they touch into <paramref name="blocks"/>, oldest first.
    /// </summary>
    /// <param name="firstBlockStart">Where the first block starts in <paramref name="destination"/>:
    /// 0, or less than 0 when the oldest samples of that block have left the buffer. Block k holds
    /// the samples from firstBlockStart + k x <see cref="BlockSize"/>.</param>
    /// <returns>How many samples were written.</returns>
    public int CopyTo(double[] destination, double[] times, Block[] blocks, out int firstBlockStart) =>
        CopyForPlot(destination, times, blocks, out firstBlockStart, out _);

    // Sample values and their unit flags must come from the same snapshot. A preview can
    // switch scaling between the render thread copying the trace and drawing its legend.
    internal int CopyForPlot(double[] destination, double[] times, Block[] blocks, out int firstBlockStart, out Units units)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        if (blocks.Length < BlockCapacity)
        {
            throw new ArgumentException($"Needs room for {BlockCapacity} blocks.", nameof(blocks));
        }
        lock (_gate)
        {
            units = _units;
            var count = CopyTo(destination, times);
            var first = _taken - count;
            firstBlockStart = -(int)(first % BlockSize);
            var block = first / BlockSize;
            for (var k = 0; firstBlockStart + k * BlockSize < count; k++, block++)
            {
                blocks[k] = _blocks[(int)(block % _blocks.Length)];
            }
            return count;
        }
    }
}
