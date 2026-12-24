using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Channel;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>One choice of a list, with the text that the user sees and a line that says what it is for.</summary>
public sealed record LabChoice<T>(T Value, string Label, string Hint = "")
{
    public override string ToString() => Label;
}

/// <summary>A signal that the lab can show: a live analog channel.</summary>
public sealed class LabSignal(IChannel channel)
{
    public IChannel Channel { get; } = channel;

    /// <summary>The key of its samples. It can change at the start of a run, after the user gave the channel a new name.</summary>
    public SignalKey Key => SignalKey.Of(Channel);

    public string Name => Channel.Name;

    public IBrush Color => Channel.ChannelColorBrush;

    /// <summary>Volts, or nothing when a scale expression makes something else of them.</summary>
    public string Unit => Channel.AppliesScaling ? string.Empty : "V";
}

/// <summary>One line of the list of peaks.</summary>
public sealed record PeakLine(string Frequency, string Amplitude)
{
    /// <summary>The line of <paramref name="peak"/>. One that is too slow for the frame has a limit and no numbers.</summary>
    public static PeakLine Of(SpectrumPeak peak, SpectrumFrame frame, string unit) => peak.IsTooSlow
        ? new PeakLine(FrequencyOf(peak, frame), "—")
        : new PeakLine(FrequencyOf(peak, frame), LabFormat.Value(peak.Amplitude, unit));

    public static string FrequencyOf(SpectrumPeak peak, SpectrumFrame frame) => peak.IsTooSlow
        ? $"< {LabFormat.Frequency(frame.LowestHz, frame.BinWidthHz)}"
        : LabFormat.Frequency(peak.FrequencyHz, frame.BinWidthHz);
}

/// <summary>
/// The spectrum panel: which signal, how it is transformed, and the newest result. The view calls
/// <see cref="Refresh"/> on a timer while the panel shows, and all the computation is on the worker
/// thread of <see cref="SignalLabEngine"/>.
/// </summary>
public sealed partial class SignalLabViewModel : ObservableObject, IDisposable
{
    /// <summary>The time between two changes of the numbers, so the user can read them.</summary>
    internal const long ReadoutIntervalMs = 200;

    private readonly Func<long> _nowMs;
    private SpectrumTask? _spectrum;
    private SpectrumFrame? _readFrame;
    private long _nextReadoutAt;

    public SignalLabViewModel(SignalLabEngine engine, Func<long>? nowMs = null)
    {
        Engine = engine;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    public static IReadOnlyList<LabChoice<WindowKind>> WindowChoices { get; } =
    [
        new(WindowKind.Hann, "Hann", "Good for most signals"),
        new(WindowKind.BlackmanHarris, "Blackman-Harris", "Finds a small tone next to a large one"),
        new(WindowKind.FlatTop, "Flat top", "Most exact amplitude"),
        new(WindowKind.Rectangular, "Rectangular", "No window"),
    ];

    public static IReadOnlyList<LabChoice<int>> LengthChoices { get; } =
        [.. SpectrumSettings.Lengths.Select(n => new LabChoice<int>(n, n.ToString("N0", CultureInfo.CurrentCulture)))];

    public static IReadOnlyList<LabChoice<(SpectrumAveraging Mode, int Frames)>> AveragingChoices { get; } =
    [
        new((SpectrumAveraging.None, 1), "Off"),
        new((SpectrumAveraging.Average, 4), "4 frames"),
        new((SpectrumAveraging.Average, 16), "16 frames"),
        new((SpectrumAveraging.Average, 64), "64 frames"),
        new((SpectrumAveraging.PeakHold, 1), "Peak hold"),
    ];

    public SignalLabEngine Engine { get; }

    /// <summary>The analog channels that are on.</summary>
    public ObservableCollection<LabSignal> Signals { get; } = [];

    /// <summary>The largest peaks of <see cref="Frame"/>, the largest first.</summary>
    public ObservableCollection<PeakLine> Peaks { get; } = [];

    /// <summary>Whether the panel shows. A closed panel computes nothing.</summary>
    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSignal))]
    private LabSignal? _selectedSignal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowHint))]
    private LabChoice<WindowKind> _window = WindowChoices[0];

    [ObservableProperty]
    private LabChoice<int> _length = LengthChoices.First(c => c.Value == new SpectrumSettings().Length);

    [ObservableProperty]
    private LabChoice<(SpectrumAveraging Mode, int Frames)> _averaging = AveragingChoices[0];

    /// <summary>Decibels, or volts from zero up.</summary>
    [ObservableProperty]
    private bool _isDecibels = true;

    [ObservableProperty]
    private bool _isLogFrequency;

    /// <summary>The newest spectrum, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFrame))]
    private SpectrumFrame? _frame;

    /// <summary>What the panel says in place of a spectrum.</summary>
    [ObservableProperty]
    private string _message = string.Empty;

    /// <summary>How far the wait for the first full frame is, from 0 to 1.</summary>
    [ObservableProperty]
    private double _progress = 1;

    [ObservableProperty]
    private bool _isFilling;

    /// <summary>The width of a bin and the time of a frame: what the length means at this sample rate.</summary>
    [ObservableProperty]
    private string _resolution = string.Empty;

    /// <summary>The RMS value of all that is not DC.</summary>
    [ObservableProperty]
    private string _acRms = string.Empty;

    [ObservableProperty]
    private string _dc = string.Empty;

    /// <summary>What to do when a part of the signal is too slow for the frame, or an empty text.</summary>
    [ObservableProperty]
    private string _slowHint = string.Empty;

    public bool HasSignal => SelectedSignal is not null;

    public bool HasFrame => Frame is not null;

    public string WindowHint => Window.Hint;

    /// <summary>The channels that are on now. The selection stays on its channel while that is one of them.</summary>
    public void SetChannels(IEnumerable<IChannel> channels)
    {
        var analog = channels.Where(c => c.IsAnalog).ToList();
        if (analog.SequenceEqual(Signals.Select(s => s.Channel))) { return; }
        var selected = SelectedSignal?.Channel;
        var signals = analog.Select(c => new LabSignal(c)).ToList();
        Signals.Clear();
        foreach (var signal in signals) { Signals.Add(signal); }
        SelectedSignal = signals.FirstOrDefault(s => ReferenceEquals(s.Channel, selected)) ?? signals.FirstOrDefault();
    }

    /// <summary>Takes the newest result of the worker thread. On the UI thread, while the panel shows.</summary>
    public void Refresh()
    {
        if (_spectrum is null || SelectedSignal is null) { return; }
        if (_spectrum.Signal != SelectedSignal.Key)
        {
            Restart();
            return;
        }

        var state = _spectrum.State;
        IsFilling = state.IsFilling && state.Collected > 0;
        Progress = state.Needed == 0 ? 1 : (double)state.Collected / state.Needed;
        Frame = state.Frame;
        // At a low rate the first picture takes minutes.
        if (Frame is null && state.Collected > 0)
        {
            Message = $"The spectrum needs {SpectrumTask.ShortestFrame} samples. It has {state.Collected.ToString("N0", CultureInfo.CurrentCulture)}.";
        }

        var now = _nowMs();
        if (now < _nextReadoutAt || ReferenceEquals(Frame, _readFrame)) { return; }
        _nextReadoutAt = now + ReadoutIntervalMs;
        ShowNumbers(state.Frame);
    }

    /// <summary>The stream starts, before its first sample. What the last stream left must not look like this one.</summary>
    public void StartRun()
    {
        Engine.StartRun();
        Restart(isNewRun: true);
    }

    [RelayCommand]
    private void ToggleOpen() => IsOpen = !IsOpen;

    public void Dispose()
    {
        if (_spectrum is not null) { Engine.Remove(_spectrum); }
        _spectrum = null;
    }

    partial void OnIsOpenChanged(bool value) => Restart();

    partial void OnSelectedSignalChanged(LabSignal? value) => Restart();

    partial void OnWindowChanged(LabChoice<WindowKind> value) => Restart();

    partial void OnLengthChanged(LabChoice<int> value) => Restart();

    partial void OnAveragingChanged(LabChoice<(SpectrumAveraging Mode, int Frames)> value) => Restart();

    private void Restart(bool isNewRun = false)
    {
        var old = _spectrum;
        _spectrum = null;
        var sameSignal = old is not null && old.Signal == SelectedSignal?.Key;
        if (IsOpen && SelectedSignal is { } signal)
        {
            _spectrum = new SpectrumTask(signal.Key,
                new SpectrumSettings(Length.Value, Window.Value, Averaging.Value.Mode, Averaging.Value.Frames));
            Engine.Add(_spectrum);
        }

        // After the add: the engine forgets its samples when it has no task.
        if (old is not null) { Engine.Remove(old); }
        _nextReadoutAt = 0;
        Message = SelectedSignal is null ? "Turn on an analog channel to see its spectrum." : "Start the stream to see the spectrum.";
        // Another window or length of the same signal: the old picture stays until the new one is there.
        if (sameSignal && _spectrum is not null && !isNewRun) { return; }
        Frame = null;
        IsFilling = false;
        ShowNumbers(null);
    }

    private void ShowNumbers(SpectrumFrame? frame)
    {
        _readFrame = frame;
        var unit = SelectedSignal?.Unit ?? string.Empty;
        if (frame is null)
        {
            Peaks.Clear();
            Resolution = AcRms = Dc = SlowHint = string.Empty;
            return;
        }

        var seconds = 2 * (frame.Power.Count - 1) / frame.SampleRateHz;
        Resolution = $"{LabFormat.Frequency(frame.BinWidthHz, frame.BinWidthHz)} · {LabFormat.Seconds(seconds)}";
        var acRms = frame.BandRms(frame.BinWidthHz, frame.MaximumHz);
        var slowRms = frame.Peaks.Where(p => p.IsTooSlow).Select(p => p.Rms).DefaultIfEmpty().Max();
        AcRms = LabFormat.Value(acRms, unit, doubt: slowRms * slowRms / acRms);
        Dc = LabFormat.Value(frame.Dc, unit, doubt: slowRms);
        SlowHint = slowRms > 0 ? $"Use a longer length to measure what is below {LabFormat.Frequency(frame.LowestHz, frame.BinWidthHz)}." : string.Empty;
        for (var i = 0; i < frame.Peaks.Count; i++)
        {
            var line = PeakLine.Of(frame.Peaks[i], frame, unit);
            if (i == Peaks.Count) { Peaks.Add(line); }
            else if (Peaks[i] != line) { Peaks[i] = line; }
        }

        while (Peaks.Count > frame.Peaks.Count) { Peaks.RemoveAt(Peaks.Count - 1); }
    }
}
