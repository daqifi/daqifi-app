using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Channel;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>What the app keeps of an alarm between runs.</summary>
/// <param name="Signal">The device, and the name of the channel that does not change when the user renames it.</param>
/// <param name="Name">The name to show while the channel is off.</param>
/// <param name="Output">The output that it switches, or null for none.</param>
/// <param name="StartsRecording">Whether it starts a recording, also when the recording plan does not ask for that.</param>
public sealed record AlarmDefinition(SignalKey Signal, string Name, AlarmKind Kind, double Level, double Hysteresis = 0, bool IsOn = true,
    AlarmOutput? Output = null, bool StartsRecording = false);

/// <summary>One alarm: its row in the list, and its line in the notice while the user has not closed that.</summary>
public sealed partial class AlarmViewModel(AlarmDefinition definition) : ObservableObject
{
    private int _seen;

    /// <summary>The count when the run of the notice started. Each run counts from zero.</summary>
    private int _countAtRunStart;

    /// <summary>The count when the last run started. It takes effect with the first alarm of that run.</summary>
    private int? _countAtNewRun;

    /// <summary>The unit of the signal that was there last. The notice stays after the channel is off.</summary>
    private string _lastUnit = string.Empty;

    /// <summary>The device of the signal that was there last. The notice of a board that is gone must not look like one of another board.</summary>
    private (string Serial, string Text)? _lastDevice;

    /// <summary>That signal had its device in its name.</summary>
    private bool _wasDeviceNamed;

    /// <summary>The serial numbers of the devices that are there.</summary>
    private IReadOnlyCollection<string> _devices = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOn), nameof(FullName), nameof(Limit), nameof(Title), nameof(ToolTipText), nameof(Row), nameof(RowName))]
    private AlarmDefinition _definition = definition;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive), nameof(IsShown), nameof(Title), nameof(Detail), nameof(IsPast))]
    private AlarmState _state = AlarmState.Quiet;

    /// <summary>The signal that it looks at, or null while the channel is off.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(FullName), nameof(Color), nameof(Limit), nameof(IsWaiting), nameof(Title), nameof(ToolTipText), nameof(Row), nameof(RowName))]
    private LabSignal? _signal;

    /// <summary>An error stopped it, so it looks at nothing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTipText), nameof(Row), nameof(RowName))]
    private bool _hasFailed;

    /// <summary>Why its output did not switch, such as "is an input", or an empty text.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTipText), nameof(Row), nameof(RowName), nameof(HasOutputProblem))]
    private string _outputProblem = string.Empty;

    /// <summary>
    /// It starts no recording until the next stream: the user switched REC off, or the recording could not start.
    /// A signal with noise raises its alarm many times in a second, and REC would be on again at once.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTipText), nameof(Row), nameof(RowName))]
    private bool _isRecordingHeld;

    public bool HasOutputProblem => OutputProblem.Length > 0;

    /// <summary>Whether it must start a recording now.</summary>
    internal bool CanStartRecording => Definition.StartsRecording && !IsRecordingHeld;

    /// <summary>What it does besides the notice, such as "DIO3 HIGH", or an empty text.</summary>
    public string Actions
    {
        get
        {
            var output = Definition.Output is { } o ? $"{o.Name} {(HasOutputProblem ? OutputProblem : AlarmOutputs.Written(o.IsHigh))}" : string.Empty;
            if (!Definition.StartsRecording) { return output; }
            var record = IsRecordingHeld ? "record after the next START" : "record";
            return output.Length > 0 ? $"{output}, {record}" : record;
        }
    }

    private string LimitAndActions => Actions.Length == 0 ? Limit : $"{Limit}  ·  {Actions}";

    public bool IsOn => Definition.IsOn;

    public string Name => Signal?.Name ?? Definition.Name;

    /// <summary>The name with the device, while more than one is there: "AI0 on Nyquist 1 E898".</summary>
    public string FullName => Signal?.FullName
        ?? (_lastDevice is { } last && (_wasDeviceNamed || _devices.Any(d => d != last.Serial)) ? $"{Definition.Name} on {last.Text}" : Definition.Name);

    public IBrush Color => Signal?.Color ?? Brushes.Transparent;

    /// <summary>The channel is off, so the alarm waits for it.</summary>
    public bool IsWaiting => Signal is null;

    public string Limit => $"{(Definition.Kind == AlarmKind.Above ? "Above" : "Below")} {Written(Definition.Level)}";

    /// <summary><see cref="Limit"/> in a sentence. The unit keeps its capitals.</summary>
    public string LimitInText => char.ToLowerInvariant(Limit[0]) + Limit[1..];

    /// <summary>Why it looks at nothing now, or an empty text.</summary>
    private string WhyNot => !IsOn ? "off" : IsWaiting ? "channel off" : HasFailed ? "stopped by an error" : string.Empty;

    /// <summary>The second line of its row. The text says what the dim icon says.</summary>
    public string Row => WhyNot.Length == 0 ? LimitAndActions : $"{LimitAndActions}  ·  {WhyNot}";

    /// <summary>The row for a screen reader.</summary>
    public string RowName => $"Alarm: {FullName} {LimitInText}, {(Actions.Length == 0 ? "" : $"{Actions}, ")}{(WhyNot.Length == 0 ? "on" : WhyNot)}";

    public bool IsActive => State.IsActive;

    /// <summary>It is over, and the user has not closed its notice.</summary>
    public bool IsPast => IsShown && !IsActive;

    /// <summary>Whether it was raised after the user closed its notice the last time.</summary>
    public bool IsShown => State.Count > _seen;

    /// <summary>The line of the notice.</summary>
    public string Title => $"{FullName} {(IsActive ? "is" : "was")} {LimitInText}";

    public string Detail
    {
        get
        {
            if (State.RaisedAt is not { } raised) { return string.Empty; }
            var extreme = $"{(Definition.Kind == AlarmKind.Above ? "Highest" : "Lowest")} {Written(State.Extreme)}";
            var time = State.EndedAt is { } ended && ended.ToString("T") != raised.ToString("T") ? $"{raised:T} to {ended:T}" : IsActive ? $"since {raised:T}" : $"{raised:T}";
            var times = State.Count - Math.Max(_seen, _countAtRunStart);
            return $"{extreme}  ·  {time}{(times > 1 ? $"  ·  {times.ToString("N0", CultureInfo.CurrentCulture)} times" : "")}";
        }
    }

    public string ToolTipText => $"Alarm: {FullName} {LimitInText}{(Actions.Length == 0 ? "" : $": {Actions}")}\n"
        + (HasFailed ? "It stopped because of an error. Turn it off and on again." : IsWaiting ? "It waits: the channel is off." : IsOn ? "Click to turn it off" : "It is off. Click to turn it on");

    /// <summary>Keeps the name that the channel has now, for the time when the channel is off.</summary>
    /// <returns>True when it is another name.</returns>
    internal bool TakeName()
    {
        if (Signal is not { } signal || signal.Name == Definition.Name) { return false; }
        Definition = Definition with { Name = signal.Name };
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(FullName));
        return true;
    }

    internal AlarmTask? Task { get; set; }

    internal SignalKey TaskKey { get; set; }

    /// <summary>The count of the tasks before this one. Each task starts at zero.</summary>
    internal int CountBefore { get; set; }

    /// <summary>Takes the state of the task. True when the signal went past the limit since the last time.</summary>
    internal bool TakeState()
    {
        if (Task?.State is not { Count: > 0 } state) { return false; }
        state = state with { Count = CountBefore + state.Count };
        if (state == State) { return false; }
        var isRaised = state.Count > State.Count;
        if (isRaised && _countAtNewRun is { } count)
        {
            (_countAtRunStart, _countAtNewRun) = (count, null);
        }

        State = state;
        return isRaised;
    }

    /// <summary>
    /// The stream starts. A notice of the last run stays as it is until this run raises the alarm. Then it is about
    /// this run alone: "102 times" over four runs says nothing about the present one.
    /// </summary>
    internal void StartRun()
    {
        _countAtNewRun = State.Count;
        IsRecordingHeld = false;
        Task?.ForgetExtreme();
    }

    internal void Close()
    {
        _seen = State.Count;
        Task?.ForgetExtreme();
        OnPropertyChanged(nameof(IsShown));
        OnPropertyChanged(nameof(IsPast));
        OnPropertyChanged(nameof(Detail));
    }

    internal void Forget()
    {
        _seen = _countAtRunStart = 0;
        _countAtNewRun = null;
        IsRecordingHeld = false;
        State = AlarmState.Quiet;
    }

    partial void OnSignalChanging(LabSignal? oldValue, LabSignal? newValue)
    {
        if (oldValue is null) { return; }
        _lastUnit = oldValue.Unit;
        _wasDeviceNamed = oldValue.NamesDevice;
        _lastDevice = oldValue.Source is IChannel channel ? (channel.DeviceSerialNo, SignalLabViewModel.LabelOf(channel).Text) : null;
    }

    /// <summary>Other devices are there now, so the signal can have its device in its name, or no longer.</summary>
    internal void TakeDevices(IReadOnlyCollection<string> serials)
    {
        _devices = serials;
        foreach (var name in (string[])[nameof(FullName), nameof(Title), nameof(RowName), nameof(ToolTipText)]) { OnPropertyChanged(name); }
    }

    private string Written(double value) => LabFormat.Value(value, Signal?.Unit ?? _lastUnit);
}

/// <summary>
/// The alarms of the app and the editor for one of them. An alarm looks at its signal during each stream,
/// also while the panel of the lab is closed.
/// </summary>
/// <param name="post">Runs an action on the UI thread, for tests. The default is the dispatcher.</param>
/// <param name="signaling">The sound and the notification of the system, or null for none.</param>
public sealed partial class AlarmsViewModel(SignalLabEngine engine, ObservableCollection<LabSignal> signals, Action<Action>? post = null,
    AlarmSignalsViewModel? signaling = null, TimeSpan? silence = null) : ObservableObject
{
    private readonly Action<Action> _post = post ?? (action => Dispatcher.UIThread.Post(action));
    private AlarmOutputs? _outputs;
    private AlarmViewModel? _edited;
    private int _isRefreshQueued;

    /// <summary>The outputs that the alarms switch.</summary>
    public AlarmOutputs Outputs => _outputs ??= CreateOutputs();

    public static IReadOnlyList<LabChoice<AlarmKind>> KindChoices { get; } =
    [
        new(AlarmKind.Above, "Above"),
        new(AlarmKind.Below, "Below"),
    ];

    /// <summary>An alarm was added, changed or removed.</summary>
    public event Action? Changed;

    /// <summary>A signal went past its limit. On the UI thread.</summary>
    public event Action<AlarmViewModel>? Raised;

    /// <summary>The user closed the notice of an alarm, or the alarm is gone.</summary>
    public event Action<AlarmViewModel>? Closed;

    public ObservableCollection<AlarmViewModel> Alarms { get; } = [];

    /// <summary>What the alarms do outside of the app.</summary>
    public AlarmSignalsViewModel Signaling { get; } = signaling ?? new AlarmSignalsViewModel();

    /// <summary>The alarms that the user has not seen, the newest first.</summary>
    public ObservableCollection<AlarmViewModel> Notices { get; } = [];

    /// <summary>The signals that an alarm can look at.</summary>
    public ObservableCollection<LabSignal> Signals { get; } = signals;

    public bool HasNotices => Notices.Count > 0;

    /// <summary>Whether a signal is past its limit now.</summary>
    public bool IsAnyActive => Notices.Any(a => a.IsActive);

    public bool CanShow => Signals.Count > 0 || Alarms.Count > 0;

    /// <summary>The editor shows in the place of the list, where there is no room for a flyout.</summary>
    [ObservableProperty]
    private bool _isEditorOpen;

    [ObservableProperty]
    private LabSignal? _editSignal;

    [ObservableProperty]
    private LabChoice<AlarmKind> _editKind = KindChoices[0];

    [ObservableProperty]
    private string _editLevel = string.Empty;

    [ObservableProperty]
    private string _editHysteresis = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditError))]
    private string _editError = string.Empty;

    /// <summary>Whether the editor changes an alarm, and does not make a new one.</summary>
    [ObservableProperty]
    private bool _isEditing;

    /// <summary>The first push on Delete asks, the second one deletes.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteText))]
    private bool _isAskingDelete;

    public string DeleteText => IsAskingDelete ? "Delete it?" : "Delete";

    public bool HasEditError => EditError.Length > 0;

    public void Load(IEnumerable<AlarmDefinition> definitions)
    {
        foreach (var definition in definitions) { Alarms.Add(new AlarmViewModel(definition)); }
        Sync();
    }

    /// <summary>The channels changed, or one has another name.</summary>
    public void Sync()
    {
        foreach (var alarm in Alarms)
        {
            var signal = Signals.FirstOrDefault(s => s.Identity == alarm.Definition.Signal);
            if (alarm.Signal != signal) { alarm.Signal = signal; }
            alarm.TakeName();
            if (signal is null || !alarm.IsOn) { Stop(alarm); }
            else if (alarm.Task is null || alarm.TaskKey != signal.Key) { Start(alarm, signal.Key); }
        }

        Outputs.Sync(Alarms);
        OnPropertyChanged(nameof(CanShow));
    }

    /// <summary>Turns alarms off, as the user can. They stay in the list.</summary>
    internal void TurnOff(IReadOnlyCollection<AlarmViewModel> alarms)
    {
        foreach (var alarm in alarms.Where(a => a.IsOn).ToList()) { Toggle(alarm); }
    }

    /// <summary>Adds alarms. One that is in the list and off, with no action, is turned on and not added again.</summary>
    internal void Add(IReadOnlyCollection<AlarmDefinition> definitions)
    {
        if (definitions.Count == 0) { return; }
        foreach (var definition in definitions)
        {
            var known = Alarms.FirstOrDefault(a => a.Definition with { IsOn = true, Name = definition.Name } == definition);
            if (known is null) { Alarms.Add(new AlarmViewModel(definition)); }
            else { known.Definition = definition; }
        }

        Sync();
        Changed?.Invoke();
    }

    /// <summary>A math channel has another name. Its alarms go with it.</summary>
    public void Rename(SignalKey last, SignalKey next)
    {
        foreach (var alarm in Alarms.Where(a => a.Definition.Signal == last))
        {
            alarm.Definition = alarm.Definition with { Signal = next, Name = next.Name };
        }
    }

    /// <summary>How many alarms look at a signal.</summary>
    internal int CountOf(SignalKey signal) => Alarms.Count(a => a.Definition.Signal == signal);

    /// <summary>The user deleted a math channel. Nobody could turn on the signal of its alarms again.</summary>
    internal void DeleteOf(SignalKey signal)
    {
        foreach (var alarm in Alarms.Where(a => a.Definition.Signal == signal).ToList())
        {
            Drop(alarm);
            Alarms.Remove(alarm);
        }

        Outputs.Sync(Alarms);
    }

    /// <summary>
    /// Looks if a signal has another key: the start of a run gives one after the user renamed the channel. And if an
    /// error stopped an alarm, which the user must know.
    /// </summary>
    public void CheckTasks()
    {
        foreach (var alarm in Alarms) { alarm.HasFailed = alarm.Task is { HasFailed: true }; }
        Outputs.CheckTasks();
        if (Alarms.Any(a => a.Task is not null && a.TaskKey != a.Signal?.Key)) { Sync(); }
    }

    /// <summary>The user gave a channel another name.</summary>
    internal void TakeNames()
    {
        if (Alarms.Count(a => a.TakeName()) > 0) { Changed?.Invoke(); }
    }

    internal void TakeDevices(IReadOnlyCollection<string> serials)
    {
        foreach (var alarm in Alarms) { alarm.TakeDevices(serials); }
    }

    /// <summary>The stream stopped: a signal without samples is not past its limit now.</summary>
    public void EndRun()
    {
        // Before anything else, while the board still takes a command.
        Outputs.EndRun();
        engine.EndRun();
        Refresh();
    }

    /// <summary>
    /// One device left the stream, so its signals are not past a limit now. An output of another device that they switched
    /// gets its level after <see cref="AlarmOutputs.Silence"/>, as for each signal without samples.
    /// </summary>
    public void EndRunOf(string deviceSerial)
    {
        engine.EndRunOf(deviceSerial);
        Refresh();
    }

    /// <summary>The stream starts, after the engine is done with the samples of the last one.</summary>
    public void StartRun()
    {
        Refresh();
        foreach (var alarm in Alarms) { alarm.StartRun(); }
        Outputs.StartRun();
    }

    /// <summary>The user switched REC off, so no alarm starts a recording again before the next stream.</summary>
    public void HoldRecording()
    {
        foreach (var alarm in Alarms) { alarm.IsRecordingHeld = true; }
    }

    /// <summary>Takes what the worker thread found.</summary>
    public void Refresh()
    {
        Interlocked.Exchange(ref _isRefreshQueued, 0);
        foreach (var alarm in Alarms.ToList())
        {
            if (alarm.TakeState()) { Show(alarm); }
        }

        TellNotices();
    }

    /// <summary>Opens the editor for a new alarm on <paramref name="signal"/>.</summary>
    public void BeginAdd(LabSignal? signal = null)
    {
        _edited = null;
        IsEditing = IsAskingDelete = false;
        EditSignal = signal ?? Signals.FirstOrDefault();
        EditKind = KindChoices[0];
        EditLevel = EditHysteresis = string.Empty;
        EditActionsOf(null, startsRecording: false);
        EditError = string.Empty;
        IsEditorOpen = true;
    }

    /// <summary>Opens the editor for <paramref name="alarm"/>.</summary>
    [RelayCommand]
    private void BeginEdit(AlarmViewModel alarm)
    {
        _edited = alarm;
        IsEditing = true;
        IsAskingDelete = false;
        // Null while the channel is off. Then the alarm stays on its channel, unless the user chooses another one.
        EditSignal = alarm.Signal;
        EditKind = KindChoices.First(c => c.Value == alarm.Definition.Kind);
        EditLevel = alarm.Definition.Level.ToString("G10", CultureInfo.CurrentCulture);
        EditHysteresis = alarm.Definition.Hysteresis == 0 ? string.Empty : alarm.Definition.Hysteresis.ToString("G10", CultureInfo.CurrentCulture);
        EditActionsOf(alarm.Definition.Output, alarm.Definition.StartsRecording);
        EditError = string.Empty;
        IsEditorOpen = true;
    }

    [RelayCommand]
    private void AddNew() => BeginAdd();

    [RelayCommand]
    private void CloseEditor() => IsEditorOpen = false;

    /// <summary>Saves what is in the editor. When it cannot, <see cref="EditError"/> says why and the editor stays.</summary>
    [RelayCommand]
    private void Save()
    {
        var (signal, name) = EditSignal is { } chosen ? (chosen.Identity, chosen.Name) : (_edited?.Definition.Signal, _edited?.Definition.Name);
        if (signal is null || name is null)
        {
            EditError = "TURN ON THE CHANNEL FIRST";
            return;
        }

        if (!LabFormat.TryRead(EditLevel, out var level))
        {
            EditError = "GIVE THE LEVEL AS A NUMBER";
            return;
        }

        var hysteresis = 0.0;
        if (!string.IsNullOrWhiteSpace(EditHysteresis) && (!LabFormat.TryRead(EditHysteresis, out hysteresis) || hysteresis < 0))
        {
            EditError = "GIVE THE HYSTERESIS AS A NUMBER, 0 OR MORE";
            return;
        }

        var definition = new AlarmDefinition(signal.Value, name, EditKind.Value, level, hysteresis, _edited?.IsOn ?? true,
            EditedOutput, EditStartsRecording);
        if (_edited is { } edited)
        {
            // It is another alarm now, so what the old one saw is over.
            Drop(edited);
            edited.Forget();
            edited.Definition = definition;
        }
        else
        {
            // The editor stays on it: a second click must not add it again.
            _edited = new AlarmViewModel(definition);
            IsEditing = true;
            Alarms.Add(_edited);
        }

        EditError = string.Empty;
        IsEditorOpen = false;
        Sync();
        Changed?.Invoke();
    }

    /// <summary>Adds an alarm without the editor.</summary>
    internal void Add(AlarmDefinition definition)
    {
        Alarms.Add(new AlarmViewModel(definition));
        Sync();
        Changed?.Invoke();
    }

    /// <summary>Removes an alarm without the editor, and closes the editor when it has this one.</summary>
    internal void Remove(AlarmViewModel alarm)
    {
        if (_edited == alarm) { (_edited, IsEditorOpen) = (null, false); }
        Drop(alarm);
        Alarms.Remove(alarm);
        Outputs.Sync(Alarms);
        OnPropertyChanged(nameof(CanShow));
        Changed?.Invoke();
    }

    /// <summary>Removes the alarm that is in the editor.</summary>
    [RelayCommand]
    private void Delete()
    {
        if (_edited is not null && !IsAskingDelete)
        {
            IsAskingDelete = true;
            return;
        }

        IsEditorOpen = IsAskingDelete = false;
        if (_edited is not { } alarm) { return; }
        _edited = null;
        Drop(alarm);
        Alarms.Remove(alarm);
        Outputs.Sync(Alarms);
        OnPropertyChanged(nameof(CanShow));
        Changed?.Invoke();
    }

    [RelayCommand]
    private void Toggle(AlarmViewModel alarm)
    {
        alarm.Definition = alarm.Definition with { IsOn = !alarm.IsOn };
        alarm.IsRecordingHeld = false;
        if (!alarm.IsOn) { Drop(alarm); }

        Sync();
        Changed?.Invoke();
    }

    /// <summary>Closes the notice of an alarm. The next time that the signal goes past the limit it comes again.</summary>
    [RelayCommand]
    private void Dismiss(AlarmViewModel alarm)
    {
        alarm.Close();
        Notices.Remove(alarm);
        Signaling.Close(alarm);
        Closed?.Invoke(alarm);
        TellNotices();
    }

    partial void OnEditLevelChanged(string value) => EditError = string.Empty;

    partial void OnEditHysteresisChanged(string value) => EditError = string.Empty;

    private void Start(AlarmViewModel alarm, SignalKey key)
    {
        Stop(alarm);
        alarm.CountBefore = alarm.State.Count;
        alarm.TaskKey = key;
        alarm.Task = new AlarmTask(key, new AlarmDetector(alarm.Definition.Kind, alarm.Definition.Level, alarm.Definition.Hysteresis,
            alarm.IsShown ? alarm.State.Extreme : double.NaN), QueueRefresh);
        engine.Add(alarm.Task);
    }

    private void Stop(AlarmViewModel alarm)
    {
        if (End(alarm)) { Show(alarm); }
        TellNotices();
    }

    /// <summary>The user turned the alarm off, changed it or removed it. What its last samples did is not news: no notice, and no sound.</summary>
    private void Drop(AlarmViewModel alarm)
    {
        End(alarm);
        Dismiss(alarm);
    }

    /// <summary>Ends the task of the alarm. True when its last samples raised the alarm.</summary>
    private bool End(AlarmViewModel alarm)
    {
        if (alarm.Task is not { } task) { return false; }
        task.EndRun();
        var isRaised = alarm.TakeState();
        engine.Remove(task);
        alarm.Task = null;
        return isRaised;
    }

    private void Show(AlarmViewModel alarm)
    {
        if (!Notices.Contains(alarm)) { Notices.Insert(0, alarm); }
        Raised?.Invoke(alarm);
        Signaling.Raise(alarm);
    }

    private void TellNotices()
    {
        OnPropertyChanged(nameof(HasNotices));
        OnPropertyChanged(nameof(IsAnyActive));
    }

    private void QueueRefresh()
    {
        // One is enough, however many alarms change before the UI thread comes to it.
        if (Interlocked.Exchange(ref _isRefreshQueued, 1) == 0) { _post(Refresh); }
    }
}
