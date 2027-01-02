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
/// <param name="TestEndedEarly">Why the test that made the recording ended before its time, or an empty text.</param>
public sealed record RecordingFacts(string Name, DateTime Start, bool IsComplete, string Missing, string TestEndedEarly = "")
{
    /// <summary>A part of what was to be recorded is no pass, however good it is.</summary>
    public bool IsWhole => IsComplete && TestEndedEarly.Length == 0;
}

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
        : Channels.Count == 0 || Channels.Any(c => c.Verdict != TestVerdict.Pass) || Facts is { IsWhole: false } ? TestVerdict.Incomplete
        : TestVerdict.Pass;

    /// <summary>Checks each sample of each channel that has a limit. Null when the recording is not there any more.</summary>
    /// <param name="signals">The analog channels of the recording.</param>
    public static RecordedTest? Run(IRecording recording, IReadOnlyList<(SignalKey Key, string Unit)> signals, LimitSet test, CancellationToken cancellationToken)
    {
        var channels = new List<ChannelResult>();
        var devices = DevicesOf(signals, test.Limits);
        foreach (var limit in test.Limits)
        {
            var (signal, problem) = Find(signals, limit, devices[limit.DeviceSerial]);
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
    /// The device of the recording for each device of the test. A device that is in both is itself. When one device of the test is
    /// left, another one of the recording can stand in for it, so one test serves each board that a user tests with. Two devices
    /// that are left get none: nobody can tell which is which, and one must not stand in for both.
    /// </summary>
    private static Dictionary<string, (string? Serial, string Problem)> DevicesOf(
        IReadOnlyList<(SignalKey Key, string Unit)> signals, IReadOnlyList<ChannelLimit> limits)
    {
        var recorded = signals.Select(s => s.Key.DeviceSerial).ToHashSet();
        var tested = limits.Select(l => l.DeviceSerial).ToHashSet();
        var devices = tested.Where(recorded.Contains).ToDictionary(d => d, d => ((string?)d, string.Empty));
        string[] left = [.. tested.Except(recorded)];
        var channels = limits.Where(l => left.Contains(l.DeviceSerial)).Select(l => l.Channel).ToHashSet();
        string[] others = [.. signals.Where(s => !tested.Contains(s.Key.DeviceSerial) && channels.Contains(s.Key.Name)).Select(s => s.Key.DeviceSerial).Distinct()];
        foreach (var device in left)
        {
            devices[device] = others switch
            {
                [] => (null, tested.Count > 1 ? "This board is not in the recording." : "This channel is not in the recording."),
                [var other] when left.Length == 1 => (other, string.Empty),
                _ when left.Length == 1 => (null, "More than one device has a channel with this name."),
                _ => (null, "The recording is of other boards, and nobody can tell which of them this limit is for."),
            };
        }

        return devices;
    }

    private static (SignalKey? Signal, string Problem) Find(
        IReadOnlyList<(SignalKey Key, string Unit)> signals, ChannelLimit limit, (string? Serial, string Problem) device)
    {
        if (device.Serial is not { } serial) { return (null, device.Problem); }
        var found = signals.Where(s => s.Key == new SignalKey(serial, limit.Channel)).ToArray();
        return found switch
        {
            [] => (null, "This channel is not in the recording."),
            [var one, ..] when one.Unit != limit.Unit => (one.Key, $"The limit is in {NameOf(limit.Unit)}, and the recording is in {NameOf(one.Unit)}."),
            [var one, ..] => (one.Key, string.Empty),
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
