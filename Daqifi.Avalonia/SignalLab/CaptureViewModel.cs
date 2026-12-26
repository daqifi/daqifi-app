using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.SignalLab.Analysis;
using OxyPlot;

namespace Daqifi.SignalLab;

/// <summary>Triggered capture of one signal: what to wait for, and the newest capture.</summary>
public sealed partial class CaptureViewModel : LabToolViewModel
{
    private readonly Func<IEnumerable<LabSignal>> _signals;
    private Capture? _readCapture;
    private (CaptureTrace Trace, DataPoint[] Points)? _measured;
    private bool _isHeldFromLastRun;

    /// <param name="signals">All the signals of the lab. A capture has the others too.</param>
    /// <param name="library">Where the user keeps captures.</param>
    /// <param name="export">Writes a capture to a file, for tests. It returns what went wrong, or null.</param>
    public CaptureViewModel(
        SignalLabEngine? engine, SignalLabSettings settings, Func<long> nowMs, Func<IEnumerable<LabSignal>> signals,
        CaptureLibrary library, Func<NamedCapture, Task<string?>>? export = null)
        : base(engine, nowMs)
    {
        _signals = signals;
        Kept = new KeptCapturesViewModel(library, this, export ?? CaptureExport.RunAsync);
        Cursors = new CursorsViewModel(CursorSources, secondsPerUnit: 1);
        _kind = KindChoices.FirstOrDefault(c => c.Value == settings.TriggerKind, KindChoices[0]);
        _mode = ModeChoices.FirstOrDefault(c => c.Value == settings.TriggerMode, ModeChoices[0]);
        _samples = SamplesChoices.FirstOrDefault(c => c.Value == settings.CaptureSamples, SamplesChoices[3]);
        _before = BeforeChoices.FirstOrDefault(c => c.Value == settings.PercentBefore, BeforeChoices[1]);
    }

    public static IReadOnlyList<LabChoice<TriggerKind>> KindChoices { get; } =
    [
        new(TriggerKind.Rising, "Rising edge", "The signal goes up through the level"),
        new(TriggerKind.Falling, "Falling edge", "The signal goes down through the level"),
        new(TriggerKind.Above, "Above the level", "The signal is above the level"),
        new(TriggerKind.Below, "Below the level", "The signal is below the level"),
    ];

    public static IReadOnlyList<LabChoice<TriggerMode>> ModeChoices { get; } =
    [
        new(TriggerMode.Auto, "Auto", "Shows the signal also when nothing triggers"),
        new(TriggerMode.Normal, "Normal", "Keeps the last capture until the next trigger"),
        new(TriggerMode.Single, "Single", "Takes one capture and stops"),
    ];

    public static IReadOnlyList<LabChoice<int>> SamplesChoices { get; } =
        [.. new[] { 100, 200, 500, 1000, 2000, 5000, 10000, 20000 }.Select(n => new LabChoice<int>(n, n.ToString("N0", CultureInfo.CurrentCulture)))];

    public static IReadOnlyList<LabChoice<int>> BeforeChoices { get; } =
        [.. new[] { 10, 25, 50, 75, 90 }.Select(n => new LabChoice<int>(n, $"{n} %"))];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary), nameof(Icon), nameof(KindHint))]
    private LabChoice<TriggerKind> _kind;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeHint))]
    private LabChoice<TriggerMode> _mode;

    /// <summary>How long a capture is.</summary>
    [ObservableProperty]
    private LabChoice<int> _samples;

    /// <summary>The part of the capture that is before the trigger, in percent.</summary>
    [ObservableProperty]
    private LabChoice<int> _before;

    /// <summary>The level of the trigger, or null for the middle of the signal. The plot sets it too, when the user drags the line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LevelText), nameof(Summary))]
    private double? _level;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HysteresisText))]
    private double? _hysteresis;

    /// <summary>The capture stays while this is true, so the user can look at it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(Status))]
    private bool _isHeld;

    /// <summary>The picture is one that the user kept, and not of this stream.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status))]
    private bool _isKept;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(Status))]
    private CaptureState? _state;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private Capture? _capture;

    /// <summary>The colours of the traces.</summary>
    [ObservableProperty]
    private IReadOnlyList<LabSignal> _traces = [];

    /// <summary>The colour and the unit of the signal in front. A kept capture has its own.</summary>
    [ObservableProperty]
    private IBrush? _sourceColor;

    [ObservableProperty]
    private string _sourceUnit = string.Empty;

    [ObservableProperty] private string _frequency = string.Empty;
    [ObservableProperty] private string _peakToPeak = string.Empty;
    [ObservableProperty] private string _rms = string.Empty;
    [ObservableProperty] private string _mean = string.Empty;
    [ObservableProperty] private string _minimum = string.Empty;
    [ObservableProperty] private string _maximum = string.Empty;
    [ObservableProperty] private string _duration = string.Empty;

    /// <summary>Two cursors on the capture.</summary>
    public CursorsViewModel Cursors { get; }

    /// <summary>The captures that the user keeps, and the export.</summary>
    public KeptCapturesViewModel Kept { get; }

    /// <summary>What the view shows now, for a file. Null when there is nothing.</summary>
    internal NamedCapture? Shown => Capture is { } capture ? NamedCapture.Of(capture, Traces) : null;

    public override bool HasResult => Capture is not null;

    public string KindHint => Kind.Hint;

    public string ModeHint => Mode.Hint;

    /// <summary>The trigger in some letters, for the button that opens its settings.</summary>
    public string Summary => Level is { } level ? LabFormat.Value(level, Unit) : "Auto level";

    public string Icon => Kind.Value switch
    {
        TriggerKind.Rising => "mdi-arrow-top-right",
        TriggerKind.Falling => "mdi-arrow-bottom-right",
        TriggerKind.Above => "mdi-arrow-collapse-up",
        _ => "mdi-arrow-collapse-down",
    };

    public string LevelText { get => Written(Level); set => Level = Read(value, Level); }

    public string HysteresisText { get => Written(Hysteresis); set => Hysteresis = Read(value, Hysteresis) is { } h ? Math.Abs(h) : null; }

    /// <summary>Whether a new capture can come. The button starts and stops it.</summary>
    public bool IsRunning => !IsHeld && State?.Status != CaptureStatus.Done;

    public string Status => IsKept ? "KEPT" : IsHeld ? "HELD" : State switch
    {
        null or { Status: CaptureStatus.Filling } => "FILLING",
        { Status: CaptureStatus.Done } => "DONE",
        { Status: CaptureStatus.Fired } => "TRIGGERED",
        { Newest.IsTriggered: true } when Mode.Value == TriggerMode.Auto => "TRIGGERED",
        _ when Mode.Value == TriggerMode.Auto => "NO TRIGGER",
        _ => "WAITING",
    };

    protected override string WhatItShows => "the captures";

    protected override bool IsPictureToKeep => IsHeld;

    /// <summary>A single capture is done: the user has it to look at, so it is held until the user goes on.</summary>
    protected override void OnSignalGone()
    {
        if (IsRecorded) { return; }
        if (State?.Status == CaptureStatus.Done) { IsHeld = true; }
        // The next samples are not the ones after it.
        if (IsHeld) { _isHeldFromLastRun = true; }
    }

    /// <summary>
    /// A picture that is held, or a single capture, says so and stays: the user keeps it to look at it.
    /// A picture that looks live goes with its stream.
    /// </summary>
    public override void StartRun()
    {
        _isHeldFromLastRun = IsHeld || State?.Status == CaptureStatus.Done;
        if (!_isHeldFromLastRun) { base.StartRun(); }
    }

    /// <summary>Stops, to look at a capture, or goes on. After a single capture it waits for the next one.</summary>
    [RelayCommand]
    private void ToggleRun()
    {
        if (IsRunning)
        {
            IsHeld = true;
            return;
        }

        IsHeld = false;
        // A capture of another time must not look like one of this stream.
        var isOld = _isHeldFromLastRun;
        IsKept = false;
        if (State?.Status == CaptureStatus.Done || isOld) { Restart(isNewRun: isOld); }
        _isHeldFromLastRun = false;
    }

    /// <summary>Shows a capture that the user kept. The button goes back to the stream.</summary>
    internal void ShowKept(NamedCapture kept)
    {
        // Also when the user deletes it now, and it is not a kept one any more.
        _isHeldFromLastRun = true;
        IsHeld = IsKept = true;
        Traces = [.. kept.Signals.Select(s => new LabSignal(s))];
        (SourceColor, SourceUnit) = (Traces[0].Color, Traces[0].Unit);
        Capture = kept.Capture;
        Measure(kept.Capture);
    }

    internal CaptureSettings Settings
    {
        get
        {
            var before = Samples.Value * Before.Value / 100;
            return new CaptureSettings(Kind.Value, Mode.Value, Level, Hysteresis, before, Samples.Value - before);
        }
    }

    protected override LabTask CreateTask(SignalKey key) => new CaptureTask(key, _signals().Select(s => s.Key), Settings);

    /// <summary>Goes back to the settings that the user had for a recording.</summary>
    /// <param name="withLevel">Also to the level, which is of one signal.</param>
    internal void Restore(RecordedLabState state, bool withLevel)
    {
        Kind = KindChoices.FirstOrDefault(c => c.Value == state.TriggerKind, Kind);
        Samples = SamplesChoices.FirstOrDefault(c => c.Value == state.CaptureSamples, Samples);
        Before = BeforeChoices.FirstOrDefault(c => c.Value == state.PercentBefore, Before);
        if (withLevel) { (Level, Hysteresis) = (state.TriggerLevel, state.TriggerHysteresis); }
    }

    /// <summary>Shows a capture of a recording, or <paramref name="message"/> when there is none.</summary>
    internal void ShowRecorded(Capture? capture, string message = "")
    {
        Message = message;
        if (capture is null)
        {
            Clear();
            return;
        }

        IsKept = false;
        Traces = [.. _signals()];
        (SourceColor, SourceUnit) = (Signal?.Color, Unit);
        Capture = capture;
        Measure(capture);
    }

    protected override bool Take(LabTask task, bool withNumbers)
    {
        if (IsHeld) { return false; }
        var captures = (CaptureTask)task;
        State = captures.State;
        // A channel went on or off, or got another name. A single capture that is done stays.
        if (State.Status != CaptureStatus.Done && !captures.IsOf(_signals().Select(s => s.Key)))
        {
            Restart();
            return false;
        }

        if (State.Newest is not { } newest)
        {
            Message = State.Status switch
            {
                CaptureStatus.Fired => "It has a trigger, and waits for the samples after it.",
                CaptureStatus.Armed when Mode.Value != TriggerMode.Auto => "It waits for a trigger.",
                _ when captures.HasSamples => $"A capture needs {Samples.Value.ToString("N0", CultureInfo.CurrentCulture)} samples.",
                _ => Message,
            };
            return false;
        }

        Traces = [.. _signals()];
        (SourceColor, SourceUnit) = (Signal!.Color, Unit);
        Capture = newest;
        if (!withNumbers || ReferenceEquals(newest, _readCapture)) { return false; }
        Measure(newest);
        return true;
    }

    private void Measure(Capture capture)
    {
        _readCapture = capture;
        var trace = capture.SourceTrace;
        var statistics = SampleStatistics.Of(trace.Values);
        // Nobody knows how many cycles were in a gap. And not the level of the trigger: the user can put that near the top of the signal.
        var whole = trace.WithoutGap();
        var frequency = CycleTiming.Frequency(trace.Seconds.AsSpan(whole), trace.Values.AsSpan(whole), (statistics.Minimum + statistics.Maximum) / 2, statistics.PeakToPeak / 5);
        Frequency = double.IsNaN(frequency) ? "—" : LabFormat.Frequency(frequency, frequency / 100);
        PeakToPeak = LabFormat.Value(statistics.PeakToPeak, SourceUnit);
        Rms = LabFormat.Value(statistics.Rms, SourceUnit);
        Mean = LabFormat.Value(statistics.Mean, SourceUnit);
        Minimum = LabFormat.Value(statistics.Minimum, SourceUnit);
        Maximum = LabFormat.Value(statistics.Maximum, SourceUnit);
        Duration = LabFormat.Seconds(trace.Seconds[^1] - trace.Seconds[0]);
    }

    protected override void Clear()
    {
        Capture = _readCapture = null;
        State = null;
        IsHeld = IsKept = _isHeldFromLastRun = false;
        Frequency = PeakToPeak = Rms = Mean = Minimum = Maximum = Duration = string.Empty;
    }

    partial void OnCaptureChanged(Capture? value) => Kept.OnShownChanged();

    partial void OnIsKeptChanged(bool value) => Kept.OnShownChanged();

    // A level is of one signal, so it is not kept. A recording is searched again with it.
    partial void OnLevelChanged(double? value) => RestartForLevel();

    partial void OnHysteresisChanged(double? value) => RestartForLevel();

    private void RestartForLevel()
    {
        if (IsRecorded) { Save(); }
        else { Restart(); }
    }

    partial void OnKindChanged(LabChoice<TriggerKind> value) => RestartAndSave();

    partial void OnModeChanged(LabChoice<TriggerMode> value) => RestartAndSave();

    partial void OnSamplesChanged(LabChoice<int> value) => RestartAndSave();

    partial void OnBeforeChanged(LabChoice<int> value) => RestartAndSave();

    /// <summary>A level belongs to one signal: 3 V on one channel means nothing on the next one.</summary>
    protected override void OnOtherSignal()
    {
        Level = null;
        Hysteresis = null;
    }

    private IReadOnlyList<CursorSource> CursorSources()
    {
        if (Capture is not { SourceTrace: var trace }) { return []; }
        if (!ReferenceEquals(trace, _measured?.Trace))
        {
            _measured = (trace, [.. trace.Seconds.Zip(trace.Values, (seconds, value) => new DataPoint(seconds, value))]);
        }

        var source = Traces.FirstOrDefault(s => s.Key == trace.Signal);
        return [new CursorSource(source?.Name ?? string.Empty, SourceColor ?? Brushes.White, SourceUnit, _measured.Value.Points)];
    }

    private static string Written(double? value) => value?.ToString("G6", CultureInfo.CurrentCulture) ?? string.Empty;

    /// <summary>The number in the box. An empty box means automatic, and a text that is no number changes nothing.</summary>
    private static double? Read(string? text, double? last)
    {
        if (string.IsNullOrWhiteSpace(text)) { return null; }
        return double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) && double.IsFinite(value) ? value : last;
    }
}
