using System.Globalization;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

public enum TestVerdict
{
    Pass,
    Fail,

    /// <summary>Not all of it could be checked, and what was checked did not fail. That is no pass.</summary>
    Incomplete,
}

/// <summary>What a report says of the recording, apart from its samples.</summary>
/// <param name="IsComplete">False for an import that stopped in the middle.</param>
/// <param name="Missing">The samples that the app knows are missing, as a text, or an empty one.</param>
public sealed record RecordingFacts(string Name, DateTime Start, bool IsComplete, string Missing);

/// <summary>What the samples of one channel say about its limit.</summary>
/// <param name="Signal">The channel of the recording, or null when there is none for the limit.</param>
/// <param name="Problem">Why it could not be checked, or an empty text.</param>
/// <param name="First">The first time that the signal was past one of its two limits.</param>
/// <param name="Times">How many times it was past one of them.</param>
/// <param name="PastTicks">For how long, all the times together.</param>
/// <param name="Gaps">The places where samples are missing.</param>
public sealed record ChannelResult(
    ChannelLimit Limit, SignalKey? Signal, TestVerdict Verdict, string Problem, RecordedStatistics Samples,
    LimitEvent? First = null, int Times = 0, long PastTicks = 0, int Gaps = 0, long GapTicks = 0);

/// <summary>Whether a recording passes a test. It is always about the whole recording, not about the part that the plot shows.</summary>
public sealed record RecordedTest(LimitSet Test, RecordingFacts? Facts, IReadOnlyList<ChannelResult> Channels)
{
    /// <summary>
    /// One channel past its limit fails the test. It passes only when each channel was checked and the recording is complete.
    /// </summary>
    public TestVerdict Verdict =>
        Channels.Any(c => c.Verdict == TestVerdict.Fail) ? TestVerdict.Fail
        : Channels.Count == 0 || Channels.Any(c => c.Verdict != TestVerdict.Pass) || Facts is { IsComplete: false } ? TestVerdict.Incomplete
        : TestVerdict.Pass;

    /// <summary>Checks each sample of each channel that has a limit. Null when the recording is not there any more.</summary>
    /// <param name="signals">The analog channels of the recording.</param>
    public static RecordedTest? Run(IRecording recording, IReadOnlyList<(SignalKey Key, string Unit)> signals, LimitSet test, CancellationToken cancellationToken)
    {
        var channels = new List<ChannelResult>();
        foreach (var limit in test.Limits)
        {
            var (signal, problem) = Find(signals, limit);
            if (problem.Length == 0) { problem = ProblemOf(limit); }
            if (signal is not { } key || problem.Length > 0)
            {
                channels.Add(new ChannelResult(limit, signal, TestVerdict.Incomplete, problem, default));
                continue;
            }

            if (Check(recording, key, limit, cancellationToken) is not { } result) { return null; }
            channels.Add(result);
        }

        return new RecordedTest(test, recording.Facts, channels);
    }

    /// <summary>
    /// The channel that the limit is for: the one of its device, or the one with that name when the recording is of another device.
    /// So one test serves each board that a user tests with.
    /// </summary>
    private static (SignalKey? Signal, string Problem) Find(IReadOnlyList<(SignalKey Key, string Unit)> signals, ChannelLimit limit)
    {
        var named = signals.Where(s => s.Key.Name == limit.Channel).ToArray();
        if (named.FirstOrDefault(s => s.Key.DeviceSerial == limit.DeviceSerial) is { Key.Name: not null } own) { named = [own]; }
        return named switch
        {
            [] => (null, "This channel is not in the recording."),
            [var one] when one.Unit != limit.Unit => (one.Key, $"The limit is in {NameOf(limit.Unit)}, and the recording is in {NameOf(one.Unit)}."),
            [var one] => (one.Key, string.Empty),
            _ => (null, "More than one device has a channel with this name."),
        };

        static string NameOf(string unit) => unit.Length == 0 ? "scaled values with no unit" : unit;
    }

    private static string ProblemOf(ChannelLimit limit) => limit switch
    {
        { Low: null, High: null } => "Give a lowest or a highest value.",
        { Low: { } low, High: { } high } when low > high => "The lowest value is above the highest one.",
        _ => string.Empty,
    };

    private static ChannelResult? Check(IRecording recording, SignalKey signal, ChannelLimit limit, CancellationToken cancellationToken)
    {
        LimitSearch?[] searches =
        [
            limit.Low is { } low ? new LimitSearch(AlarmKind.Below, low, 0, mostEvents: 1) : null,
            limit.High is { } high ? new LimitSearch(AlarmKind.Above, high, 0, mostEvents: 1) : null,
        ];
        var (gaps, gapTicks, last) = (0, 0L, 0L);
        var reader = new RunReader((_, tick, isStart) =>
        {
            if (isStart) { (gaps, gapTicks) = (gaps + 1, gapTicks + Math.Max(0, tick - last)); }
            last = tick;
        });
        if (RecordedStatistics.Read(recording, signal, 0, DateTime.MaxValue.Ticks, cancellationToken, Feed) is not { } samples) { return null; }
        reader.End();
        foreach (var search in searches) { search?.End(); }
        if (samples.Count == 0) { return new ChannelResult(limit, signal, TestVerdict.Incomplete, "This channel has no samples.", default); }
        var past = searches.OfType<LimitSearch>().Where(s => s.Count > 0).ToArray();
        return new ChannelResult(
            limit, signal, past.Length > 0 ? TestVerdict.Fail : TestVerdict.Pass, string.Empty, samples,
            past.Select(s => s.Events[0]).MinBy(e => e.FromTicks), past.Sum(s => s.Count), past.Sum(s => s.TotalTicks), gaps, gapTicks);

        void Feed(RecordedSamples block)
        {
            foreach (var search in searches) { search?.Feed(block.Values, block.Ticks); }
            reader.Feed(block.Values, block.Ticks);
        }
    }

    /// <summary>
    /// A value with six digits, or with all of them when six would hide on which side of a limit it is:
    /// 5.0000001 V is past 5 V, and a report that shows "5 V" beside FAIL would look wrong.
    /// </summary>
    public static string TextOf(double value, ChannelLimit limit)
    {
        var text = Short(value);
        var isHidden = new[] { limit.Low, limit.High }.Any(l => l is { } level && level != value && Short(level) == text);
        return WithUnit(isHidden ? value.ToString("R", CultureInfo.CurrentCulture) : text, limit.Unit);
    }

    /// <summary>A limit as the user wrote it, or a dash when there is none.</summary>
    public static string TextOf(double? level, string unit) => level is { } value ? WithUnit(value.ToString("R", CultureInfo.CurrentCulture), unit) : "–";

    private static string Short(double value) => value.ToString("G6", CultureInfo.CurrentCulture);

    private static string WithUnit(string number, string unit) => unit.Length == 0 ? number : $"{number} {unit}";
}
