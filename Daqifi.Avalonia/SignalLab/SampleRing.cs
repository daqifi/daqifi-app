using System.Numerics;

namespace Daqifi.SignalLab;

/// <summary>
/// The newest samples of one signal, each with its time. The device thread writes one sample at a time,
/// and the lab's worker thread copies them out.
/// </summary>
/// <remarks>
/// The lock is held for one write, or for the copy of one block. The UI thread never takes it, so the
/// device thread never waits for the UI thread (issue #595).
/// </remarks>
public sealed class SampleRing
{
    private readonly object _gate = new();
    private double[] _values;
    private long[] _ticks;
    private long _written;
    private long _first;
    private int _run;

    public SampleRing(int capacity)
    {
        var size = (int)BitOperations.RoundUpToPowerOf2((uint)capacity);
        _values = new double[size];
        _ticks = new long[size];
    }

    /// <summary>How many samples were written since the start.</summary>
    public long Written => Volatile.Read(ref _written);

    /// <summary>The number of the oldest sample that can be read. The ones before it are lost, or are of the run before.</summary>
    public long First => Volatile.Read(ref _first);

    /// <summary>Changes with each <see cref="StartRun"/>.</summary>
    public int Run => Volatile.Read(ref _run);

    /// <summary>
    /// The stream starts again: nobody reads the samples from before this any more. Their numbers stay, so a
    /// reader keeps its position.
    /// </summary>
    public void StartRun()
    {
        lock (_gate)
        {
            Volatile.Write(ref _first, _written);
            Volatile.Write(ref _run, _run + 1);
        }
    }

    public void Append(long ticks, double value)
    {
        lock (_gate)
        {
            var at = (int)(_written & (_values.Length - 1));
            _values[at] = value;
            _ticks[at] = ticks;
            Volatile.Write(ref _written, _written + 1);
            if (_written - _first > _values.Length) { Volatile.Write(ref _first, _written - _values.Length); }
        }
    }

    /// <summary>Makes room for more samples and keeps those that are here. Not for the device thread: it uses memory.</summary>
    public void EnsureCapacity(int capacity)
    {
        var size = (int)BitOperations.RoundUpToPowerOf2((uint)capacity);
        if (size <= _values.Length) { return; }
        var values = new double[size];
        var ticks = new long[size];
        lock (_gate)
        {
            for (var n = _first; n < _written; n++)
            {
                values[(int)(n & (size - 1))] = _values[(int)(n & (_values.Length - 1))];
                ticks[(int)(n & (size - 1))] = _ticks[(int)(n & (_ticks.Length - 1))];
            }

            _values = values;
            _ticks = ticks;
        }
    }

    /// <summary>Copies the newest samples, the oldest of them first. Returns how many there were.</summary>
    public int CopyNewest(Span<double> values, Span<long> ticks)
    {
        lock (_gate)
        {
            var count = (int)Math.Min(_written - _first, values.Length);
            Copy(_written - count, count, values, ticks);
            return count;
        }
    }

    /// <summary>
    /// Copies the samples from number <paramref name="position"/> on, and moves it past them. If the ring
    /// has lost some of them already, it goes on with the oldest that is left.
    /// </summary>
    public int ReadFrom(ref long position, Span<double> values, Span<long> ticks)
    {
        lock (_gate)
        {
            // Not past the newest one: a reader can have the position of a ring that the engine has forgotten.
            position = Math.Clamp(position, _first, _written);
            var count = (int)Math.Min(_written - position, values.Length);
            Copy(position, count, values, ticks);
            position += count;
            return count;
        }
    }

    private void Copy(long from, int count, Span<double> values, Span<long> ticks)
    {
        var start = (int)(from & (_values.Length - 1));
        var beforeWrap = Math.Min(count, _values.Length - start);
        _values.AsSpan(start, beforeWrap).CopyTo(values);
        _values.AsSpan(0, count - beforeWrap).CopyTo(values[beforeWrap..]);
        _ticks.AsSpan(start, beforeWrap).CopyTo(ticks);
        _ticks.AsSpan(0, count - beforeWrap).CopyTo(ticks[beforeWrap..]);
    }
}
