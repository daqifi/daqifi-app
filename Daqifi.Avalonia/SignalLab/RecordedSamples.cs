using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.SignalLab;

/// <summary>The samples of one signal in a part of a recording, in the order of their time.</summary>
/// <param name="IsCut">There are more, after these.</param>
public sealed record RecordedSamples(double[] Values, long[] Ticks, bool IsCut);

/// <summary>A recording that the lab can read.</summary>
public interface IRecording
{
    /// <summary>What makes the recording different from all others, or null when it has nothing.</summary>
    Guid? Id { get; }

    /// <summary>What a report says of the recording, or null when nothing is known.</summary>
    RecordingFacts? Facts => null;

    /// <summary>
    /// Reads at most <paramref name="most"/> samples from <paramref name="fromTicks"/> to <paramref name="toTicks"/>.
    /// Not on the UI thread. Null when the recording is not there any more.
    /// </summary>
    RecordedSamples? Read(SignalKey signal, long fromTicks, long toTicks, int most, CancellationToken cancellationToken);

    /// <summary>
    /// Reads all the samples of the part, in blocks, so a recording of hours needs no more memory than one of
    /// minutes. A block has at least one sample. Not on the UI thread. False when the recording is not there any more.
    /// </summary>
    bool ReadAll(SignalKey signal, long fromTicks, long toTicks, Action<RecordedSamples> take, CancellationToken cancellationToken);
}

/// <summary>A recording in the database of the app.</summary>
public sealed class DatabaseRecording(LoggingSession session, IDbContextFactory<LoggingContext> contexts) : IRecording
{
    internal const int BlockSize = 1 << 16;

    public Guid? Id => session.RecordingId;

    public RecordingFacts Facts => new(
        session.Name, session.SessionStart, session.Status == SessionStatus.Complete,
        session.HasGaps ? LoggingSession.DescribeGaps(session.GapCount!.Value, session.MissingSeconds)
            : session.IsPartialImport ? "the import could not use some data of the original file" : string.Empty,
        session.TestEndedEarly ?? string.Empty);

    /// <inheritdoc />
    public RecordedSamples? Read(SignalKey signal, long fromTicks, long toTicks, int most, CancellationToken cancellationToken)
    {
        var values = new List<double>();
        var ticks = new List<long>();
        // One more than the caller wants tells whether there are more.
        var isThere = ReadPages(signal, fromTicks, toTicks, Math.Min(most, BlockSize - 1) + 1, page =>
        {
            values.AddRange(page.Values);
            ticks.AddRange(page.Ticks);
            return values.Count <= most;
        }, cancellationToken);
        if (!isThere) { return null; }
        var count = Math.Min(most, values.Count);
        return new RecordedSamples([.. values[..count]], [.. ticks[..count]], IsCut: values.Count > most);
    }

    /// <inheritdoc />
    public bool ReadAll(SignalKey signal, long fromTicks, long toTicks, Action<RecordedSamples> take, CancellationToken cancellationToken) =>
        ReadPages(signal, fromTicks, toTicks, BlockSize, page =>
        {
            if (page.Values.Length > 0) { take(page); }
            return true;
        }, cancellationToken);

    /// <summary>
    /// Gives the samples of the part to <paramref name="take"/> in pages, until it gives false. The first page has at most
    /// <paramref name="first"/> samples. The next ones are large: a small read can start at a long gap, and each page costs a query.
    /// A reading that is not a finite number is a gap: there is no value to count, so it is in no page. False when the
    /// recording is not there.
    /// </summary>
    private bool ReadPages(
        SignalKey signal, long fromTicks, long toTicks, int first, Func<RecordedSamples, bool> take, CancellationToken cancellationToken)
    {
        var reader = new ChannelRangeReader(contexts);
        // The next page starts at the time of the last sample, because more samples can have that time. It leaves out the ones that it had.
        var (size, known) = (first, 0);
        while (true)
        {
            if (reader.Read(session, signal.DeviceSerial, signal.Name, fromTicks, toTicks, size + known, cancellationToken) is not { } page) { return false; }
            if (!take(Finite(page, known)) || !page.IsCut) { return true; }
            fromTicks = page.Ticks[^1];
            known = page.Ticks.Length - Array.IndexOf(page.Ticks, fromTicks);
            size = BlockSize;
        }
    }

    private static RecordedSamples Finite(ChannelSamples page, int from)
    {
        var (values, ticks) = (page.Values, page.Ticks);
        if (from == 0 && values.All(double.IsFinite)) { return new RecordedSamples(values, ticks, page.IsCut); }
        int[] places = [.. Enumerable.Range(from, values.Length - from).Where(i => double.IsFinite(values[i]))];
        return new RecordedSamples([.. places.Select(i => values[i])], [.. places.Select(i => ticks[i])], page.IsCut);
    }
}
