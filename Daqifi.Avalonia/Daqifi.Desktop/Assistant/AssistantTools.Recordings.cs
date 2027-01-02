using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Assistant;

// The recordings in the database. These tools read all the samples on the pool, and change none.
internal sealed partial class AssistantTools
{
    private const string Gone = "This recording is not in the app any more. Call list_recordings.";

    private sealed record RecordedSignal(string Id, SignalKey Key, string Board, ChannelType Type, string? Unit);

    private sealed record OpenedRecording(LoggingSession Session, DatabaseRecording Samples, IReadOnlyList<RecordedSignal> Signals, long Origin)
    {
        public RecordedSignal Find(string id) => AssistantTools.Find(id, Signals, s => s.Id, "channel in the recording");

        public double Seconds(long ticks) => Math.Round((ticks - Origin) / (double)TimeSpan.TicksPerSecond, 6);

        /// <summary>The times of a part. The end of the recording is open.</summary>
        public (long From, long To) Part(double? from, double? to)
        {
            if (from is { } start && to is { } end && !(end > start)) { throw new AssistantRefusal("toSeconds must be more than fromSeconds."); }
            return (At(from) ?? 0, At(to) ?? DateTime.MaxValue.Ticks);
        }

        private long? At(double? seconds) => seconds is { } value
            ? Origin + (long)(Math.Clamp(value, 0, TimeSpan.FromDays(3650).TotalSeconds) * TimeSpan.TicksPerSecond)
            : null;
    }

    private static IDbContextFactory<LoggingContext> Contexts =>
        App.ServiceProvider?.GetService<IDbContextFactory<LoggingContext>>() ?? throw new AssistantRefusal("The app is still starting. Try again in a second.");

    private LoggingSession SessionOf(int recordingId) =>
        shell.LoggedData.LoggingSessions.FirstOrDefault(s => s.ID == recordingId) is { } session ? session
        : LoggingManager.Instance is { IsRecording: true, Session: { } running } && running.ID == recordingId
            ? throw new AssistantRefusal("This recording still runs. It can be read after it stops.")
            : throw new AssistantRefusal($"There is no recording {recordingId}. Call list_recordings.");

    private async Task<OpenedRecording> OpenAsync(int recordingId, CancellationToken cancellationToken)
    {
        var session = await OnUi(() => SessionOf(recordingId)).ConfigureAwait(false);
        return await Task.Run(() => Open(session), cancellationToken).ConfigureAwait(false);
    }

    private static OpenedRecording Open(LoggingSession session)
    {
        var repository = new SessionDataRepository(Contexts, AppLogger.Instance);
        var initial = repository.LoadInitialSession(session.ID, drawsPartialBatch: false);
        if (!repository.IsStillStored(session)) { throw new AssistantRefusal(Gone); }
        if (initial.IsEmpty || initial.FirstTime is not { } first) { throw new AssistantRefusal("This recording has no samples."); }
        var recorded = repository.LoadRecordedChannels(session.ID);
        var boards = DeviceLabels.ForSession(initial.Channels.Select(c => ((string?)c.DeviceName, c.DeviceSerialNo)), repository.LoadSessionDeviceLabels(session.ID));
        var analogUnit = session.AnalogValuesAreRawCounts ? DatabaseLogger.RAW_COUNTS_STATS_UNIT : null;
        var ids = IdsOf([.. initial.Channels.Select(c => (boards[c.DeviceSerialNo].Text, c.ChannelName, (string?)null))]);
        return new OpenedRecording(session, new DatabaseRecording(session, Contexts),
            [.. initial.Channels.Zip(ids, (c, id) => new RecordedSignal(
                id, new SignalKey(c.DeviceSerialNo, c.ChannelName), boards[c.DeviceSerialNo].Text, c.Type, c.RecordedUnit(recorded, analogUnit)))],
            first.Ticks);
    }

    internal static RecordingInfo Describe(LoggingSession session)
    {
        var missing = string.Join(" ", new[]
        {
            session.HasGaps ? LoggingSession.DescribeGaps(session.GapCount!.Value, session.MissingSeconds) : null,
            session.ImportNote,
            session.TestEndedEarly is { Length: > 0 } early ? $"The test ended early. {early}" : null,
        }.OfType<string>());
        return new()
        {
            RecordingId = session.ID,
            Name = session.Name,
            StartedAt = DateTime.SpecifyKind(session.SessionStart, DateTimeKind.Unspecified),
            DurationSeconds = session.Duration is { } duration ? Math.Round(duration.TotalSeconds, 3) : null,
            Samples = session.SampleCount,
            IsComplete = session.Status == SessionStatus.Complete && missing.Length == 0,
            Missing = missing.Length > 0 ? missing : null,
        };
    }

    public Task<object> ListRecordingsAsync(ListRecordingsArgs args) => OnUi<object>(() =>
    {
        var found = shell.LoggedData.LoggingSessions
            .Where(s => string.IsNullOrWhiteSpace(args.Search) || s.Name.Contains(args.Search.Trim(), StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(s => s.SessionStart).ToList();
        return new RecordingList([.. found.Take(Math.Clamp(args.Most, 1, 200)).Select(Describe)], found.Count);
    });

    public async Task<object> GetRecordingAsync(RecordingArgs args, CancellationToken cancellationToken)
    {
        var opened = await OpenAsync(args.RecordingId, cancellationToken).ConfigureAwait(false);
        return new RecordingDetails(
            Describe(opened.Session),
            [.. opened.Signals.Select(s => new RecordedChannelInfo(s.Id, s.Board, s.Unit))],
            [.. SessionMarks.Read(opened.Session.Marks).Select(m => new MarkInfo(m.Name, opened.Seconds(m.Ticks)))]);
    }

    public async Task<object> MeasureAsync(MeasureArgs args, CancellationToken cancellationToken)
    {
        var opened = await OpenAsync(args.RecordingId, cancellationToken).ConfigureAwait(false);
        var signals = args.Channels is { Length: > 0 } ids ? [.. ids.Select(opened.Find)] : opened.Signals;
        var (from, to) = opened.Part(args.FromSeconds, args.ToSeconds);
        return await Task.Run(() => new MeasuredPart(
            Describe(opened.Session), args.FromSeconds, args.ToSeconds, Measure(opened, signals, from, to, cancellationToken)), cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<Measured> Measure(OpenedRecording opened, IEnumerable<RecordedSignal> signals, long from, long to, CancellationToken cancellationToken) =>
        [.. signals.Select(signal =>
        {
            var part = RecordedStatistics.Between(opened.Samples, signal.Key, from, to, cancellationToken) ?? throw new AssistantRefusal(Gone);
            var all = part.All;
            return all.Count == 0 ? new Measured { Channel = signal.Id, Unit = signal.Unit } : new Measured
            {
                Channel = signal.Id, Unit = signal.Unit, Samples = all.Count, Minimum = Short(all.Minimum), Maximum = Short(all.Maximum),
                Mean = Short(all.Mean), Rms = Short(all.Rms), StandardDeviation = Short(all.Deviation), First = Short(part.First), Last = Short(part.Last),
            };
        })];

    public async Task<object> GetSamplesAsync(SamplesArgs args, CancellationToken cancellationToken)
    {
        var opened = await OpenAsync(args.RecordingId, cancellationToken).ConfigureAwait(false);
        var signal = opened.Find(args.Channel);
        var (from, to) = opened.Part(args.FromSeconds, args.ToSeconds);
        var most = Math.Clamp(args.MostPoints, 10, 2000);
        return await Task.Run<object>(() =>
        {
            var few = opened.Samples.Read(signal.Key, from, to, most, cancellationToken) ?? throw new AssistantRefusal(Gone);
            if (!few.IsCut)
            {
                return new SampledPart(signal.Id, signal.Unit, few.Values.Length, true,
                    [.. few.Values.Select((v, i) => new Point(opened.Seconds(few.Ticks[i]), Short(v)!.Value, null, null))]);
            }

            var whole = RecordedStatistics.Read(opened.Samples, signal.Key, from, to, cancellationToken) ?? throw new AssistantRefusal(Gone);
            var width = (whole.LastTicks - whole.FirstTicks) / most + 1;
            var parts = new (double Sum, int Count, double Low, double High)[most];
            _ = opened.Samples.ReadAll(signal.Key, whole.FirstTicks, whole.LastTicks, block =>
            {
                for (var i = 0; i < block.Values.Length; i++)
                {
                    ref var part = ref parts[Math.Clamp((block.Ticks[i] - whole.FirstTicks) / width, 0, most - 1)];
                    var value = block.Values[i];
                    part = part.Count == 0 ? (value, 1, value, value) : (part.Sum + value, part.Count + 1, Math.Min(part.Low, value), Math.Max(part.High, value));
                }
            }, cancellationToken);
            return new SampledPart(signal.Id, signal.Unit, whole.Count, false,
                [.. parts.Select((p, i) => (p, i)).Where(x => x.p.Count > 0).Select(x => new Point(
                    opened.Seconds(whole.FirstTicks + (long)((x.i + 0.5) * width)), Short(x.p.Sum / x.p.Count)!.Value, Short(x.p.Low), Short(x.p.High)))]);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<object> FindEventsAsync(FindEventsArgs args, CancellationToken cancellationToken)
    {
        const int most = 100;
        var (kind, level) = KindOf(args.Above, args.Below);
        if (!(args.Hysteresis >= 0)) { throw new AssistantRefusal("The hysteresis must be 0 or more."); }
        var opened = await OpenAsync(args.RecordingId, cancellationToken).ConfigureAwait(false);
        var signal = opened.Find(args.Channel);
        return await Task.Run<object>(() =>
        {
            var search = new LimitSearch(kind, level, args.Hysteresis, most);
            if (!opened.Samples.ReadAll(signal.Key, 0, DateTime.MaxValue.Ticks, block => search.Feed(block.Values, block.Ticks), cancellationToken)) { throw new AssistantRefusal(Gone); }
            search.End();
            return new EventList(signal.Id, signal.Unit, search.Count, Math.Round(TimeSpan.FromTicks(search.TotalTicks).TotalSeconds, 6),
                [.. search.Events.Select(e => new EventInfo(opened.Seconds(e.FromTicks), opened.Seconds(e.ToTicks), Short(e.Extreme) ?? 0, e.IsOpen))],
                search.Count > most ? $"These are the first {most}." : null);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static (AlarmKind Kind, double Level) KindOf(double? above, double? below) => (above, below) switch
    {
        ({ } level, null) => (AlarmKind.Above, level),
        (null, { } level) => (AlarmKind.Below, level),
        _ => throw new AssistantRefusal("Give 'above' or 'below', and not both."),
    };

    public async Task<object> GetSpectrumAsync(SpectrumArgs args, CancellationToken cancellationToken)
    {
        var opened = await OpenAsync(args.RecordingId, cancellationToken).ConfigureAwait(false);
        var signal = opened.Find(args.Channel);
        if (signal.Type == ChannelType.Digital) { throw new AssistantRefusal("A spectrum needs an analog channel."); }
        var (from, to) = opened.Part(args.FromSeconds, args.ToSeconds);
        return await Task.Run<object>(() =>
        {
            var samples = opened.Samples.Read(signal.Key, from, to, RecordedLabViewModel.MostSamples, cancellationToken) ?? throw new AssistantRefusal(Gone);
            if (RecordedSpectrum.Of(samples.Values, samples.Ticks, new SpectrumSettings(16384), cancellationToken) is not { Frame: var frame })
            {
                throw new AssistantRefusal($"The part is too short. A spectrum needs {RecordedSpectrum.ShortestFrame} samples without a gap.");
            }

            return new SpectrumInfo(signal.Id, signal.Unit, Short(frame.SampleRateHz)!.Value, Short(frame.BinWidthHz)!.Value,
                [.. frame.Peaks.Where(p => p.IsMeasured).OrderByDescending(p => p.Rms).Take(10).Select(p => new PeakInfo(Short(p.FrequencyHz)!.Value, Short(p.Amplitude)!.Value))],
                samples.IsCut ? $"Only the first {RecordedLabViewModel.MostSamples} samples of the part are in it." : null);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<object> TestRecordingAsync(TestRecordingArgs args, CancellationToken cancellationToken)
    {
        var opened = await OpenAsync(args.RecordingId, cancellationToken).ConfigureAwait(false);
        (LimitArg, RecordedSignal Signal)[] limits = [.. args.Limits.Select(l => (l, opened.Find(l.Channel)))];
        var test = MakeTest(args.Name, limits);
        var result = await Task.Run(() => Check(opened, test, [.. limits.Select(l => l.Signal)], cancellationToken), cancellationToken).ConfigureAwait(false);
        return await OnUi<object>(() =>
        {
            KeepTest(opened.Session, test);
            return result;
        }).ConfigureAwait(false);
    }

    /// <summary>The person sees the same test and the same result when they open the recording.</summary>
    private void KeepTest(LoggingSession session, LimitSet test)
    {
        if (session.RecordingId is { } recording) { shell.DbLogger.Lab.KeepTest(recording, test); }
    }

    private static LimitSet MakeTest(string name, IReadOnlyList<(LimitArg Limit, RecordedSignal Signal)> limits)
    {
        CheckLimits([.. limits.Select(l => l.Limit)]);
        if (limits.FirstOrDefault(l => l.Signal.Type == ChannelType.Digital) is { Limit: { } digital }) { throw new AssistantRefusal($"{digital.Channel} is digital. A limit needs an analog channel. Use find_recording_events."); }
        return new LimitSet(Guid.NewGuid(), CleanName(name),
            [.. limits.Select(l => new ChannelLimit(l.Signal.Key.Name, l.Signal.Key.DeviceSerial, l.Signal.Unit ?? string.Empty, l.Limit.Low, l.Limit.High))]);
    }

    private static void CheckLimits(IReadOnlyList<LimitArg> limits)
    {
        if (limits.Count is 0 or > 64) { throw new AssistantRefusal("Give 1 to 64 limits."); }
        foreach (var limit in limits)
        {
            if (limit is { Low: null, High: null }) { throw new AssistantRefusal($"The limit of {limit.Channel} needs 'low', 'high' or both."); }
            if (limit.Low > limit.High) { throw new AssistantRefusal($"The limit of {limit.Channel} has a low value above the high one."); }
        }

        if (limits.GroupBy(l => l.Channel, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice) { throw new AssistantRefusal($"{twice.Key} has two limits. Give one with 'low' and 'high'."); }
    }

    /// <summary>The check of the app's own test report.</summary>
    /// <param name="tested">The signal of each limit. No other one takes its place when it is not in the recording.</param>
    private static TestResult Check(OpenedRecording opened, LimitSet test, IReadOnlyList<RecordedSignal> tested, CancellationToken cancellationToken)
    {
        (SignalKey, string)[] signals = [.. tested.Where(opened.Signals.Contains).Select(s => (s.Key, s.Unit ?? string.Empty))];
        var result = RecordedTest.Run(opened.Samples, signals, test, cancellationToken) ?? throw new AssistantRefusal(Gone);
        var gaps = result.Channels.Sum(c => c.GapTicks);
        var warnings = new List<string>();
        if (TestText.Recording(result.Facts) is { Length: > 0 } facts) { warnings.Add(facts); }
        else if (gaps > 0) { warnings.Add($"The recording has places with no samples, {TestText.Length(gaps)} in all. That time is not checked."); }
        return new TestResult(test.Name, Written(result.Verdict),
            [.. result.Channels.Zip(tested, (c, signal) => new LimitResult
            {
                Channel = signal.Id,
                Unit = c.Limit.Unit, Low = c.Limit.Low, High = c.Limit.High, Verdict = Written(c.Verdict),
                Minimum = c.Samples.Count > 0 ? Short(c.Samples.Minimum) : null, Maximum = c.Samples.Count > 0 ? Short(c.Samples.Maximum) : null,
                FirstPastLimitAtSeconds = c.First is { } first ? opened.Seconds(first.FromTicks) : null,
                TimesPastLimit = c.Times, SecondsPastLimit = Math.Round(TimeSpan.FromTicks(c.PastTicks).TotalSeconds, 6),
                Problem = c.Problem.Length > 0 ? c.Problem : null,
            })],
            warnings.Count > 0 ? string.Join(' ', warnings) : null);

        static string Written(TestVerdict verdict) => verdict.ToString().ToLowerInvariant();
    }

    private static string CleanName(string name)
    {
        var clean = new string([.. name.Where(c => !char.IsControl(c)).Take(60)]).Trim();
        return clean.Length > 0 ? clean : throw new AssistantRefusal("Give a name.");
    }
}
