using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>The tools of the lab for a recording. The settings file has these names.</summary>
public enum RecordedTool
{
    Spectrum,
    Histogram,
    Capture,
    Limits,
    Test,
    Bands,
    Peaks,
}

/// <summary>A tool in the list of the phone.</summary>
public sealed record RecordedToolChoice(RecordedTool Tool, string Name, string Icon)
{
    public override string ToString() => Name;
}

/// <summary>
/// The spectrum, the histogram and the triggers of the part of a recording that the plot shows, or that is between the
/// cursors. It reads each sample of that part, not the points of the plot: a plot of a long recording has
/// only some of them, and a spectrum of those is wrong.
/// </summary>
public sealed partial class RecordedLabViewModel : ObservableObject
{
    /// <summary>
    /// The most samples that stay in the memory: 70 minutes at 1 kHz, in 67 MB. The spectrum of more samples reads them again
    /// for another setting. The histogram has the first ones only.
    /// </summary>
    internal const int MostSamples = 1 << 22;

    /// <summary>The columns of the spectrum over time: more than most plots have pixels for would only cost time.</summary>
    private const int ColumnsOverTime = 600;

    /// <summary>The wait before a read, so that a drag of a cursor makes one read and not one for each step.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(120);

    private readonly Action<Action> _post;
    private IRecording? _recording;
    private (long From, long To) _part;
    private CancellationTokenSource? _work;
    private LastResults _last = new();

    /// <summary>One signal in one part of a recording.</summary>
    private sealed record Part(IRecording Recording, SignalKey Signal, long From, long To)
    {
        /// <summary>Null when the recording is not there any more.</summary>
        public RecordedPart? Read(CancellationToken cancellationToken) => RecordedPart.Read(Recording, Signal, From, To, MostSamples, cancellationToken);
    }

    /// <summary>The last result of each tool in the recording that shows. What a result depends on is its key.</summary>
    private sealed class LastResults
    {
        public Last<Part, RecordedPart> Samples { get; } = new();

        public Last<(Part, SpectrumSettings), (RecordedSpectrum Spectrum, FrequencyRange Range)> Spectrum { get; } = new();

        /// <summary>No bands or no peaks: no frame fits between the gaps.</summary>
        public Last<(Part, BandChoice), (SampleParts Samples, RecordedBands? Bands)> Bands { get; } = new();

        public Last<(Part, SpectrumSettings), (SampleParts Samples, PeakTracks? Peaks)> Peaks { get; } = new();

        public Last<(Part, SpectrumSettings, ComparedPart, long Origin), (PeakTracks? Peaks, string Note)> Earlier { get; } = new();

        /// <summary>What the last search for triggers read, so that a drag of the level reads the samples one time and not two times.</summary>
        public Last<Part, RecordedStatistics> Statistics { get; } = new();

        public Last<(Part, LimitSettings), RecordedLimits> Limits { get; } = new();

        public Last<(IRecording, LimitSet), RecordedTest> Test { get; } = new();
    }

    /// <summary>One result and its key, so that the same question again needs no work.</summary>
    private sealed class Last<TKey, TResult> where TKey : notnull
    {
        private (TKey Key, TResult Result)? _kept;

        public bool TryGet(TKey key, [MaybeNullWhen(false)] out TResult result)
        {
            var isSame = _kept is { } kept && EqualityComparer<TKey>.Default.Equals(kept.Key, key);
            result = isSame ? _kept!.Value.Result : default;
            return isSame;
        }

        public void Keep(TKey key, TResult result) => _kept = (key, result);

        public void ForgetIf(Predicate<TResult> isTooMuch)
        {
            if (_kept is { } kept && isTooMuch(kept.Result)) { _kept = null; }
        }
    }

    /// <param name="post">Runs an action on the UI thread, for tests. The default is the dispatcher.</param>
    /// <param name="library">Where the captures are kept that the user keeps.</param>
    /// <param name="alarmOf">The alarm that a signal has in the live graph.</param>
    /// <param name="store">What the lab showed for each recording.</param>
    /// <param name="tests">The tests of the user.</param>
    public RecordedLabViewModel(
        Action<Action>? post = null, CaptureLibrary? library = null, Func<SignalKey, AlarmDefinition?>? alarmOf = null, RecordedLabStore? store = null,
        LimitSetStore? tests = null)
    {
        _store = store ?? RecordedLabStore.CreateDefault();
        _post = post ?? (action => Dispatcher.UIThread.Post(action));
        Spectrum = new SpectrumViewModel(null, new SignalLabSettings(), static () => 0);
        Histogram = new HistogramViewModel(null, new SignalLabSettings(), static () => 0);
        Capture = new CaptureViewModel(null, new SignalLabSettings(), static () => 0, () => Signals, library ?? CaptureLibrary.CreateDefault());
        Spectrum.Changed += Compute;
        Bands.Changed += Compute;
        Peaks = new PeaksViewModel(Spectrum);
        Peaks.Changed += Compute;
        Capture.Changed += Compute;
        Limits = new LimitsViewModel(alarmOf ?? KeptAlarmOf);
        Limits.Changed += Compute;
        Limits.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Limits.Selected)) { MarkLimit(); }
        };
        Test = new TestViewModel(tests ?? LimitSetStore.CreateDefault());
        Test.Changed += Compute;
        Test.FailureChosen += MarkFailure;
    }

    public static IReadOnlyList<RecordedToolChoice> ToolChoices { get; } =
    [
        new(RecordedTool.Spectrum, "Spectrum", "mdi-chart-bell-curve"),
        new(RecordedTool.Bands, "Frequency bands", "mdi-chart-bar"),
        new(RecordedTool.Peaks, "Peaks over time", "mdi-chart-timeline-variant"),
        new(RecordedTool.Histogram, "Histogram", "mdi-chart-histogram"),
        new(RecordedTool.Capture, "Triggered capture", "mdi-pulse"),
        new(RecordedTool.Limits, "Limits", "mdi-format-vertical-align-top"),
        new(RecordedTool.Test, "Test", "mdi-clipboard-check-outline"),
    ];

    public SpectrumViewModel Spectrum { get; }

    public BandsViewModel Bands { get; } = new();

    public PeaksViewModel Peaks { get; }

    public HistogramViewModel Histogram { get; }

    public CaptureViewModel Capture { get; }

    public LimitsViewModel Limits { get; }

    public TestViewModel Test { get; }

    /// <summary>The analog channels of the recording.</summary>
    public ObservableCollection<LabSignal> Signals { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSignal))]
    private LabSignal? _selectedSignal;

    /// <summary>Whether the panel shows. A closed panel reads nothing.</summary>
    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTool), nameof(IsSpectrum), nameof(IsBands), nameof(IsPeaks), nameof(IsHistogram), nameof(IsCapture), nameof(IsLimits), nameof(IsTest), nameof(HasPlace), nameof(HasBoxes))]
    private RecordedTool _tool;

    public RecordedToolChoice SelectedTool
    {
        get => ToolChoices.First(c => c.Tool == Tool);
        set { if (value is not null) { Tool = value.Tool; } }
    }

    /// <summary>It reads the samples now. The last picture stays.</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>What the picture is made from: the samples, and the time that they take.</summary>
    [ObservableProperty]
    private string _range = string.Empty;

    /// <summary>What the user must know of <see cref="Range"/>, or an empty text.</summary>
    [ObservableProperty]
    private string _rangeHint = string.Empty;

    /// <summary>What part of <see cref="Range"/> the picture does not have, or an empty text. It is always in view.</summary>
    [ObservableProperty]
    private string _warning = string.Empty;

    public bool HasSignal => SelectedSignal is not null;

    /// <summary>For the buttons that change the tool. A button that goes off changes nothing: another one goes on.</summary>
    public bool IsSpectrum { get => Tool == RecordedTool.Spectrum; set => Choose(RecordedTool.Spectrum, value); }

    public bool IsBands { get => Tool == RecordedTool.Bands; set => Choose(RecordedTool.Bands, value); }

    public bool IsPeaks { get => Tool == RecordedTool.Peaks; set => Choose(RecordedTool.Peaks, value); }

    public bool IsHistogram { get => Tool == RecordedTool.Histogram; set => Choose(RecordedTool.Histogram, value); }

    public bool IsCapture { get => Tool == RecordedTool.Capture; set => Choose(RecordedTool.Capture, value); }

    public bool IsLimits { get => Tool == RecordedTool.Limits; set => Choose(RecordedTool.Limits, value); }

    public bool IsTest { get => Tool == RecordedTool.Test; set => Choose(RecordedTool.Test, value); }

    /// <summary>Whether the tool shows a detail of one place of the plot.</summary>
    public bool HasPlace => IsCapture || IsLimits || IsTest;

    /// <summary>The user types numbers into this tool, so on the phone it needs the room above the keyboard.</summary>
    public bool HasBoxes => IsLimits || IsTest;

    /// <summary>The place that the tool shows a detail of, on the time axis of the plot in milliseconds. NaN when there is none.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShowOnPlotCommand))]
    private double _markerAt = double.NaN;

    /// <summary>Where it ends, when it is a time and not a moment. NaN when not.</summary>
    [ObservableProperty]
    private double _markerTo = double.NaN;

    /// <summary>The time of 0 on the time axis of the plot.</summary>
    private long _origin;

    /// <summary>The channel that the user looked at. Between two recordings there is a moment with no recording.</summary>
    private SignalKey? _wanted;

    /// <summary>The work that runs now, for tests.</summary>
    internal Task Work { get; private set; } = Task.CompletedTask;

    /// <summary>The plot shows another recording, or none.</summary>
    public void SetRecording(IRecording? recording, IEnumerable<LabSignal> signals)
    {
        Stop();
        KeepNow();
        _wanted = SelectedSignal?.Identity ?? _wanted;
        _recording = recording;
        _last = new LastResults();
        Test.ShowNothing(string.Empty);
        ForgetTriggers();
        _part = default;
        Signals.Clear();
        foreach (var signal in signals) { Signals.Add(signal); }
        // The user compares recordings, so the channel stays when the next one has it too.
        SelectedSignal = Signals.FirstOrDefault(s => s.Identity == _wanted) ?? Signals.FirstOrDefault();
        if (recording is not null && SelectedSignal is not null) { Restore(recording); }
    }

    /// <summary>The analog channels of a plot. A digital input has no spectrum that says something.</summary>
    public static IEnumerable<LabSignal> SignalsOf(IEnumerable<LoggedSeriesLegendItem> channels) => channels
        .Where(item => item.ActualSeries.YAxisKey == PlotModelFactory.ANALOG_AXIS_KEY)
        .Select(item => new LabSignal(
            new SignalKey(item.DeviceSerialNo, item.ChannelName), CursorSource.BrushOf(item.SeriesColor), item.Unit ?? string.Empty)
        {
            Device = item.NamesDevice ? item.DeviceParts : default
        });

    /// <summary>The part of the recording to look at, on the time axis of its plot: milliseconds after <paramref name="first"/>.</summary>
    public void SetRange(DateTime first, double from, double to)
    {
        if (!double.IsFinite(from) || !double.IsFinite(to)) { return; }
        _origin = first.Ticks;
        // Nothing is before the first sample, and a wide empty view must not go past the last time there is.
        var most = (DateTime.MaxValue - first).TotalMilliseconds;
        SetRange(TicksAt(from), TicksAt(to));

        long TicksAt(double x) => first.Ticks + (long)Math.Round(Math.Clamp(x, 0, most) * TimeSpan.TicksPerMillisecond);
    }

    /// <summary>The part of the recording to look at.</summary>
    public void SetRange(long fromTicks, long toTicks)
    {
        if (_part == (fromTicks, toTicks)) { return; }
        _part = (fromTicks, toTicks);
        Compute();
    }

    [RelayCommand]
    private void ToggleOpen() => IsOpen = !IsOpen;

    /// <summary>
    /// Closes the lab and leaves its mark on the plot. On a phone the lab is in the place of the plot. The part of the plot stays,
    /// so the lab has the same table when the user opens it again.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasMarker))]
    private void ShowOnPlot()
    {
        var (at, to) = (MarkerAt, MarkerTo);
        IsOpen = false;
        (MarkerAt, MarkerTo) = (at, to);
    }

    private bool HasMarker => double.IsFinite(MarkerAt);

    partial void OnIsOpenChanged(bool value)
    {
        if (!value)
        {
            Unmark();
            KeepNow();
            // The user often comes back to the lab, but not so often that this much memory can wait for that.
            _last.Samples.ForgetIf(static samples => samples.Parts.Count > MostSamples / 4);
        }

        Compute();
    }

    partial void OnToolChanged(RecordedTool value)
    {
        Range = RangeHint = Warning = string.Empty;
        Unmark();
        Compute();
    }

    private void Choose(RecordedTool tool, bool isChosen)
    {
        if (isChosen) { Tool = tool; }
    }

    partial void OnSelectedSignalChanged(LabSignal? value)
    {
        Spectrum.Show(value);
        Bands.Show(value);
        Peaks.Show(value);
        Histogram.Show(value);
        Capture.Show(value);
        Limits.Show(value);
        Test.Show(value);
        ForgetTriggers();
        Range = RangeHint = Warning = string.Empty;
        Compute();
    }

    private void Stop()
    {
        _work?.Cancel();
        _work = null;
        IsBusy = false;
    }

    /// <summary>Reads what is not read yet, and computes what the panel shows. The last call wins.</summary>
    private void Compute()
    {
        Stop();
        if (IsOpen && IsTest && _recording is { } whole && _part.To != 0)
        {
            if (SelectedSignal is { } chosen) { Keep(whole, chosen); }
            RunTest(whole);
            return;
        }

        if (!IsOpen || SelectedSignal is not { } signal || _recording is not { } recording || _part.To == 0) { return; }
        if (_part.To <= _part.From)
        {
            ShowNothing("The two cursors are at the same sample. Move them apart.");
            return;
        }

        Keep(recording, signal);
        var part = new Part(recording, signal.Identity, _part.From, _part.To);
        switch (Tool)
        {
            case RecordedTool.Capture: FindTriggers(part); break;
            case RecordedTool.Limits: FindLimits(part); break;
            case RecordedTool.Spectrum: FindSpectrum(part); break;
            case RecordedTool.Bands: FindBands(part); break;
            case RecordedTool.Peaks: FindPeaks(part); break;
            default: FindHistogram(part); break;
        }
    }

    private void FindSpectrum(Part part)
    {
        var (settings, range, isOverTime) = (Spectrum.Settings, Spectrum.Range, Spectrum.IsOverTime);
        _last.Samples.TryGet(part, out var read);
        // To change between decibels and volts computes nothing. Only the picture over time depends on the range.
        var known = _last.Spectrum.TryGet((part, settings), out var found)
            && (!isOverTime || (found.Spectrum.OverTime is not null && found.Range == range)) ? found.Spectrum : null;
        Run(isFast: read is not null, token =>
        {
            if ((read ?? part.Read(token)) is not { } samples) { return ShowGone; }
            // When a second look needs a second read, this one makes both pictures.
            var columns = isOverTime || samples.Samples is null ? ColumnsOverTime : 0;
            var isGone = false;
            var spectrum = known ?? samples.Spectrum(settings, columns, range, out isGone, token);
            if (isGone) { return ShowGone; }
            return () =>
            {
                _last.Samples.Keep(part, samples);
                // A known one keeps the range that its picture was made with, which can be another one than the curve shows now.
                if (known is null && spectrum is not null) { _last.Spectrum.Keep((part, settings), (spectrum, range)); }
                ShowSpectrum(samples.Parts, spectrum);
            };
        });
    }

    private void FindHistogram(Part part)
    {
        var known = _last.Samples.TryGet(part, out var read) ? read.Samples : null;
        Run(isFast: known is not null, token =>
        {
            if ((known ?? part.Recording.Read(part.Signal, part.From, part.To, MostSamples, token)) is not { } samples) { return ShowGone; }
            var histogram = Analysis.Histogram.Build(samples.Values);
            return () => ShowHistogram(samples, histogram);
        });
    }

    /// <summary>Runs <paramref name="work"/> on another thread, and what it returns on the UI thread, unless something newer came.</summary>
    /// <param name="isFast">It reads nothing, so it need not wait for the end of a drag.</param>
    private void Run(bool isFast, Func<CancellationToken, Action> work)
    {
        Stop();
        var source = _work = new CancellationTokenSource();
        var token = source.Token;
        IsBusy = true;
        Work = Task.Run(async () =>
        {
            Action show;
            try
            {
                if (!isFast) { await Task.Delay(Settle, token).ConfigureAwait(false); }
                show = work(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error(ex, "The signal lab could not read a recording");
                // Some tools have up to 4 million samples in memory. To open the panel again with as many would fail again.
                show = () => ShowNothing(ex is OutOfMemoryException
                    ? "There is not enough memory for so much of the recording. Close the panel, zoom in to a shorter time, and open it again."
                    : "The samples could not be read. Close the panel and open it again.");
            }

            _post(() =>
            {
                if (token.IsCancellationRequested) { return; }
                IsBusy = false;
                show();
            });
        }, CancellationToken.None);
    }

    private void ShowGone() => ShowNothing("This recording is not in the app any more.");

    private void ShowSpectrum(SampleParts samples, RecordedSpectrum? spectrum)
    {
        if (spectrum is null)
        {
            ShowNothing(WhyNoFrame(samples, "The spectrum needs"));
            return;
        }

        Spectrum.ShowRecorded(spectrum.Frame, overTime: spectrum.OverTime, origin: _origin);
        Range = RangeOf(samples.Count, samples.FirstTicks, samples.LastTicks);
        RangeHint = $"{(Spectrum.IsPeakHold ? "The highest values" : "Mean")} of {spectrum.Frames.ToString("N0", CultureInfo.CurrentCulture)} frames";
        Warning = LeftOut(samples, spectrum.Used, spectrum.AtOtherRates, "their spectrum");
    }

    private static string WhyNoFrame(SampleParts samples, string needs) => samples.Count switch
    {
        0 => NoSamples,
        < RecordedSpectrum.ShortestFrame => $"{needs} {RecordedSpectrum.ShortestFrame} samples without a gap. Zoom out to see it.",
        _ => $"Too many samples are missing in this part. {needs} {RecordedSpectrum.ShortestFrame} in a row.",
    };

    /// <summary>Which samples are in no frame, or an empty text.</summary>
    private static string LeftOut(SampleParts samples, long used, long atOtherRates, string what)
    {
        var warnings = new List<string>();
        if (atOtherRates > 0)
        {
            warnings.Add($"Without {atOtherRates.ToString("N0", CultureInfo.CurrentCulture)} samples that are at another sample rate. Zoom in on them to see {what}.");
        }

        // The end of a part between two gaps is always left out when it is short. That is worth no word when it is little.
        var leftOut = samples.Count - used - atOtherRates;
        if (leftOut > samples.Count / 100)
        {
            warnings.Add($"Without {leftOut.ToString("N0", CultureInfo.CurrentCulture)} samples between gaps that are too near to each other for a frame.");
        }

        return string.Join(' ', warnings);
    }

    private void ShowHistogram(RecordedSamples samples, Histogram? histogram)
    {
        if (histogram is null)
        {
            ShowNothing(NoSamples);
            return;
        }

        Histogram.ShowRecorded(histogram);
        Range = RangeOf(samples.Values.Length, samples.Ticks[0], samples.Ticks[^1]);
        RangeHint = string.Empty;
        var seconds = (samples.Ticks[^1] - samples.Ticks[0]) / (double)TimeSpan.TicksPerSecond;
        Warning = samples.IsCut ? $"This is only the first {LabFormat.Duration(seconds)} of the part. Zoom in on the rest to include it." : string.Empty;
    }

    private const string NoSamples = "This part of the recording has no samples.";

    private static string RangeOf(long count, long firstTicks, long lastTicks) =>
        $"{count.ToString("N0", CultureInfo.CurrentCulture)} · {LabFormat.Duration((lastTicks - firstTicks) / (double)TimeSpan.TicksPerSecond)}";

    private void ShowNothing(string message)
    {
        Range = RangeHint = Warning = string.Empty;
        Spectrum.ShowRecorded(null, message);
        Bands.ShowNothing(message);
        Peaks.ShowNothing(message);
        Histogram.ShowRecorded(null, message);
        Capture.ShowRecorded(null, message);
        Limits.ShowNothing(message);
        Test.ShowNothing(message);
        ForgetTriggers();
    }
}
