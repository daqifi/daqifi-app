using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>What all the samples of one signal in a part of a recording are, however many there are.</summary>
/// <param name="Count">The samples that are a number.</param>
/// <param name="FirstTicks">The time of the first sample.</param>
public readonly record struct RecordedStatistics(long Count, double Minimum, double Maximum, long FirstTicks, long LastTicks)
{
    /// <summary>The mean, the RMS and the rest of all the samples of a part, and its two ends. Null when the recording is not there any more.</summary>
    public static ExactPart? Between(IRecording recording, SignalKey signal, long fromTicks, long toTicks, CancellationToken cancellationToken)
    {
        var part = new ExactPart(default, double.NaN, double.NaN);
        var isThere = recording.ReadAll(signal, fromTicks, toTicks, block => part = new ExactPart(
            part.All.With(SampleStatistics.Of(block.Values)), part.All.Count == 0 ? block.Values[0] : part.First, block.Values[^1]), cancellationToken);
        return isThere ? part : null;
    }

    /// <summary>Null when the recording is not there any more.</summary>
    /// <param name="also">Gets each block too, so that one read is enough for both.</param>
    public static RecordedStatistics? Read(
        IRecording recording, SignalKey signal, long fromTicks, long toTicks, CancellationToken cancellationToken, Action<RecordedSamples>? also = null)
    {
        var result = new RecordedStatistics(0, double.PositiveInfinity, double.NegativeInfinity, 0, 0);
        var isThere = recording.ReadAll(signal, fromTicks, toTicks, Add, cancellationToken);
        return isThere ? result : null;

        void Add(RecordedSamples block)
        {
            var (lowest, highest) = (result.Minimum, result.Maximum);
            foreach (var value in block.Values)
            {
                lowest = Math.Min(lowest, value);
                highest = Math.Max(highest, value);
            }

            result = new RecordedStatistics(
                result.Count + block.Values.Length, lowest, highest, result.Count == 0 ? block.Ticks[0] : result.FirstTicks, block.Ticks[^1]);
            also?.Invoke(block);
        }
    }
}
