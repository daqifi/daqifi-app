using System.Diagnostics;
using Daqifi.Core.Automation;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>
/// The outputs that the alarms switch. The worker thread of the lab decides, and this drives the pins on the UI
/// thread, on the same way as a click in the Channels pane. So the pane shows the level, and the app sends it again
/// after a reconnect that the user does not see.
/// </summary>
/// <remarks>
/// It never makes an input an output: what is wired to a pin that the user did not set up can break. And it can do
/// nothing after the link broke. The board then keeps the last level, which <see cref="LeftOn"/> tells.
/// </remarks>
/// <param name="post">Runs an action on the UI thread.</param>
/// <param name="silence">For tests. How long without a value until an alarm no longer sees its signal.</param>
public sealed class AlarmOutputs(SignalLabEngine engine, Action<Action> post, TimeSpan? silence = null)
{
    /// <summary>More than the pauses that a good WiFi link has, and five samples at the lowest rate.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(5);

    private const string NotConnected = "not connected";

    private readonly Dictionary<SignalKey, Line> _lines = [];
    private bool _isRunning;
    private bool _isSuspended;

    /// <summary>One output, with its alarms.</summary>
    private sealed record Line(IReadOnlyList<Rule> Rules, OutputRuleTask Task)
    {
        /// <summary>The last level that went to the board in this run.</summary>
        public bool? Sent { get; set; }

        /// <summary>The levels that the output can have: the one at the last frame of the board, and each one that went out since then.</summary>
        public HashSet<bool> Possible { get; } = [];

        /// <summary>The levels that the user heard of since that frame. Until the next one the pin shows UNKNOWN.</summary>
        public HashSet<bool> Told { get; } = [];

        /// <summary>When the output first could have two levels since that frame. More switches do not start the time again.</summary>
        public long? UnsureSince { get; set; }

        /// <summary>The board of the output. It stays here when the app gives the board up.</summary>
        public IStreamingDevice? Board { get; set; }

        /// <summary>The frames that came from <see cref="Board"/> when <see cref="Sent"/> went out.</summary>
        public long Frames { get; set; }

        /// <summary>A level went out on this connection. One from before it says nothing: the board can have restarted.</summary>
        private bool HasBoardLevel { get; set; }

        /// <summary>A frame that came since then shows that the link is good, and it takes the commands in their order.</summary>
        public bool IsHeard => HasBoardLevel && Board is { } board && board.ReceivedStreamFrameCount != Frames;

        public void Send(bool level)
        {
            (Sent, HasBoardLevel) = (level, true);
            Possible.Add(level);
            if (Possible.Count > 1) { UnsureSince ??= Stopwatch.GetTimestamp(); }
            Frames = Board?.ReceivedStreamFrameCount ?? 0;
        }

        /// <summary>The board sent a frame after the last level, so it has that one.</summary>
        public void Confirm()
        {
            var sent = Sent;
            Forget();
            Sent = sent;
            if (sent is { } level) { Possible.Add(level); }
        }

        /// <summary>The board did not take the last level: the app gave it up, or is about to.</summary>
        public bool IsCut { get; set; }

        /// <summary>Nobody knows the level: its pin shows UNKNOWN until the board sends a frame.</summary>
        public bool IsDoubted { get; set; }

        /// <summary>
        /// The board is connected again in this run. The app starts no stream on it, so no frame can confirm a level, and
        /// nothing would show a link that dies a second time. But that is a new cut, which the user must hear of.
        /// </summary>
        public void Reconnect(IStreamingDevice? board)
        {
            Board = board;
            Frames = board?.ReceivedStreamFrameCount ?? 0;
            (IsCut, IsDoubted, HasBoardLevel, UnsureSince) = (false, true, false, null);
            Told.Clear();
        }

        public void Forget()
        {
            (Sent, UnsureSince, IsCut, IsDoubted) = (null, null, false, false);
            Possible.Clear();
            Told.Clear();
        }

        public bool HasFailed { get; set; }

        /// <summary>The level at the end of the last run, for the question to the board.</summary>
        public LastLevel? Last { get; set; }
    }

    private sealed record Rule(SignalKey Signal, AlarmKind Kind, double Level, double Hysteresis, AlarmOutput Output);

    /// <summary>The digital pins of the devices that are connected, inputs too.</summary>
    public Func<IEnumerable<IChannel>> Pins { get; set; } = static () => [];

    /// <summary>An output could not get its last level, so it is possibly still on. The text is for the user.</summary>
    public event Action<string>? LeftOn;

    /// <summary>Why an output did not switch changed.</summary>
    public event Action? ProblemsChanged;

    private readonly Dictionary<SignalKey, string> _problems = [];

    /// <summary>Why the last switch of <paramref name="pin"/> did not work, or an empty text.</summary>
    public string ProblemOf(SignalKey pin) => _problems.GetValueOrDefault(pin, string.Empty);

    /// <summary>What looks at the signals for <paramref name="pin"/>. For tests.</summary>
    internal LabTask? TaskOf(SignalKey pin) => _lines.GetValueOrDefault(pin)?.Task;

    /// <summary>The key of a pin that is the same in the next run of the app.</summary>
    public static SignalKey KeyOf(IChannel pin) => new(pin.DeviceSerialNo, pin.PhysicalName);

    /// <summary>The alarms changed, or the channels. An output whose alarms are the same goes on.</summary>
    public void Sync(IEnumerable<AlarmViewModel> alarms)
    {
        var wanted = alarms
            .Where(a => a is { IsOn: true, Signal: not null, Definition.Output: not null })
            .Select(a => new Rule(a.Signal!.Key, a.Definition.Kind, a.Definition.Level, a.Definition.Hysteresis, a.Definition.Output!))
            .GroupBy(r => r.Output.Pin).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var (pin, line) in _lines.ToList())
        {
            if (wanted.TryGetValue(pin, out var rules) && rules.SequenceEqual(line.Rules)) { continue; }
            End(pin, line);
            engine.Remove(line.Task);
            _lines.Remove(pin);
            SetProblem(pin, string.Empty);
        }

        foreach (var (pin, rules) in wanted)
        {
            if (_lines.ContainsKey(pin)) { continue; }
            var task = new OutputRuleTask([.. rules.Select(r => (r.Signal, ToCore(r)))], silence ?? Silence, () => post(Refresh));
            _lines[pin] = new Line(rules, task);
            engine.Add(task);
            if (_isRunning && !_isSuspended) { task.Begin(engine); }
        }
    }

    /// <summary>The stream starts, after the engine is done with the samples of the last one.</summary>
    public void StartRun()
    {
        EndRun();
        (_isRunning, _isSuspended) = (true, false);
        StopAsking();
        Begin();
    }

    /// <summary>The stream stopped, or is about to. Each output gets its level for that.</summary>
    public void EndRun()
    {
        _isRunning = false;
        foreach (var (pin, line) in _lines)
        {
            if (End(pin, line) is not { IsSure: false } last || PinOf(pin) is not { Owner: { } board } output) { continue; }
            line.Last = last;
            Asking = AskAsync(line, last, output, board);
        }
    }

    /// <summary>The last question to a board after a run. For tests.</summary>
    internal Task Asking { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// No frame comes after the last level of a run, and a board without an input in the run sent none at all. So a link that
    /// died shows nothing, and the board must say itself that it has the level.
    /// </summary>
    private async Task AskAsync(Line line, LastLevel last, DigitalChannel pin, IStreamingDevice board)
    {
        var start = Stopwatch.GetTimestamp();
        long? unansweredSince = null;
        while (true)
        {
            await Task.Delay(QuestionPause);
            bool? level = null;
            var asked = Stopwatch.GetTimestamp();
            if (ReferenceEquals(line.Last, last))
            {
                // The stop can still be under way, and a board that streams takes no question.
                if (board is AbstractStreamingDevice { IsConnected: true, IsStreaming: true } && Stopwatch.GetElapsedTime(start) < (silence ?? Silence)) { continue; }
                if (board.IsConnected) { level = await board.AskForLevelAsync(pin); }
            }

            // The user or the next run looks after the output now.
            if (_isRunning || !pin.IsOutput || pin.IsPwmEnabled || pin.OutputCommands != last.Command) { return; }
            var isLet = !ReferenceEquals(line.Last, last);
            if (isLet && unansweredSince is null) { return; }
            if (level == last.Level)
            {
                if (pin.IsLevelUnknown || pin.IsDigitalOn != last.Level) { pin.ShowLevelOfBoard(level); }
                return;
            }

            pin.ShowLevelOfBoard(level);
            unansweredSince ??= asked;
            if (!isLet && board.IsConnected && Stopwatch.GetElapsedTime(unansweredSince.Value) < (silence ?? Silence)) { continue; }
            if (last.CanHaveOther) { SayLeftOn(last.Name, last.Level); }
            return;
        }
    }

    /// <summary>The app is about to let the boards go, so a missing answer means nothing from now on.</summary>
    public void StopAsking()
    {
        foreach (var line in _lines.Values) { line.Last = null; }
    }

    private static readonly TimeSpan QuestionPause = TimeSpan.FromMilliseconds(200);

    /// <summary>The level at the end of a run.</summary>
    /// <param name="CanHaveOther">The output can still have the other level, and the user did not hear of it.</param>
    /// <param name="IsSure">The board confirmed this level in its stream.</param>
    /// <param name="Command">Which command of the pin this was.</param>
    private sealed record LastLevel(string Name, bool Level, bool CanHaveOther, bool IsSure, long Command);

    /// <summary>The user disconnects a device while others go on. Before the disconnect, because its pins get no level after it.</summary>
    public void Release(string deviceSerial)
    {
        foreach (var (pin, line) in _lines.Where(l => l.Key.DeviceSerial == deviceSerial))
        {
            End(pin, line);
            line.Last = null;
        }
    }

    /// <summary>The system is about to stop the app for a while: nobody looks at the signals then.</summary>
    public void Suspend()
    {
        _isSuspended = true;
        foreach (var (pin, line) in _lines) { End(pin, line); }
        StopAsking();
    }

    /// <summary>The app goes on after <see cref="Suspend"/>, or was not stopped after all.</summary>
    public void Resume()
    {
        if (!_isSuspended) { return; }
        _isSuspended = false;
        if (_isRunning) { Begin(); }
    }

    /// <summary>Gives the outputs what the worker thread decided.</summary>
    public void Refresh()
    {
        foreach (var (pin, line) in _lines)
        {
            if (line.Task.TakeLevel() is { } level) { Drive(pin, line, level); }
        }
    }

    /// <summary>An error stops a task, and then its output must not stay on.</summary>
    public void CheckTasks()
    {
        foreach (var (pin, line) in _lines.Where(l => l.Value is { HasFailed: false, Task.HasFailed: true }))
        {
            line.HasFailed = true;
            End(pin, line);
            SetProblem(pin, "stopped by an error");
        }

        foreach (var (pin, line) in _lines) { CheckBoard(pin, line); }
    }

    /// <summary>
    /// A dead link takes commands without an error. So the user is told when the board still sends nothing some seconds
    /// after the app gave the output another level, and not only when the app gives the board up.
    /// </summary>
    private void CheckBoard(SignalKey pin, Line line)
    {
        if (line.Sent is not null && PinOf(pin) is { Owner: { } owner } found && owner != line.Board)
        {
            line.Reconnect(owner);
            found.ShowLevelOfBoard(null);
        }

        if (line.IsHeard)
        {
            if (line is { Sent: { } level, IsDoubted: true }) { PinOf(pin)?.ShowLevelOfBoard(level); }
            line.Confirm();
        }
        else if (line is { Sent: { } sent, UnsureSince: { } since, Told.Count: 0, Board.IsStreamSilent: true }
            && (line.Task.IsSilent || Stopwatch.GetElapsedTime(since) >= (silence ?? Silence)))
        {
            Tell(pin, line, sent);
        }
    }

    private void Begin()
    {
        foreach (var (pin, line) in _lines)
        {
            if (line.HasFailed) { continue; }
            line.Forget();
            SetProblem(pin, string.Empty);
            line.Task.Begin(engine);
        }
    }

    /// <returns>The last level of the run, or null when none went out.</returns>
    private LastLevel? End(SignalKey pin, Line line)
    {
        line.Task.EndNow();
        var level = line.Task.TakeLevel();
        // A frame from before this moment says nothing about a level that goes out now.
        var isSilent = line.Task.IsSilent || (PinOf(pin)?.Owner ?? line.Board)?.IsStreamSilent == true;
        if (level is { } last) { Drive(pin, line, last, isSilent, isEnd: true); }
        else if (isSilent && line.Sent is { } sent && !line.IsHeard) { Tell(pin, line, sent); }
        var canHaveOther = line.Sent is { } at && line.Possible.Contains(!at) && !line.Told.Contains(!at);
        // Only a frame after the last level is a proof.
        var end = line.Sent is { } sentLast
            ? new LastLevel(line.Rules[0].Output.Name, sentLast, canHaveOther, line.IsHeard, PinOf(pin)?.OutputCommands ?? 0)
            : null;
        line.Forget();
        return end;
    }

    /// <param name="isSilent">Nobody looks after this, so a silent board is told now.</param>
    /// <param name="isEnd">This is the last level. Before it one notice is enough, also when the alarm goes on switching.</param>
    private void Drive(SignalKey pin, Line line, bool level, bool isSilent = false, bool isEnd = false)
    {
        if (line.IsHeard) { line.Confirm(); }
        if (line.Sent is null && PinOf(pin) is { IsOutput: true } before)
        {
            // The output keeps what it had when the first level of the run does not arrive.
            line.Possible.Add(before.IsDigitalOn);
            if (before.IsLevelUnknown) { line.Possible.Add(!before.IsDigitalOn); }
        }

        var problem = Drive(pin, level);
        SetProblem(pin, problem);
        if (problem == NotConnected)
        {
            line.IsCut = true;
            if (isEnd || line.Told.Count == 0) { Tell(pin, line, level); }
        }

        if (problem.Length > 0) { return; }
        // A noisy signal can switch for hours: the first one of a run is enough for the log.
        if (line.Sent is null) { AppLogger.Instance.Information($"An alarm sets {PrivateDetails.InMessage(pin.Name)} to {Written(level)}."); }
        var board = PinOf(pin)?.Owner;
        if (line.IsCut || (line.Sent is not null && board != line.Board)) { line.Reconnect(board); }
        line.Board = board;
        line.Send(level);
        // The pin shows each level that goes out, also into a link that is known to be dead.
        if (line.IsDoubted) { PinOf(pin)?.ShowLevelOfBoard(null); }
        if (isSilent) { Tell(pin, line, level); }
    }

    /// <summary>
    /// The app gave the output <paramref name="level"/>, or tried to, and nobody knows if the board got it. Tells the
    /// user one time when the output can still have the other one.
    /// </summary>
    private void Tell(SignalKey pin, Line line, bool level)
    {
        if (!line.Possible.Contains(!level) || !line.Told.Add(!level)) { return; }
        line.IsDoubted = true;
        PinOf(pin)?.ShowLevelOfBoard(null);
        SayLeftOn(line.Rules[0].Output.Name, level);
    }

    private void SayLeftOn(string name, bool level) => LeftOn?.Invoke(
        $"{name} is possibly still {Written(!level)}: the device did not answer when the app set it to {Written(level)}. Check what is connected to it.");

    private DigitalChannel? PinOf(SignalKey key) => Pins().FirstOrDefault(p => KeyOf(p) == key) as DigitalChannel;

    private string Drive(SignalKey key, bool level)
    {
        if (PinOf(key) is not { } pin) { return NotConnected; }
        if (!pin.IsOutput) { return "is an input"; }
        return pin.IsPwmEnabled ? "PWM is on" : pin.Drive(level) ? string.Empty : NotConnected;
    }

    private void SetProblem(SignalKey pin, string problem)
    {
        if (ProblemOf(pin) == problem) { return; }
        _problems[pin] = problem;
        ProblemsChanged?.Invoke();
    }

    internal static string Written(bool isHigh) => isHigh ? "HIGH" : "LOW";

    private static OutputRule ToCore(Rule rule) => new(
        rule.Kind == AlarmKind.Above ? LimitSide.Above : LimitSide.Below, rule.Level, rule.Hysteresis,
        rule.Output.IsHigh, rule.Output.SwitchesBack,
        rule.Output.AtStop switch { OutputAtStop.Low => false, OutputAtStop.High => true, _ => null });
}
