using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Assistant;

// A test: a recording of some inputs, during which the outputs get their levels at planned times.
internal sealed partial class AssistantTools
{
    private sealed record PlannedStep(double At, PlannedOutput Output, OutputLevel Level);

    private sealed record Plan(
        string Name, IReadOnlyList<LiveChannel> Inputs, double Seconds, IReadOnlyList<PlannedStep> Steps, IReadOnlyDictionary<PlannedOutput, OutputLevel> After, IReadOnlyList<LimitArg> Limits)
    {
        /// <summary>Each thing that the test does, for the question.</summary>
        public IReadOnlyList<string> Lines =>
        [
            $"Record {string.Join(", ", Inputs.Select(c => c.Id))} for {Seconds:0.###} s",
            .. Steps.Select(s => $"At {s.At:0.###} s: {s.Output.Name} goes to {Written(s.Level)}"),
            .. After.Select(a => $"After the test: {a.Key.Name} goes to {Written(a.Value)}"),
            .. Limits.Select(l => $"Passes when {l.Channel} is {RangeOf(l)} {Inputs.First(c => c.Id == l.Channel).Unit}".TrimEnd()),
        ];

        /// <summary>The same plan on the same boards. The text alone does not show a board that another one replaced.</summary>
        public bool IsSameAs(Plan other) =>
            Lines.SequenceEqual(other.Lines)
            && Steps.Zip(other.Steps).All(s => s.First.Output.IsSameAs(s.Second.Output))
            && Inputs.Zip(other.Inputs).All(c => ReferenceEquals(c.First.Channel, c.Second.Channel) && ReferenceEquals(c.First.Device, c.Second.Device));
    }

    private static string RangeOf(LimitArg limit) => (limit.Low, limit.High) switch
    {
        ({ } low, { } high) => $"{low} to {high}",
        ({ } low, null) => $"at least {low}",
        _ => $"at most {limit.High}",
    };

    /// <summary>The recording of a test ends up to this many seconds after the test.</summary>
    private const int EndTime = 3;

    private Plan MakePlan(RunTestArgs args)
    {
        ThrowIfRecording();
        if (!(args.DurationSeconds is >= 1 and <= 3600)) { throw new AssistantRefusal("The time must be 1 to 3600 seconds."); }
        if (args.Channels.Length == 0) { throw new AssistantRefusal("Give the inputs to record."); }
        if (shell.RecordingPlan.Length is { } length && length.TotalSeconds < args.DurationSeconds + EndTime) { throw new AssistantRefusal($"The person set that a recording stops after {shell.RecordingPlan.Summary}. Ask them to change it with the clock button on Live Graph, or make the test at least {EndTime} seconds shorter than that."); }
        var all = LiveChannels();
        var inputs = args.Channels.Select(id => FindLive(id, all)).Distinct().ToList();
        if (inputs.FirstOrDefault(c => c.Channel.IsOutput) is { } output) { throw new AssistantRefusal($"{output.Id} is an output and cannot be recorded. The steps of the outputs get marks in the recording."); }
        var limits = args.Limits ?? [];
        if (limits.Length > 0) { CheckLimits(limits); }
        foreach (var limit in limits)
        {
            var channel = FindLive(limit.Channel, all);
            if (!inputs.Contains(channel)) { throw new AssistantRefusal($"{limit.Channel} has a limit and is not in 'channels'."); }
            if (channel.Channel.Type == ChannelType.Digital) { throw new AssistantRefusal($"{limit.Channel} is digital. A limit needs an analog channel."); }
        }

        var steps = PlanSteps(args, all);
        return new Plan(CleanName(args.Name), inputs, args.DurationSeconds, steps, LevelsAfter(args, steps, all), [.. limits.Select(l => l with { Channel = FindLive(l.Channel, all).Id })]);
    }

    private List<PlannedStep> PlanSteps(RunTestArgs args, IReadOnlyList<LiveChannel> all)
    {
        var given = args.OutputSteps ?? [];
        if (given.Length > 100) { throw new AssistantRefusal("A test can have 100 steps."); }
        if (given.FirstOrDefault(s => !(s.AtSeconds >= 0 && s.AtSeconds < args.DurationSeconds)) is { } late) { throw new AssistantRefusal($"The step at {late.AtSeconds} s is not in the time of the test."); }
        var steps = given.OrderBy(s => s.AtSeconds).Select(s => new PlannedStep(s.AtSeconds, FindOutput(s.Output, all), s.Level)).ToList();
        foreach (var ofOutput in steps.GroupBy(s => s.Output))
        {
            // A shorter level is over before its board can confirm it, so such a test would never pass.
            var shortest = Math.Max(1, 3.0 / Math.Max(1, ofOutput.Key.Device.StreamingFrequency));
            if (ofOutput.Select(s => s.At).Append(args.DurationSeconds).ToList() is var times && times.Zip(times.Skip(1)).Any(p => p.Second - p.First < shortest - 1e-9))
            {
                throw new AssistantRefusal($"Each step of {ofOutput.Key.Id} must hold for {shortest:0.###} s or longer, also the last one before the end of the test. The app needs this time to read the level back from the board.");
            }
        }

        return steps;
    }

    /// <summary>The level of each output after the test: LOW, unless the assistant gave another one.</summary>
    private Dictionary<PlannedOutput, OutputLevel> LevelsAfter(RunTestArgs args, IEnumerable<PlannedStep> steps, IReadOnlyList<LiveChannel> all)
    {
        var after = steps.Select(s => s.Output).Distinct().ToDictionary(o => o, _ => OutputLevel.Low);
        foreach (var level in args.LevelsAfter ?? [])
        {
            var pin = FindOutput(level.Output, all);
            if (!after.ContainsKey(pin)) { throw new AssistantRefusal($"{level.Output} has a level for after the test and no step."); }
            after[pin] = level.Level;
        }

        return after;
    }

    public Task<object> RunTestAsync(RunTestArgs args, CancellationToken cancellationToken) => Work($"Run the test {CleanName(args.Name)}", async work =>
    {
        await SettleAsync(work.Stop.Token);
        var plan = MakePlan(args);
        if (plan.Steps.Count > 0)
        {
            await access.AskAsync(work, new AssistantQuestion($"Run the test \"{plan.Name}\"?", plan.Lines, "RUN TEST", false));
            // Anything can have changed during the question, so each thing is looked up again.
            var now = MakePlan(args);
            if (!now.IsSameAs(plan)) { throw new AssistantRefusal(BoardsChanged); }
            plan = now;
        }

        return await RunAsync(plan, work);
    }, cancellationToken);

    /// <summary>If the samples of this input are as long as the test. The clock of the board and the way of its frames can make
    /// them a little shorter.</summary>
    internal static bool IsCovered(IRecording samples, SignalKey input, double seconds)
    {
        var shortest = TimeSpan.FromSeconds(seconds * 0.99 - Math.Min(1, seconds / 4)).Ticks;
        return samples.Read(input, 0, DateTime.MaxValue.Ticks, 1, CancellationToken.None) is { Ticks: [var first, ..] }
            && samples.Read(input, first + shortest, DateTime.MaxValue.Ticks, 1, CancellationToken.None) is { Ticks.Length: > 0 };
    }

    /// <summary>
    /// The step with the time at which its output got the level, on the clock of the recording. A command can take a second or
    /// more over WiFi, so the time of sending does not fit to the inputs.
    /// </summary>
    /// <param name="before">When the output had changed last, right before the command.</param>
    /// <param name="since">The same when the board confirmed the level. Equal when the output had the level already.</param>
    internal static SwitchedOutput WithTime(SwitchedOutput step, DateTime? before, DateTime? since, long origin) =>
        step.IsConfirmed && before is { } old && since is { } time && time != old
            ? step with { SeenAtSeconds = Math.Round((time.Ticks - origin) / (double)TimeSpan.TicksPerSecond, 3) }
            : step;

    private async Task<(string, TestRun?)> RunAsync(Plan plan, AssistantWork work)
    {
        var stop = work.Stop.Token;
        Switch(plan.Inputs, []);
        await SettleAsync(stop);
        await ReadBackAsync(plan.After.Keys, stop);
        // The names of the recording are those of its start.
        var limits = plan.Limits.Select(l => (Limit: l, FindLive(l.Channel, LiveChannels()).Channel)).ToList();
        var session = await StartRecordingAsync(plan.Name, stop);
        work.Status = work.Status with { Message = $"The test records as recording {session.ID}. It takes {plan.Seconds:0.###} s." };
        var outputs = new TestOutputs(access, plan, name => Mark(name));
        // The boards of the outputs too: one that is lost or silent can have left its output on. Each of them sends, because
        // ReadBackAsync turned a digital channel on.
        var boards = plan.Inputs.Select(c => c.Device).Concat(plan.After.Keys.Select(o => o.Device)).Distinct().ToList();
        var silence = new BoardSilence(boards, access.Time);
        var why = await DriveAsync(plan, session, outputs, boards, silence, stop);

        // Right before the stream ends, so the recording has nothing from after it. The board answers when the stream is over.
        // After a STOP the levels went out already, and this waits for the same answers.
        var released = access.Outputs.ReleaseAsync(plan.After.Keys.Select(o => o.Pin));
        var saved = await SaveRecordingAsync(session);
        // A live view from before the test goes on now. With a silent board it shows nothing, and the app could not ask the
        // board for its levels while it waits for a stream.
        if (silence.IsLate() && shell.IsPreviewing) { shell.IsLogging = false; }
        var left = await released;
        if (why.Length == 0 && left.Count > 0) { why = $"The board did not confirm the level at the end. Possibly still on: {string.Join(", ", left)}."; }
        if (saved is null) { return ("The test ended and no sample was saved.", Result(why.Length > 0 ? why : "No sample was saved.")); }
        var opened = await Task.Run(() => Open(saved));
        // Each input by itself: a second board that went on makes the recording long, and the first one can have stopped.
        if (why.Length == 0 && await Task.Run(() => plan.Inputs.FirstOrDefault(c =>
                !IsCovered(opened.Samples, new SignalKey(c.Channel.DeviceSerialNo, c.Channel.RecordedName), plan.Seconds))) is { } part)
        {
            why = $"The recording does not have {part.Id} for the whole time of the test.";
        }

        await LoggingManager.Instance.PersistTestEndAsync(saved, why.Length > 0 ? why : null);
        var run = Result(why) with { Recording = Describe(saved), Outputs = outputs.WithTimes(opened.Origin) };
        var (measured, test) = await MeasureAsync(plan.Name, saved, opened, limits);
        run = run with { Measured = measured, Test = test };
        if (stop.IsCancellationRequested) { return ("The person stopped the test. What was recorded is saved.", run); }
        await shell.OpenImportedSessionAsync(saved);
        if (test is not null) { shell.DbLogger.Lab.IsOpen = true; }
        return (why.Length > 0 ? $"The test ended early. {why} What was recorded is saved."
            : test is null ? "The test is done, and DAQiFi shows the recording." : $"The test is done: {test.Verdict}. DAQiFi shows the recording and the limits.", run);

        TestRun Result(string whyEarly) => new()
        {
            EndedEarly = whyEarly.Length > 0, WhyEarly = whyEarly.Length > 0 ? whyEarly : null, Outputs = outputs.Switched, PossiblyStillOn = left,
        };
    }

    /// <summary>The time of the test, from the first sample to the last step and the end.</summary>
    /// <returns>Why the test ended early, or an empty text.</returns>
    private async Task<string> DriveAsync(
        Plan plan, LoggingSession session, TestOutputs outputs, IReadOnlyList<IStreamingDevice> boards, BoardSilence silence, CancellationToken stop)
    {
        try
        {
            // The time of the test starts when each board sends. Two boards do not start at the same moment.
            var why = await WaitForStartAsync();
            // It writes first what the recording says when the app closes in the middle.
            if (why.Length == 0) { why = await AssistantTestRunner.RunAsync([.. plan.Steps.Select(s => s.At)], plan.Seconds,
                () => LoggingManager.Instance.PersistTestEndAsync(session, AssistantViewModel.AppClosed), WhyOver, outputs.Switch, access.Time, stop); }
            if (why.Length > 0) { return why; }
            // Without a wait: the outputs get their level for the end at the time that the person allowed, whatever is missing.
            return silence.IsLate() ? "A board sent no data at the end of the test." : outputs.WhyOpen;
        }
        catch (OperationCanceledException)
        {
            return access.WhyStopped;
        }
        catch (Exception ex)
        {
            // The outputs and the recording must end as after each other test, so this goes on.
            AppLogger.Instance.Error(ex, "A test of the AI assistant failed.");
            return "The app had an error. Its log has the details.";
        }

        async Task<string> WaitForStartAsync()
        {
            var hasData = silence.SentSinceNow();
            var start = access.Time.GetTimestamp();
            while (!hasData())
            {
                if (stop.IsCancellationRequested) { return access.WhyStopped; }
                if (WhyOver() is { Length: > 0 } over) { return over; }
                if (access.Time.GetElapsedTime(start) > BoardSilence.Limit) { return "A board sent no data at the start of the test."; }
                await Task.Delay(Tick);
            }

            return string.Empty;
        }

        string WhyOver() =>
            !shell.IsRecording || LoggingManager.Instance.Session != session ? "The recording stopped: the person stopped it, or the board or the disk ended it."
            : boards.Any(b => !b.IsConnected || !shell.ConnectedDevices.Contains(b)) ? "A board of the test is gone."
            : silence.Find() is { } silent ? $"No data came from {DeviceLabels.For(silent)} for {BoardSilence.Limit.TotalSeconds:0} s."
            : outputs.WhyUnconfirmed;
    }

    /// <summary>What the recording of a test has of each signal, and the verdict when the test has limits. The app keeps those limits with the recording.</summary>
    private async Task<(IReadOnlyList<Measured> Measured, TestResult? Test)> MeasureAsync(
        string name, LoggingSession saved, OpenedRecording opened, IReadOnlyList<(LimitArg Limit, IChannel Channel)> limits)
    {
        var (measured, test, set) = await Task.Run(() =>
        {
            TestResult? result = null;
            LimitSet? set = null;
            if (limits.Count > 0)
            {
                set = MakeTest(name, [.. limits.Select(l => (l.Limit, opened.Signals.First(s => s.Key == new SignalKey(l.Channel.DeviceSerialNo, l.Channel.RecordedName))))]);
                result = Check(opened, set, CancellationToken.None);
            }

            return (Measure(opened, opened.Signals, 0, DateTime.MaxValue.Ticks, CancellationToken.None), result, set);
        });
        if (set is not null) { KeepTest(saved, set); }
        return (measured, test);
    }

    /// <summary>Switches the outputs of one test, and notes what its board says about each step. On the UI thread.</summary>
    private sealed class TestOutputs(AssistantViewModel access, Plan plan, Action<string> mark)
    {
        private readonly AssistantOutputs _outputs = access.Outputs;
        private readonly List<SwitchedOutput> _switched = [];

        /// <summary>For each step, when its output had changed last: before the command, and when the board confirmed it.</summary>
        private readonly List<(DateTime? Before, DateTime? Since)> _changes = [];

        public IReadOnlyList<SwitchedOutput> Switched => _switched;

        /// <summary>The first step that the board did not confirm in time, as the reason to end the test. Or an empty text.</summary>
        public string WhyUnconfirmed { get; private set; } = string.Empty;

        /// <summary>The first step without an answer until now, also when there is time left for it. Or an empty text.</summary>
        public string WhyOpen => _switched.Find(s => !s.IsConfirmed) is { } open ? NotConfirmed(open.Output, open.Level) : string.Empty;

        public IReadOnlyList<SwitchedOutput> WithTimes(long origin) =>
            [.. _switched.Select((s, i) => WithTime(s, _changes[i].Before, _changes[i].Since, origin))];

        /// <summary>Does a step at this time of the test, in seconds.</summary>
        /// <returns>Why it could not, or an empty text.</returns>
        public string Switch(int index, double at)
        {
            var step = plan.Steps[index];
            if (!step.Output.CanSwitch) { return $"{step.Output.Name} is no output any more."; }
            var before = step.Output.Device.StreamedLevelSince(step.Output.Pin.Index);
            if (!_outputs.Set(step.Output.Pin, step.Level == OutputLevel.High, plan.After[step.Output] == OutputLevel.High, step.Output.Name)) { return $"{step.Output.Name} did not switch: the board is gone."; }
            _switched.Add(new SwitchedOutput(step.Output.Id, step.Level, Math.Round(at, 3), IsConfirmed: false));
            _changes.Add((before, null));
            ConfirmAsync(_switched.Count - 1, step);
            mark($"{step.Output.Id} {Written(step.Level)}");
            access.Note($"{step.Output.Id} goes to {Written(step.Level)}");
            return string.Empty;
        }

        // The steps go on in the meantime. When something else switches the output before the answer, nobody knows if it had the level.
        private async void ConfirmAsync(int index, PlannedStep step)
        {
            var hasLevel = await _outputs.HasLevelAsync(step.Output.Pin, step.Level == OutputLevel.High, BoardSilence.Limit);
            if (hasLevel == true)
            {
                _switched[index] = _switched[index] with { IsConfirmed = true };
                _changes[index] = (_changes[index].Before, step.Output.Device.StreamedLevelSince(step.Output.Pin.Index));
            }
            else if (WhyUnconfirmed.Length == 0) { WhyUnconfirmed = NotConfirmed(step.Output.Name, step.Level); }
        }

        private static string NotConfirmed(string output, OutputLevel level) => $"The board did not confirm that {output} went to {Written(level)}.";
    }
}
