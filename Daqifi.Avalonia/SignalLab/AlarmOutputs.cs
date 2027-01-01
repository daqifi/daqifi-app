using Daqifi.Core.Automation;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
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

        /// <summary>The level before <see cref="Sent"/>, if that one went out because of silence.</summary>
        public bool? BeforeSilence { get; set; }

        public bool HasFailed { get; set; }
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
        Begin();
    }

    /// <summary>The stream stopped, or is about to. Each output gets its level for that.</summary>
    public void EndRun()
    {
        _isRunning = false;
        foreach (var (pin, line) in _lines) { End(pin, line); }
    }

    /// <summary>The user disconnects a device while others go on. Before the disconnect, because its pins get no level after it.</summary>
    public void Release(string deviceSerial)
    {
        foreach (var (pin, line) in _lines.Where(l => l.Key.DeviceSerial == deviceSerial)) { End(pin, line); }
    }

    /// <summary>The system is about to stop the app for a while: nobody looks at the signals then.</summary>
    public void Suspend()
    {
        _isSuspended = true;
        foreach (var (pin, line) in _lines) { End(pin, line); }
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
    }

    private void Begin()
    {
        foreach (var (pin, line) in _lines)
        {
            if (line.HasFailed) { continue; }
            (line.Sent, line.BeforeSilence) = (null, null);
            SetProblem(pin, string.Empty);
            line.Task.Begin(engine);
        }
    }

    private void End(SignalKey pin, Line line)
    {
        line.Task.EndNow();
        if (line.Task.TakeLevel() is { } level) { Drive(pin, line, level); }
        (line.Sent, line.BeforeSilence) = (null, null);
    }

    private void Drive(SignalKey pin, Line line, bool level)
    {
        var problem = Drive(pin, level);
        SetProblem(pin, problem);
        // A dead link is silent first, and takes commands without an error, also while the app gives the device up. So
        // after a silence that never ended, the last sure level is the one from before it.
        var last = line.Task.IsSilent && line.BeforeSilence is { } before ? before
            : problem == NotConnected ? line.Sent : null;
        if (problem is "" or NotConnected && last is { } isHigh && isHigh != level)
        {
            // One time: the stop of the run, which comes after this, must not tell it again.
            (line.Sent, line.BeforeSilence) = (null, null);
            LeftOn?.Invoke($"{line.Rules[0].Output.Name} is possibly still {Written(isHigh)}: the device did not answer when the app set it to {Written(level)}. "
                + "Check what is connected to it.");
        }

        if (problem.Length > 0) { return; }
        // A noisy signal can switch for hours: the first one of a run is enough for the log.
        if (line.Sent is null) { AppLogger.Instance.Information($"An alarm sets {pin.Name} to {Written(level)}."); }
        line.BeforeSilence = line.Task.IsSilent && line.Sent != level ? line.Sent : null;
        line.Sent = level;
    }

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
