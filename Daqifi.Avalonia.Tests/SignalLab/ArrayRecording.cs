using Daqifi.SignalLab;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>A recording in memory. Each signal has the same samples.</summary>
internal sealed class ArrayRecording(double[] values, long[]? times = null) : IRecording
{
    public static readonly long T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    private readonly long[] _ticks = times ?? [.. Enumerable.Range(0, values.Length).Select(n => T0 + n * TimeSpan.TicksPerMillisecond)];
    private int _reads;

    /// <summary>How many times a part was read.</summary>
    public int Reads => _reads;

    public Guid? Id { get; init; }

    public RecordingFacts? Facts { get; init; }

    /// <summary>The recording was deleted.</summary>
    public bool IsGone { get; set; }

    /// <summary>What each read fails with.</summary>
    public Exception? Failure { get; set; }

    public RecordedSamples? Read(SignalKey signal, long fromTicks, long toTicks, int most, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _reads);
        if (Failure is not null) { throw Failure; }
        if (IsGone) { return null; }
        var at = Enumerable.Range(0, values.Length).Where(n => _ticks[n] >= fromTicks && _ticks[n] <= toTicks).ToArray();
        var isCut = at.Length > most;
        if (isCut) { at = at[..most]; }
        return new RecordedSamples([.. at.Select(n => values[n])], [.. at.Select(n => _ticks[n])], isCut);
    }

    /// <summary>In small blocks, so an edge is often between two of them.</summary>
    public bool ReadAll(SignalKey signal, long fromTicks, long toTicks, Action<RecordedSamples> take, CancellationToken cancellationToken)
    {
        if (Read(signal, fromTicks, toTicks, int.MaxValue, cancellationToken) is not { } all) { return false; }
        for (var from = 0; from < all.Values.Length; from += 7)
        {
            var to = Math.Min(from + 7, all.Values.Length);
            take(new RecordedSamples(all.Values[from..to], all.Ticks[from..to], to < all.Values.Length));
        }

        return true;
    }
}
