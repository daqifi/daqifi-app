using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;

namespace Daqifi.SignalLab;

/// <summary>One choice of a list, with the text that the user sees and a line that says what it is for.</summary>
public sealed record LabChoice<T>(T Value, string Label, string Hint = "")
{
    public override string ToString() => Label;
}

/// <summary>A signal that the lab can show: a live analog channel, or a math channel.</summary>
public sealed class LabSignal : ObservableObject
{
    private readonly Func<SignalKey> _key;
    private readonly Func<string> _name;
    private readonly Func<string> _unit;
    private readonly Func<string?> _scale = static () => null;
    private readonly Func<IBrush> _color;
    private string? _knownScale;
    private string? _knownName;
    private IBrush? _knownColor;
    private DeviceLabel _device;

    public LabSignal(IChannel channel)
    {
        Source = channel;
        Identity = new SignalKey(channel.DeviceSerialNo, channel.PhysicalName);
        _key = () => SignalKey.Of(channel);
        _name = () => channel.Name;
        // Volts, or what a scale expression makes of them.
        _unit = () => channel.AppliesScaling ? channel.ScaledUnit : "V";
        _scale = () => channel.AppliesScaling ? channel.ScaleExpression : null;
        _knownScale = _scale();
        _color = () => channel.ChannelColorBrush;
    }

    internal LabSignal(MathChannelViewModel channel, MathTask task)
    {
        Source = task;
        Identity = task.Output;
        _key = () => task.Output;
        _name = () => channel.Name;
        _unit = () => string.Empty;
        _color = () => channel.Color;
    }

    /// <summary>A channel of a recording. Its key is the one that the samples have.</summary>
    public LabSignal(SignalKey key, IBrush color, string unit)
    {
        Source = key;
        Identity = key;
        _key = () => key;
        _name = () => key.Name;
        _unit = () => unit;
        _color = () => color;
    }

    /// <summary>A signal of a capture that the user kept.</summary>
    internal LabSignal(CaptureSignal signal)
        : this(signal.Key, global::Avalonia.Media.Color.TryParse(signal.Color, out var color) ? new ImmutableSolidColorBrush(color) : Brushes.LightGray, signal.Unit) =>
        _name = () => signal.Name;

    /// <summary>What the signal is made from. The same source is the same signal.</summary>
    public object Source { get; }

    /// <summary>Its name between two runs of the app. It stays when the user gives the channel a new name.</summary>
    public SignalKey Identity { get; }

    /// <summary>The key of its samples. It can change at the start of a run, after the user gave the channel a new name.</summary>
    public SignalKey Key => _key();

    public string Name => _name();

    /// <summary>The device to show after the name, or nothing while all signals are of one device. Two devices both have an "AI0".</summary>
    public DeviceLabel Device
    {
        get => _device;
        internal set
        {
            if (!SetProperty(ref _device, value)) { return; }
            OnPropertyChanged(nameof(NamesDevice));
            OnPropertyChanged(nameof(FullName));
        }
    }

    public bool NamesDevice => Device != default;

    /// <summary>The name for a sentence: "AI0", or "AI0 on Nyquist 1 E898".</summary>
    public string FullName => NamesDevice ? $"{Name} on {Device.Text}" : Name;

    public IBrush Color => _color();

    public string Unit => _unit();

    /// <summary>What a screen reader says for a choice of a list. It does not read the item template.</summary>
    public override string ToString() => FullName;

    /// <summary>
    /// Tells the views when the user gave the channel another name or colour. True when it is another name. The channel
    /// itself can't tell them: it lives longer than this signal, and would keep it.
    /// </summary>
    internal bool TakeLookChange()
    {
        var (oldName, oldColor) = (_knownName, _knownColor);
        (_knownName, _knownColor) = (Name, Color);
        if (!ReferenceEquals(oldColor, _knownColor)) { OnPropertyChanged(nameof(Color)); }
        if (oldName == _knownName) { return false; }
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(FullName));
        return true;
    }

    /// <summary>
    /// True one time after the user changed the scale expression, or turned it on or off. The samples from before that are
    /// other numbers, possibly in another unit.
    /// </summary>
    internal bool TakeScaleChange()
    {
        var scale = _scale();
        if (scale == _knownScale) { return false; }
        _knownScale = scale;
        return true;
    }
}

/// <summary>The tools of the lab. The settings file has these names.</summary>
public enum LabTool
{
    Spectrum,
    Histogram,
    Capture,
}

/// <summary>A tool in the list of the phone.</summary>
public sealed record LabToolChoice(LabTool Tool, string Name, string Icon)
{
    public override string ToString() => Name;
}

/// <summary>
/// The panel of the signal lab: which signal, and which tool looks at it. The view calls
/// <see cref="Refresh"/> on a timer while the panel shows, and all the computation is on the worker
/// thread of <see cref="SignalLabEngine"/>.
/// </summary>
public sealed partial class SignalLabViewModel : ObservableObject, IDisposable
{
    private readonly SignalLabSettingsStore? _store;
    private IReadOnlyList<IChannel> _channels = [];

    /// <summary>The signal that the user chose. It can be off for a time, and comes back.</summary>
    private SignalKey? _chosen;
    private bool _isSyncing;

    /// <summary>False when the lab selected the signal: the one of the user went away, or came back.</summary>
    private bool _isSelectedByUser;

    /// <param name="engine">The engine that gets the samples of the app.</param>
    /// <param name="traces">The live graph, for the math channels.</param>
    /// <param name="store">Where the settings are kept, or null to keep nothing.</param>
    /// <param name="nowMs">A clock, for tests.</param>
    /// <param name="library">Where the captures are kept that the user keeps.</param>
    /// <param name="signaler">The sound and the notification of an alarm, or null for what the platform registered.</param>
    public SignalLabViewModel(
        SignalLabEngine engine, IMathTraces? traces = null, SignalLabSettingsStore? store = null, Func<long>? nowMs = null,
        CaptureLibrary? library = null, IAlarmSignaler? signaler = null)
    {
        Engine = engine;
        nowMs ??= () => Environment.TickCount64;
        var settings = store?.Load() ?? new SignalLabSettings();
        Math = new MathChannelsViewModel(engine, traces);
        Spectrum = new SpectrumViewModel(engine, settings, nowMs);
        Histogram = new HistogramViewModel(engine, settings, nowMs);
        Capture = new CaptureViewModel(engine, settings, nowMs, () => Signals, library ?? CaptureLibrary.CreateDefault());
        Alarms = new AlarmsViewModel(engine, Signals, signaling: new AlarmSignalsViewModel(signaler ?? AlarmSignaler.Current, nowMs));
        Tool = settings.Tool;
        IsOpen = settings.IsOpen;
        Math.Load(settings.Math);
        Alarms.Load(settings.Alarms);

        // After the load, which must not write the file again.
        _store = store;
        foreach (var tool in Tools) { tool.Changed += Save; }
        Math.Changed += () =>
        {
            SyncSignals();
            Save();
        };
        Math.Renamed += (last, next) =>
        {
            if (_chosen == last) { _chosen = next; }
            Alarms.Rename(last, next);
        };
        Math.AlarmsOf = Alarms.CountOf;
        Math.Deleted += Alarms.DeleteOf;
        Alarms.Changed += Save;
        Alarms.Signaling.Changed += Save;
        // This one can write it: the user took the permission for notifications away, and the system can say so at once.
        Alarms.Signaling.Load(settings.AlarmSound, settings.AlarmNotification);
    }

    public static IReadOnlyList<LabToolChoice> ToolChoices { get; } =
    [
        new(LabTool.Spectrum, "Spectrum", "mdi-chart-bell-curve"),
        new(LabTool.Histogram, "Histogram", "mdi-chart-histogram"),
        new(LabTool.Capture, "Triggered capture", "mdi-pulse"),
    ];

    public SignalLabEngine Engine { get; }

    public MathChannelsViewModel Math { get; }

    public SpectrumViewModel Spectrum { get; }

    public HistogramViewModel Histogram { get; }

    public CaptureViewModel Capture { get; }

    /// <summary>The alarms work also while the panel is closed.</summary>
    public AlarmsViewModel Alarms { get; }

    /// <summary>The analog channels that are on, and the math channels.</summary>
    public ObservableCollection<LabSignal> Signals { get; } = [];

    /// <summary>Whether the panel shows. A closed panel computes nothing.</summary>
    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSignal))]
    private LabSignal? _selectedSignal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTool), nameof(IsSpectrum), nameof(IsHistogram), nameof(IsCapture))]
    private LabTool _tool;

    public LabToolChoice SelectedTool
    {
        get => ToolChoices.First(c => c.Tool == Tool);
        set { if (value is not null) { Tool = value.Tool; } }
    }

    /// <summary>For the buttons that change the tool. A button that goes off changes nothing: another one goes on.</summary>
    public bool IsSpectrum { get => Tool == LabTool.Spectrum; set => Choose(LabTool.Spectrum, value); }

    public bool IsHistogram { get => Tool == LabTool.Histogram; set => Choose(LabTool.Histogram, value); }

    public bool IsCapture { get => Tool == LabTool.Capture; set => Choose(LabTool.Capture, value); }

    public bool HasSignal => SelectedSignal is not null;

    private LabToolViewModel[] Tools => [Spectrum, Histogram, Capture];

    private LabToolViewModel Current => Tool switch
    {
        LabTool.Histogram => Histogram,
        LabTool.Capture => Capture,
        _ => Spectrum,
    };

    /// <summary>The channels that are on now. The selection stays on its channel while that is one of them.</summary>
    public void SetChannels(IEnumerable<IChannel> channels)
    {
        _channels = [.. channels];
        Math.SetChannels(_channels);
    }

    /// <summary>The device with this serial number left the stream. The other ones go on.</summary>
    public void RemoveChannelsOf(string deviceSerial) =>
        SetChannels(_channels.Where(c => c.DeviceSerialNo != deviceSerial).ToList());

    private void SyncSignals()
    {
        // What the box and this method select now is not the choice of the user.
        _isSyncing = true;
        try
        {
            SyncSignalList();
        }
        finally
        {
            _isSyncing = false;
        }

        Alarms.Sync();
    }

    private void SyncSignalList()
    {
        var wanted = _channels.Where(c => c.IsAnalog).Select(c => new LabSignal(c))
            .Concat(Math.Channels.Where(m => m.Task is not null).Select(m => new LabSignal(m, m.Task!))).ToList();
        // One at a time, not a new list: the box that shows them would lose its selection, and with it the spectrum.
        for (var i = Signals.Count - 1; i >= 0; i--)
        {
            if (wanted.All(w => w.Source != Signals[i].Source)) { Signals.RemoveAt(i); }
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            var at = Signals.ToList().FindIndex(s => s.Source == wanted[i].Source);
            if (at < 0)
            {
                wanted[i].TakeLookChange();
                Signals.Insert(i, wanted[i]);
            }
            else if (at != i) { Signals.Move(at, i); }
        }

        NameDevices();

        if (Signals.FirstOrDefault(s => s.Identity == _chosen) is { } chosen) { SelectedSignal = chosen; }
        else if (SelectedSignal is null || !Signals.Contains(SelectedSignal)) { SelectedSignal = Signals.FirstOrDefault(); }
    }

    private void Save() => _store?.Save(new SignalLabSettings
    {
        IsOpen = IsOpen, Tool = Tool,
        Window = Spectrum.Window.Value, Length = Spectrum.Length.Value,
        Averaging = Spectrum.Averaging.Value.Mode, AverageFrames = Spectrum.Averaging.Value.Frames,
        IsDecibels = Spectrum.IsDecibels, IsLogFrequency = Spectrum.IsLogFrequency, IsOverTime = Spectrum.IsOverTime,
        SpectrumFromHz = Spectrum.FromHz, SpectrumToHz = Spectrum.ToHz,
        HistogramSeconds = Histogram.Span.Value,
        TriggerKind = Capture.Kind.Value, TriggerMode = Capture.Mode.Value,
        CaptureSamples = Capture.Samples.Value, PercentBefore = Capture.Before.Value,
        Math = [.. Math.Channels.Select(c => c.Definition)],
        Alarms = [.. Alarms.Alarms.Select(a => a.Definition)],
        AlarmSound = Alarms.Signaling.IsSoundOn, AlarmNotification = Alarms.Signaling.IsNotificationOn,
    });

    /// <summary>Takes the newest result of the worker thread. On the UI thread, while the panel shows.</summary>
    public void Refresh()
    {
        ForgetOldScales();
        TakeLooks();
        Current.Refresh();
    }

    /// <summary>What needs a look some times in a second during a stream, also while the panel is closed.</summary>
    public void RefreshAlways()
    {
        ForgetOldScales();
        TakeLooks();
        Math.Refresh();
        Alarms.CheckTasks();
    }

    /// <summary>
    /// Volts and scaled values of one channel must not be in one result, and a result must not get the unit of the other
    /// ones. So a new scale is a new start for the tools. An alarm and a formula go on: each looks at one value at a time.
    /// </summary>
    private void ForgetOldScales()
    {
        List<LabSignal> changed = [.. Signals.Where(s => s.TakeScaleChange())];
        if (changed.Count == 0) { return; }
        // The user can have used the channel in a formula.
        changed.AddRange(Signals.Where(s => s.Source is MathTask && changed.Exists(c => c.Key.DeviceSerial == s.Key.DeviceSerial)));
        foreach (var signal in changed) { Engine.Forget(signal.Key); }
        foreach (var tool in Tools) { tool.StartRun(); }
    }

    /// <summary>The names and the colours of the channels, as the user changed them.</summary>
    private void TakeLooks()
    {
        NameDevices();
        if (Signals.Count(signal => signal.TakeLookChange()) > 0) { Alarms.TakeNames(); }
    }

    /// <summary>The serial numbers of the devices that have a channel in <see cref="Signals"/>.</summary>
    private HashSet<string> _devices = [];

    /// <summary>Gives each channel its device while there is more than one. The user can change the name of a device too.</summary>
    private void NameDevices()
    {
        var serials = Signals.Select(s => s.Source).OfType<IChannel>().Select(c => c.DeviceSerialNo).ToHashSet();
        var hasMany = serials.Count > 1;
        var isChanged = !serials.SetEquals(_devices);
        _devices = serials;
        foreach (var signal in Signals)
        {
            var device = hasMany && signal.Source is IChannel channel ? LabelOf(channel) : default;
            if (signal.Device == device) { continue; }
            signal.Device = device;
            isChanged = true;
        }

        if (isChanged) { Alarms.TakeDevices(serials); }
    }

    /// <summary>The name that the device of a channel has on the other pages.</summary>
    internal static DeviceLabel LabelOf(IChannel channel) => channel is AbstractChannel { Owner: { } owner }
        ? DeviceLabels.InPieces(owner)
        : DeviceLabels.ForStored(channel.DeviceName, channel.DeviceSerialNo);

    /// <summary>The stream stopped.</summary>
    public void EndRun() => Alarms.EndRun();

    /// <summary>The stream starts, before its first sample. What the last stream left must not look like this one.</summary>
    public void StartRun()
    {
        Engine.StartRun();
        Alarms.StartRun();
        foreach (var tool in Tools) { tool.StartRun(); }
    }

    [RelayCommand]
    private void ToggleOpen() => IsOpen = !IsOpen;

    public void Dispose()
    {
        Alarms.Outputs.EndRun();
        Alarms.Outputs.StopAsking();
        foreach (var tool in Tools) { tool.Hide(); }
        Alarms.Signaling.CloseAll();
    }

    partial void OnIsOpenChanged(bool value)
    {
        ShowCurrent();
        Save();
    }

    partial void OnToolChanged(LabTool value)
    {
        ShowCurrent();
        Save();
    }

    partial void OnSelectedSignalChanged(LabSignal? value)
    {
        _isSelectedByUser = !_isSyncing;
        if (_isSelectedByUser && value is not null) { _chosen = value.Identity; }
        ShowCurrent();
    }

    private void Choose(LabTool tool, bool isChosen)
    {
        if (isChosen) { Tool = tool; }
    }

    private void ShowCurrent()
    {
        // The new one first: the engine forgets its samples when it has no task.
        if (IsOpen) { Current.Show(SelectedSignal, _isSelectedByUser); }
        foreach (var tool in Tools)
        {
            if (!IsOpen || tool != Current) { tool.Hide(); }
        }
    }
}
