using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>One line of the list of peaks.</summary>
/// <param name="Order">"×2" when it is the second harmonic of the largest one, or an empty text.</param>
public sealed record PeakLine(string Frequency, string Amplitude, string Order = "")
{
    /// <summary>The line of <paramref name="peak"/>. One that is too slow or too fast for the frame has a limit and no numbers.</summary>
    public static PeakLine Of(SpectrumPeak peak, SpectrumFrame frame, string unit) =>
        new(FrequencyOf(peak, frame), peak.IsMeasured ? LabFormat.Value(peak.Amplitude, unit) : "—", OrderOf(peak, frame));

    private static string OrderOf(SpectrumPeak peak, SpectrumFrame frame) =>
        frame.Harmonics?.Lines.FirstOrDefault(h => h.IsFound && Math.Abs(h.FrequencyHz - peak.FrequencyHz) < frame.BinWidthHz) is { Order: > 0 } harmonic
            ? $"×{harmonic.Order}"
            : string.Empty;

    public static string FrequencyOf(SpectrumPeak peak, SpectrumFrame frame) =>
        peak.IsTooSlow ? $"< {LabFormat.Frequency(frame.LowestHz, frame.BinWidthHz)}"
        : peak.IsTooFast ? $"> {LabFormat.Frequency(frame.HighestHz, frame.BinWidthHz)}"
        : LabFormat.Frequency(peak.FrequencyHz, frame.BinWidthHz);
}

/// <summary>The spectrum of one signal: how it is transformed, and the newest result.</summary>
public sealed partial class SpectrumViewModel : LabToolViewModel
{
    private readonly Func<long> _nowMs;
    private SpectrumFrame? _readFrame;
    private long _frameAt;

    public SpectrumViewModel(SignalLabEngine? engine, SignalLabSettings settings, Func<long> nowMs) : base(engine, nowMs)
    {
        _nowMs = nowMs;
        _window = WindowChoices.FirstOrDefault(c => c.Value == settings.Window, WindowChoices[0]);
        _length = LengthChoices.FirstOrDefault(c => c.Value == settings.Length, LengthChoices.First(c => c.Value == new SpectrumSettings().Length));
        _averaging = AveragingChoices.FirstOrDefault(c => c.Value == (settings.Averaging, settings.AverageFrames), AveragingChoices[0]);
        _isDecibels = settings.IsDecibels;
        _isLogFrequency = settings.IsLogFrequency;
        _isOverTime = settings.IsOverTime;
        (_fromHz, _toHz) = (settings.SpectrumFromHz, settings.SpectrumToHz);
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

    /// <summary>The largest peaks of <see cref="Frame"/>, the largest first.</summary>
    public ObservableCollection<PeakLine> Peaks { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowHint))]
    private LabChoice<WindowKind> _window;

    [ObservableProperty]
    private LabChoice<int> _length;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPeakHold))]
    private LabChoice<(SpectrumAveraging Mode, int Frames)> _averaging;

    /// <summary>Decibels, or volts from zero up.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewName), nameof(IsDecibelCurve), nameof(IsLinearCurve))]
    private bool _isDecibels;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Range))]
    private bool _isLogFrequency;

    /// <summary>The lowest frequency that shows, or null for the lowest one there is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Range), nameof(FromText), nameof(RangeHint))]
    private double? _fromHz;

    /// <summary>The highest frequency that shows, or null for half of the sample rate.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Range), nameof(ToText), nameof(RangeHint))]
    private double? _toHz;

    /// <summary>Shows how the spectrum changes with time, in place of the curve.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewName), nameof(IsDecibelCurve), nameof(IsLinearCurve))]
    private bool _isOverTime;

    /// <summary>The spectra of the last time, or of the part of a recording. The same object gets new columns with each <see cref="Frame"/>.</summary>
    [ObservableProperty]
    private Spectrogram? _overTime;

    /// <summary>The time that is 0 in <see cref="OverTime"/> of a recording. Null for live samples, where it is the newest one.</summary>
    [ObservableProperty]
    private long? _origin;

    /// <summary>The newest spectrum, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult), nameof(RangeHint))]
    private SpectrumFrame? _frame;

    /// <summary>How far the wait for the first full frame is, from 0 to 1.</summary>
    [ObservableProperty]
    private double _progress = 1;

    [ObservableProperty]
    private bool _isFilling;

    /// <summary>Samples are missing again and again, so the frame does not fill.</summary>
    [ObservableProperty]
    private bool _isLosingSamples;

    /// <summary>What the picture waits for, while <see cref="IsFilling"/>.</summary>
    [ObservableProperty]
    private string _fillText = string.Empty;

    /// <summary>The width of a bin and the time of a frame: what the length means at this sample rate.</summary>
    [ObservableProperty]
    private string _resolution = string.Empty;

    /// <summary>The RMS value of all that is not DC.</summary>
    [ObservableProperty]
    private string _acRms = string.Empty;

    [ObservableProperty]
    private string _dc = string.Empty;

    /// <summary>Total harmonic distortion of the largest peak, "&lt; 0.1 %" when it has no harmonic, or an empty text when the frame cannot tell.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPurity))]
    private string _thd = string.Empty;

    [ObservableProperty]
    private string _thdAndNoise = string.Empty;

    [ObservableProperty]
    private string _signalToNoise = string.Empty;

    public bool HasPurity => Thd.Length > 0;

    /// <summary>What to do when a part of the signal is too slow or too fast for the frame, or an empty text.</summary>
    [ObservableProperty]
    private string _slowHint = string.Empty;

    /// <summary>One of the three ways to show it, for the buttons of a computer.</summary>
    public bool IsDecibelCurve
    {
        get => !IsOverTime && IsDecibels;
        set { if (value) { (IsOverTime, IsDecibels) = (false, true); } }
    }

    public bool IsLinearCurve
    {
        get => !IsOverTime && !IsDecibels;
        set { if (value) { (IsOverTime, IsDecibels) = (false, false); } }
    }

    /// <summary>The name of the way that shows now, for the phone's one button.</summary>
    public string ViewName => IsOverTime ? "TIME" : IsDecibels ? "dB" : "LINEAR";

    public override bool HasResult => Frame is not null;

    public string WindowHint => Window.Hint;

    /// <summary>The frequencies that show. The numbers and the peaks are of all of them.</summary>
    public FrequencyRange Range => new(FromHz, ToHz, IsLogFrequency);

    public string FromText { get => TextOf(FromHz); set => FromHz = ReadHz(value, FromHz); }

    public string ToText { get => TextOf(ToHz); set => ToHz = ReadHz(value, ToHz); }

    /// <summary>Why all the frequencies show and not those in the two boxes, or an empty text.</summary>
    public string RangeHint => FromHz >= ToHz ? "The first number must be lower than the second one. All frequencies show."
        : Frame is { } frame && Range.IsOutside(frame.MaximumHz)
            ? $"At this sample rate there is nothing above {LabFormat.Rate(frame.MaximumHz)}. All frequencies show."
            : string.Empty;

    protected override string WhatItShows => "the spectrum";

    [RelayCommand]
    private void NextView()
    {
        if (IsDecibelCurve) { IsLinearCurve = true; }
        else if (IsLinearCurve) { IsOverTime = true; }
        else { IsDecibelCurve = true; }
    }

    /// <summary>For a recording, which has all its frames at once: their highest values, and not their mean.</summary>
    public bool IsPeakHold
    {
        get => Averaging.Value.Mode == SpectrumAveraging.PeakHold;
        set => Averaging = value ? AveragingChoices[^1] : AveragingChoices[0];
    }

    internal SpectrumSettings Settings => new(Length.Value, Window.Value, Averaging.Value.Mode, Averaging.Value.Frames);

    /// <summary>Goes back to the settings that the user had for a recording.</summary>
    internal void Restore(RecordedLabState state)
    {
        Window = WindowChoices.FirstOrDefault(c => c.Value == state.Window, Window);
        Length = LengthChoices.FirstOrDefault(c => c.Value == state.Length, Length);
        IsPeakHold = state.IsPeakHold;
        IsDecibels = state.IsDecibels;
        IsLogFrequency = state.IsLogFrequency;
        IsOverTime = state.IsOverTime;
        (FromHz, ToHz) = (state.SpectrumFromHz, state.SpectrumToHz);
    }

    /// <summary>Shows the spectrum of a recording, or <paramref name="message"/> when there is none.</summary>
    internal void ShowRecorded(SpectrumFrame? frame, string message = "", Spectrogram? overTime = null, long? origin = null)
    {
        Message = message;
        if (frame is null)
        {
            Clear();
            return;
        }

        (OverTime, Origin) = (overTime, origin);
        Frame = frame;
        ShowNumbers(frame);
    }

    protected override LabTask CreateTask(SignalKey key) => new SpectrumTask(key, Settings, Range);

    protected override bool Take(LabTask task, bool withNumbers)
    {
        var state = ((SpectrumTask)task).State;
        Progress = state.Needed == 0 ? 1 : (double)state.Collected / state.Needed;
        IsLosingSamples = state.Loss.IsRepeated;
        // With no picture, the message in its place says that samples are missing.
        IsFilling = state.IsFilling && state.Collected > 0 && !(IsLosingSamples && !HasResult);
        if (state.Frame is not null && !ReferenceEquals(state.Frame, Frame)) { _frameAt = _nowMs(); }
        var age = (_nowMs() - _frameAt) / 1000;
        FillText = !IsLosingSamples ? "Collecting samples"
            : age > 0 && HasResult ? $"Samples are missing · this picture is {age} s old"
            : "Samples are missing";
        // A task that has no frame yet must not take away the picture that the last one left.
        if (state.Frame is null)
        {
            // At a low rate the first picture takes minutes.
            if (state.Collected > 0)
            {
                Message = IsLosingSamples
                    ? $"{LossText(state.Loss.Share)}, and the spectrum needs {SpectrumTask.ShortestFrame} in a row. Try USB, a lower rate or fewer channels."
                    : $"The spectrum needs {SpectrumTask.ShortestFrame} samples. It has {state.Collected.ToString("N0", CultureInfo.CurrentCulture)}.";
            }

            return false;
        }

        OverTime = ((SpectrumTask)task).OverTime;
        Frame = state.Frame;
        if (!withNumbers || ReferenceEquals(Frame, _readFrame)) { return false; }
        ShowNumbers(state.Frame);
        return true;
    }

    private static string LossText(double? share) => share switch
    {
        null => "Samples are missing again and again",
        < 0.1 => $"About 1 in {(1 / share.Value).ToString("N0", CultureInfo.CurrentCulture)} samples is missing",
        _ => $"About {Math.Min(99, Math.Round(share.Value * 100))} % of the samples are missing",
    };

    protected override void Clear()
    {
        Frame = _readFrame = null;
        OverTime = null;
        IsFilling = IsLosingSamples = false;
        Peaks.Clear();
        Resolution = AcRms = Dc = SlowHint = Thd = ThdAndNoise = SignalToNoise = string.Empty;
    }

    partial void OnWindowChanged(LabChoice<WindowKind> value) => RestartAndSave();

    partial void OnLengthChanged(LabChoice<int> value) => RestartAndSave();

    partial void OnAveragingChanged(LabChoice<(SpectrumAveraging Mode, int Frames)> value) => RestartAndSave();

    partial void OnIsDecibelsChanged(bool value) => Save();

    partial void OnIsLogFrequencyChanged(bool value) => Save();

    partial void OnIsOverTimeChanged(bool value) => Save();

    partial void OnFromHzChanged(double? value) => RestartAndSave();

    partial void OnToHzChanged(double? value) => RestartAndSave();

    private static string TextOf(double? hz) => hz?.ToString("G6", CultureInfo.CurrentCulture) ?? string.Empty;

    /// <summary>The number in a box. An empty box, or 0, is the end of the axis.</summary>
    private static double? ReadHz(string? text, double? last) => LimitsViewModel.Read(text, last) is > 0 and var hz ? hz : null;

    private void ShowNumbers(SpectrumFrame frame)
    {
        _readFrame = frame;
        var seconds = 2 * (frame.Power.Count - 1) / frame.SampleRateHz;
        Resolution = $"{LabFormat.Frequency(frame.BinWidthHz, frame.BinWidthHz)} · {LabFormat.Seconds(seconds)}";
        var acRms = frame.AcRms;
        var slowRms = frame.Peaks.Where(p => p.IsTooSlow).Select(p => p.Rms).DefaultIfEmpty().Max();
        var fastRms = frame.Peaks.Where(p => p.IsTooFast).Select(p => p.Rms).DefaultIfEmpty().Max();
        AcRms = LabFormat.Value(acRms, Unit, doubt: (slowRms * slowRms + fastRms * fastRms) / acRms);
        Dc = LabFormat.Value(frame.Dc, Unit, doubt: slowRms);
        SlowHint = slowRms > 0 ? $"Use more samples in a frame to measure what is below {LabFormat.Frequency(frame.LowestHz, frame.BinWidthHz)}."
            : fastRms > 0 ? $"Use more samples in a frame to measure what is above {LabFormat.Frequency(frame.HighestHz, frame.BinWidthHz)}."
            : string.Empty;
        var harmonics = frame.Harmonics;
        ThdAndNoise = LabFormat.Percent(harmonics?.ThdAndNoise);
        SignalToNoise = LabFormat.Decibels(harmonics?.SignalToNoise);
        Thd = harmonics is { HasFound: false, Lines.Count: > 0 } ? $"< {LabFormat.Percent(Math.Max(harmonics.Thd, 1e-6), digits: 2)}" : LabFormat.Percent(harmonics?.Thd);
        for (var i = 0; i < frame.Peaks.Count; i++)
        {
            var line = PeakLine.Of(frame.Peaks[i], frame, Unit);
            if (i == Peaks.Count) { Peaks.Add(line); }
            else if (Peaks[i] != line) { Peaks[i] = line; }
        }

        while (Peaks.Count > frame.Peaks.Count) { Peaks.RemoveAt(Peaks.Count - 1); }
    }
}
