namespace Daqifi.SignalLab.Analysis;

/// <summary>One frame of a part without a gap.</summary>
/// <param name="values">The samples. They are there only during the call.</param>
/// <param name="middleTicks">The time of the sample in the middle.</param>
/// <param name="rest">
/// 0 for a frame at its usual place. The last frame of a part ends with the last sample: then how many of its samples are in no frame
/// before it.
/// </param>
public delegate void FrameTaker(ReadOnlySpan<double> values, long middleTicks, int rest);

/// <summary>
/// Cuts the samples of a part into frames that overlap. The samples come in blocks of any size, and each sample is in a frame.
/// </summary>
/// <param name="length">The samples in a frame. A part with fewer has no frame.</param>
/// <param name="hop">From the start of a frame to the start of the next one.</param>
public sealed class FrameCutter(int length, int hop, FrameTaker take)
{
    private readonly double[] _values = new double[2 * length];
    private readonly long[] _ticks = new long[2 * length];
    private int _count;

    // Where the next frame starts, and where the last one ended. Both can be after the samples that are there.
    private int _next;
    private int _end;

    public void Feed(ReadOnlySpan<double> values, ReadOnlySpan<long> ticks)
    {
        while (!values.IsEmpty)
        {
            if (_count == _values.Length) { MakeRoom(); }
            var size = Math.Min(values.Length, _values.Length - _count);
            values[..size].CopyTo(_values.AsSpan(_count));
            ticks[..size].CopyTo(_ticks.AsSpan(_count));
            _count += size;
            values = values[size..];
            ticks = ticks[size..];
            for (; _next + length <= _count; _next += hop) { Take(_next, rest: 0); }
        }
    }

    /// <summary>The part has no more samples. The next ones are of another part.</summary>
    public void EndPart()
    {
        if (_count >= length && _count > _end) { Take(_count - length, _count - _end); }
        _count = _next = _end = 0;
    }

    private void Take(int start, int rest)
    {
        _end = start + length;
        take(_values.AsSpan(start, length), _ticks[start + length / 2], rest);
    }

    /// <summary>Keeps the last <c>length</c> samples: the next frame, or the last one of the part, needs no older one.</summary>
    private void MakeRoom()
    {
        var gone = _count - length;
        _values.AsSpan(gone).CopyTo(_values);
        _ticks.AsSpan(gone).CopyTo(_ticks);
        _count = length;
        _next -= gone;
        _end -= gone;
    }
}
