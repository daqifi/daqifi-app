using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;

namespace Daqifi.SignalLab;

/// <summary>The live graph, as the math channels see it. Each app has its own graph.</summary>
public interface IMathTraces
{
    /// <summary>Adds one value to a trace. The worker thread of the lab calls this.</summary>
    void Log(DataSample sample);

    /// <summary>Shows or hides a trace, also one that has no value yet.</summary>
    void Show(SignalKey key, bool isVisible);

    /// <summary>Takes a trace and its values away.</summary>
    void Remove(SignalKey key);
}

/// <summary>What the app keeps of a math channel between runs.</summary>
/// <param name="Device">The device of its channels. While that one has no channel on, another one can take its place.</param>
public sealed record MathDefinition(string Name, string Formula, string Color, bool IsVisible = true, string Device = "");

/// <summary>One math channel: its row in the legend, and its task while its inputs are on.</summary>
public sealed partial class MathChannelViewModel(MathDefinition definition) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(Formula), nameof(Color), nameof(IsVisible), nameof(ToolTipText), nameof(PhoneRowName))]
    private MathDefinition _definition = definition;

    /// <summary>The newest value, or a dash.</summary>
    [ObservableProperty]
    private string _value = NoValue;

    /// <summary>Why there is no value; otherwise empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTipText), nameof(HasProblem))]
    private string _problem = string.Empty;

    internal const string NoValue = "—";

    public string Name => Definition.Name;

    public string Formula => Definition.Formula;

    public bool IsVisible => Definition.IsVisible;

    public IBrush Color => new ImmutableSolidColorBrush(global::Avalonia.Media.Color.Parse(Definition.Color));

    public bool HasProblem => Problem.Length > 0;

    public string ToolTipText => $"{Name} = {Formula}\n{(HasProblem ? Problem : "Computed live. It is not in the recording.")}\n{Daqifi.Desktop.ViewModels.LegendChannelViewModel.ToggleHint}";

    /// <summary>What a screen reader says for the row on the phone.</summary>
    public string PhoneRowName => $"{Name}, {Formula}. {(IsVisible ? "On the graph. Hide it" : "Hidden. Show it")}";

    /// <summary>The computation, or null while the channel waits for one of its inputs.</summary>
    public MathTask? Task { get; internal set; }

    /// <summary>The key of its trace on the graph, or null while it has none. The trace stays when an input goes off.</summary>
    internal SignalKey? Output { get; set; }

    /// <summary>The channels of <see cref="Task"/>, to see when one gets a new key.</summary>
    internal IReadOnlyList<IChannel> Inputs { get; set; } = [];

    internal IReadOnlyList<SignalKey> InputKeys { get; set; } = [];
}

/// <summary>
/// The math channels of the app and the editor for one of them. A math channel runs while all its
/// inputs are on, and waits when one of them is off. It is never recorded: see docs/signal-lab.md.
/// </summary>
public sealed partial class MathChannelsViewModel : ObservableObject
{
    internal const int LongestName = 24;

    private static readonly string[] Palette = ["#FFFFD54F", "#FFF5F5F7", "#FF80DEEA", "#FFF48FB1", "#FFAED581", "#FFB39DDB"];

    private readonly SignalLabEngine _engine;
    private readonly IMathTraces? _traces;
    private IReadOnlyList<IChannel> _channels = [];
    private MathChannelViewModel? _edited;

    public MathChannelsViewModel(SignalLabEngine engine, IMathTraces? traces)
    {
        _engine = engine;
        _traces = traces;
        engine.MathSampleReady = traces is null ? null : traces.Log;
    }

    /// <summary>The user gave a channel another name or device: its old key and its new one.</summary>
    public event Action<SignalKey, SignalKey>? Renamed;

    /// <summary>A channel was added, changed, removed, started or stopped.</summary>
    public event Action? Changed;

    /// <summary>The user deleted a channel with this key.</summary>
    public event Action<SignalKey>? Deleted;

    /// <summary>How many alarms look at a math channel. They go with it.</summary>
    internal Func<SignalKey, int> AlarmsOf { get; set; } = static _ => 0;

    public ObservableCollection<MathChannelViewModel> Channels { get; } = [];

    /// <summary>The names that a formula can use, as the user must write them.</summary>
    public ObservableCollection<string> InputNames { get; } = [];

    /// <summary>The devices to choose from in the editor. One device needs no choice.</summary>
    public ObservableCollection<LabChoice<string>> EditDevices { get; } = [AnyDevice];

    private static LabChoice<string> AnyDevice { get; } = new(string.Empty, "Automatic");

    [ObservableProperty]
    private LabChoice<string>? _editDevice = AnyDevice;

    [ObservableProperty]
    private bool _hasManyDevices;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanShow))]
    private bool _hasInputs;

    public bool CanShow => HasInputs || Channels.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _editName = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _editFormula = string.Empty;

    /// <summary>Why the name or the formula cannot be saved. Empty while the formula is blank.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditError))]
    private string _editError = string.Empty;

    /// <summary>What the formula gives for the values that the channels have now.</summary>
    [ObservableProperty]
    private string _editResult = string.Empty;

    /// <summary>Why the result can be wrong for a fast signal, or an empty text.</summary>
    [ObservableProperty]
    private string _editTimingNote = string.Empty;

    /// <summary>Whether the editor changes a channel, and does not make a new one.</summary>
    [ObservableProperty]
    private bool _isEditing;

    /// <summary>The first push on Delete asks, the second one deletes.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteText))]
    private bool _isAskingDelete;

    public string DeleteText => !IsAskingDelete ? "Delete" : (_edited is null ? 0 : AlarmsOf(KeyOf(_edited))) switch
    {
        0 => "Delete it?",
        1 => "Delete it and its alarm?",
        var count => $"Delete it and its {count} alarms?",
    };

    public bool HasEditError => EditError.Length > 0;

    /// <summary>The channels that are on now.</summary>
    public void SetChannels(IEnumerable<IChannel> channels)
    {
        _channels = [.. channels];
        ListInputNames();
        HasInputs = _channels.Count > 0;
        SetDevices();
        foreach (var channel in Channels) { Restart(channel); }
        Check();
        Changed?.Invoke();
    }

    /// <summary>Not only when the channels change: the user can rename one at any time.</summary>
    private void ListInputNames()
    {
        InputNames.Clear();
        foreach (var name in _channels.Select(c => MathExpression.Written(c.Name)).Distinct()) { InputNames.Add(name); }
    }

    /// <summary>Adds the channels that were kept from the last run of the app.</summary>
    public void Load(IEnumerable<MathDefinition> definitions)
    {
        foreach (var definition in definitions)
        {
            var channel = new MathChannelViewModel(definition);
            Channels.Add(channel);
            Restart(channel);
        }

        OnPropertyChanged(nameof(CanShow));
        Changed?.Invoke();
    }

    /// <summary>Reads the newest values. On the UI thread, some times in a second.</summary>
    public void Refresh()
    {
        foreach (var channel in Channels)
        {
            // The start of a run can give a channel another key, after the user renamed it.
            if (channel.Task is not null && !channel.InputKeys.SequenceEqual(channel.Inputs.Select(SignalKey.Of)))
            {
                Restart(channel);
                Changed?.Invoke();
            }

            channel.Value = channel.Task?.Latest is { } sample ? LabFormat.Value(sample.Value, string.Empty) : MathChannelViewModel.NoValue;
            if (channel.Task is { } task) { channel.Problem = task.HasFailed ? "It stopped because of an error."
                : task is { Computed: 0, Rejected: > 0 } ? "The formula has no result for these values." : string.Empty; }
        }

        ShowEditResult();
    }

    [RelayCommand]
    private void ToggleVisible(MathChannelViewModel channel)
    {
        channel.Definition = channel.Definition with { IsVisible = !channel.IsVisible };
        if (channel.Output is { } output) { _traces?.Show(output, channel.IsVisible); }
        Changed?.Invoke();
    }

    /// <summary>Opens the editor for a new channel.</summary>
    public void BeginAdd()
    {
        _edited = null;
        IsEditing = IsAskingDelete = false;
        ListInputNames();
        EditName = Enumerable.Range(1, int.MaxValue).Select(n => $"M{n}").First(name => NameError(name, null) is null);
        EditFormula = string.Empty;
        EditDevice = AnyDevice;
        Check();
    }

    /// <summary>Opens the editor for <paramref name="channel"/>.</summary>
    public void BeginEdit(MathChannelViewModel channel)
    {
        _edited = channel;
        IsEditing = true;
        IsAskingDelete = false;
        ListInputNames();
        EditName = channel.Name;
        EditFormula = channel.Formula;
        EditDevice = EditDevices.FirstOrDefault(d => d.Value == channel.Definition.Device) ?? AnyDevice;
        Check();
    }

    private bool CanSave() => EditFormula.Trim().Length > 0 && !HasEditError;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save()
    {
        Check();
        if (!CanSave() || !TryResolve(EditFormula, EditDevice?.Value, out _, out var inputs, out _)) { return; }
        var channel = _edited;
        var output = new SignalKey(inputs[0].DeviceSerialNo, EditName.Trim());
        if (channel is null)
        {
            channel = new MathChannelViewModel(new MathDefinition(output.Name, EditFormula.Trim(), NextColor(), Device: output.DeviceSerial));
            Channels.Add(channel);
        }
        else
        {
            var next = channel.Definition with { Name = output.Name, Formula = EditFormula.Trim(), Device = output.DeviceSerial };
            // The same formula again would take its trace off the graph.
            if (next == channel.Definition) { return; }
            var last = KeyOf(channel);
            Stop(channel);
            channel.Definition = next;
            if (last != output) { Renamed?.Invoke(last, output); }
        }

        Restart(channel);
        OnPropertyChanged(nameof(CanShow));
        Changed?.Invoke();
    }

    private string NextColor() => Palette.OrderBy(c => Channels.Count(m => m.Definition.Color == c)).First();

    /// <summary>
    /// Adds a channel that no editor made. It waits until its inputs are on. The same one again is not added, but shown, and
    /// a name that is in use gets a number.
    /// </summary>
    internal void Put(string name, string formula, string device)
    {
        if (Channels.FirstOrDefault(c => IsPut(c, name, formula, device)) is { } known)
        {
            if (!known.IsVisible) { ToggleVisible(known); }
            return;
        }

        var free = Enumerable.Range(1, int.MaxValue)
            .Select(n => n == 1 ? name : $"{NumberedStem(name)}{n}")
            .First(n => NameError(n, null) is null);
        var channel = new MathChannelViewModel(new MathDefinition(free, formula, NextColor(), Device: device));
        Channels.Add(channel);
        Restart(channel);
        OnPropertyChanged(nameof(CanShow));
        Changed?.Invoke();
    }

    private static string NumberedStem(string name) => $"{name[..Math.Min(name.Length, LongestName - 4)]} ";

    /// <summary>
    /// Whether <paramref name="channel"/> is the one that <see cref="Put"/> adds for this, with a number or without. The
    /// formula alone is not enough: the same one can be another measurement with another unit in its name.
    /// </summary>
    internal static bool IsPut(MathChannelViewModel channel, string name, string formula, string device) =>
        channel.Formula == formula && channel.Definition.Device == device
        && (channel.Name == name || (channel.Name.StartsWith(NumberedStem(name), StringComparison.Ordinal)
            && int.TryParse(channel.Name.AsSpan(NumberedStem(name).Length), NumberStyles.None, CultureInfo.InvariantCulture, out _)));

    internal void Hide(IReadOnlyCollection<MathChannelViewModel> channels)
    {
        foreach (var channel in channels.Where(c => c.IsVisible)) { ToggleVisible(channel); }
    }

    private static SignalKey KeyOf(MathChannelViewModel channel) =>
        channel.Output ?? new SignalKey(channel.Definition.Device, channel.Name);

    /// <summary>Removes the channel that is in the editor, and its alarms.</summary>
    [RelayCommand]
    private void Delete()
    {
        if (_edited is not { } channel) { return; }
        if (!IsAskingDelete)
        {
            IsAskingDelete = true;
            return;
        }

        IsAskingDelete = false;
        var key = KeyOf(channel);
        Stop(channel);
        Channels.Remove(channel);
        _edited = null;
        OnPropertyChanged(nameof(CanShow));
        Deleted?.Invoke(key);
        Changed?.Invoke();
    }

    partial void OnEditNameChanged(string value) => Check();

    partial void OnEditFormulaChanged(string value) => Check();

    partial void OnEditDeviceChanged(LabChoice<string>? value) => Check();

    private void SetDevices()
    {
        var labels = DeviceLabels.ForSession(_channels.Select(c => ((string?)c.DeviceName, c.DeviceSerialNo)).Distinct(), new Dictionary<string, string>());
        LabChoice<string>[] devices = [AnyDevice, .. labels.Select(d => new LabChoice<string>(d.Key, d.Value.Text))];
        HasManyDevices = labels.Count > 1;
        if (EditDevices.SequenceEqual(devices)) { return; }
        // The box forgets its choice when its list changes.
        var chosen = EditDevice?.Value;
        EditDevices.Clear();
        foreach (var device in devices) { EditDevices.Add(device); }
        EditDevice = EditDevices.FirstOrDefault(d => d.Value == chosen) ?? AnyDevice;
    }

    private void Check()
    {
        IReadOnlyList<IChannel> inputs = [];
        EditError = NameError(EditName.Trim(), _edited)
            ?? (EditFormula.Trim().Length == 0 || TryResolve(EditFormula, EditDevice?.Value, out _, out inputs, out var error) ? string.Empty : error);
        EditTimingNote = SampleMoments.NoteFor(inputs);
        ShowEditResult();
        SaveCommand.NotifyCanExecuteChanged();
    }

    private string? NameError(string name, MathChannelViewModel? itself)
    {
        if (name.Length == 0) { return "GIVE IT A NAME"; }
        if (name.Length > LongestName) { return $"USE {LongestName} CHARACTERS OR FEWER FOR THE NAME"; }
        // A trace has the name as its key, so two of them with one name would be mixed.
        var isTaken = _channels.SelectMany(c => (string[])[c.Name, c.PhysicalName, c.RecordedName])
            .Concat(Channels.Where(c => c != itself).Select(c => c.Name))
            .Contains(name, StringComparer.OrdinalIgnoreCase);
        return isTaken ? $"{name} IS IN USE" : null;
    }

    private void ShowEditResult()
    {
        var hasValues = TryResolve(EditFormula, EditDevice?.Value, out var expression, out var inputs, out _)
            && inputs.All(c => c.ActiveSample is not null);
        // The frequency comes from the samples of a time, not from the one of now.
        EditResult = hasValues && expression!.Pulses.Any(p => p is not null) ? "The result comes when you save it."
            : hasValues
            ? $"= {LabFormat.Value(expression!.Evaluate([.. inputs.Select(c => c.ActiveSample!.Value)]), string.Empty)}"
            : string.Empty;
    }

    /// <summary>
    /// Finds a device that has all the channels of the formula. <paramref name="wanted"/> is the only one to look
    /// at while it has a channel on: AI0 of another board is another signal.
    /// </summary>
    private bool TryResolve(string formula, string? wanted, out MathExpression? expression, out IReadOnlyList<IChannel> inputs, out string error)
    {
        expression = null;
        inputs = [];
        error = "TURN ON THE CHANNELS OF THE FORMULA";
        string? firstError = null;
        var devices = _channels.GroupBy(c => c.DeviceSerialNo, StringComparer.OrdinalIgnoreCase).ToList();
        if (devices.Find(d => string.Equals(d.Key, wanted, StringComparison.OrdinalIgnoreCase)) is { } itsOwn) { devices = [itsOwn]; }
        foreach (var device in devices)
        {
            // The name of now goes first. The label on the board stays good after a rename.
            var byName = new Dictionary<string, IChannel>(StringComparer.Ordinal);
            foreach (var channel in device) { byName.TryAdd(channel.Name, channel); }
            foreach (var channel in device) { byName.TryAdd(channel.PhysicalName, channel); }
            if (MathExpression.TryRead(formula.Trim(), byName.Keys, out expression, out error))
            {
                inputs = [.. expression!.Inputs.Select(name => byName[name])];
                return true;
            }

            firstError ??= error;
        }

        error = firstError ?? error;
        return false;
    }

    private void Restart(MathChannelViewModel channel)
    {
        var isReady = TryResolve(channel.Formula, channel.Definition.Device, out var expression, out var inputs, out var error);
        SignalKey[] keys = [.. inputs.Select(SignalKey.Of)];
        if (isReady && channel.Task is not null && channel.InputKeys.SequenceEqual(keys)) { return; }

        // The trace stays: a channel that was turned off keeps its history on the graph too.
        if (channel.Task is not null) { _engine.Remove(channel.Task); }
        channel.Task = null;
        channel.Inputs = inputs;
        channel.InputKeys = keys;
        channel.Problem = isReady ? string.Empty : $"It waits: {error}";
        if (!isReady) { return; }
        var output = new SignalKey(keys[0].DeviceSerial, channel.Name);
        if (channel.Output is { } last && last != output) { _traces?.Remove(last); }
        channel.Output = output;
        _traces?.Show(output, channel.IsVisible);
        channel.Task = new MathTask(output, expression!, keys, channel.Definition.Color);
        _engine.Add(channel.Task);
    }

    private void Stop(MathChannelViewModel channel)
    {
        if (channel.Task is { } task) { _engine.Remove(task); }
        if (channel.Output is { } output) { _traces?.Remove(output); }
        channel.Task = null;
        channel.Output = null;
    }
}
