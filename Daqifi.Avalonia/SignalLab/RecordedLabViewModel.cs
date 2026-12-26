using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>
/// The spectrum and the histogram of the part of a recording that the plot shows, or that is between the
/// cursors. It reads each sample of that part, not the points of the plot: a plot of a long recording has
/// only some of them, and a spectrum of those is wrong.
/// </summary>
public sealed partial class RecordedLabViewModel : ObservableObject
{
    /// <summary>The most samples that are read: 17 minutes at 1 kHz.</summary>
    internal const int MostSamples = 1 << 20;

    /// <summary>The wait before a read, so that a drag of a cursor makes one read and not one for each step.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(120);

    private readonly Action<Action> _post;
    private IRecording? _recording;
    private (long From, long To) _part;
    private CancellationTokenSource? _work;
    private (IRecording Recording, SignalKey Signal, long From, long To, RecordedSamples Samples)? _last;

    /// <param name="post">Runs an action on the UI thread, for tests. The default is the dispatcher.</param>
    public RecordedLabViewModel(Action<Action>? post = null)
    {
        _post = post ?? (action => Dispatcher.UIThread.Post(action));
        Spectrum = new SpectrumViewModel(null, new SignalLabSettings(), static () => 0);
        Histogram = new HistogramViewModel(null, new SignalLabSettings(), static () => 0);
        Spectrum.Changed += Compute;
    }

    public SpectrumViewModel Spectrum { get; }

    public HistogramViewModel Histogram { get; }

    /// <summary>The analog channels of the recording.</summary>
    public ObservableCollection<LabSignal> Signals { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSignal))]
    private LabSignal? _selectedSignal;

    /// <summary>Whether the panel shows. A closed panel reads nothing.</summary>
    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHistogram))]
    private bool _isSpectrum = true;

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

    /// <summary>For the button. A button that goes off changes nothing: the other one goes on.</summary>
    public bool IsHistogram { get => !IsSpectrum; set => IsSpectrum = !value; }

    /// <summary>The channel that the user looked at. Between two recordings there is a moment with no recording.</summary>
    private SignalKey? _wanted;

    /// <summary>The work that runs now, for tests.</summary>
    internal Task Work { get; private set; } = Task.CompletedTask;

    /// <summary>The plot shows another recording, or none.</summary>
    public void SetRecording(IRecording? recording, IEnumerable<LabSignal> signals)
    {
        Stop();
        _wanted = SelectedSignal?.Identity ?? _wanted;
        _recording = recording;
        _last = null;
        _part = default;
        Signals.Clear();
        foreach (var signal in signals) { Signals.Add(signal); }
        // The user compares recordings, so the channel stays when the next one has it too.
        SelectedSignal = Signals.FirstOrDefault(s => s.Identity == _wanted) ?? Signals.FirstOrDefault();
    }

    /// <summary>The analog channels of a plot. A digital input has no spectrum that says something.</summary>
    public static IEnumerable<LabSignal> SignalsOf(IEnumerable<LoggedSeriesLegendItem> channels) => channels
        .Where(item => item.ActualSeries.YAxisKey == PlotModelFactory.ANALOG_AXIS_KEY)
        .Select(item => new LabSignal(
            new SignalKey(item.DeviceSerialNo, item.ChannelName), CursorSource.BrushOf(item.SeriesColor), item.Unit ?? string.Empty));

    /// <summary>The part of the recording to look at, on the time axis of its plot: milliseconds after <paramref name="first"/>.</summary>
    public void SetRange(DateTime first, double from, double to)
    {
        if (!double.IsFinite(from) || !double.IsFinite(to)) { return; }
        // Nothing is before the first sample, and a wide empty view must not go past the last time there is.
        var most = (DateTime.MaxValue - first).TotalMilliseconds;
        SetRange(TicksAt(from), TicksAt(to));

        long TicksAt(double x) => first.Ticks + (long)(Math.Clamp(x, 0, most) * TimeSpan.TicksPerMillisecond);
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

    partial void OnIsOpenChanged(bool value) => Compute();

    partial void OnIsSpectrumChanged(bool value) => Compute();

    partial void OnSelectedSignalChanged(LabSignal? value)
    {
        Spectrum.Show(value);
        Histogram.Show(value);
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
        if (!IsOpen || SelectedSignal is not { } signal || _recording is not { } recording || _part.To <= _part.From) { return; }

        var work = _work = new CancellationTokenSource();
        var token = work.Token;
        var (from, to) = _part;
        var key = signal.Identity;
        var known = _last is { } last && last.Recording == recording && last.Signal == key && last.From == from && last.To == to ? last.Samples : null;
        var settings = Spectrum.Settings;
        var isSpectrum = IsSpectrum;
        IsBusy = true;
        Work = Task.Run(async () =>
        {
            try
            {
                if (known is null) { await Task.Delay(Settle, token).ConfigureAwait(false); }
                if ((known ?? recording.Read(key, from, to, MostSamples, token)) is not { } samples)
                {
                    Finish(() => ShowNothing("This recording is not in the app any more."));
                    return;
                }

                var spectrum = isSpectrum ? RecordedSpectrum.Of(samples.Values, samples.Ticks, settings, token) : null;
                var histogram = isSpectrum ? null : Analysis.Histogram.Build(samples.Values);
                Finish(() =>
                {
                    _last = (recording, key, from, to, samples);
                    ShowResult(samples, spectrum, histogram, isSpectrum);
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error(ex, "The signal lab could not read a recording");
                Finish(() => ShowNothing("The samples could not be read. Close the panel and open it again."));
            }
        }, CancellationToken.None);

        void Finish(Action show) => _post(() =>
        {
            if (token.IsCancellationRequested) { return; }
            IsBusy = false;
            show();
        });
    }

    private void ShowResult(RecordedSamples samples, RecordedSpectrum? spectrum, Histogram? histogram, bool isSpectrum)
    {
        if (isSpectrum ? spectrum is null : histogram is null)
        {
            ShowNothing(samples.Values.Length == 0
                ? "This part of the recording has no samples."
                : $"The spectrum needs {RecordedSpectrum.ShortestFrame} samples without a gap. Zoom out to see it.");
            return;
        }

        if (isSpectrum) { Spectrum.ShowRecorded(spectrum!.Frame); }
        else { Histogram.ShowRecorded(histogram!); }
        var seconds = (samples.Ticks[^1] - samples.Ticks[0]) / (double)TimeSpan.TicksPerSecond;
        Range = $"{samples.Values.Length.ToString("N0", CultureInfo.CurrentCulture)} · {LabFormat.Duration(seconds)}";
        RangeHint = spectrum is null ? string.Empty
            : $"{(Spectrum.IsPeakHold ? "The highest values" : "Mean")} of {spectrum.Frames.ToString("N0", CultureInfo.CurrentCulture)} frames";
        var warnings = new List<string>();
        if (samples.IsCut) { warnings.Add($"This is only the first {LabFormat.Duration(seconds)} of the part. Zoom in on the rest to include it."); }
        if (spectrum is { AtOtherRates: > 0 and var others })
        {
            warnings.Add($"Without {others.ToString("N0", CultureInfo.CurrentCulture)} samples that are at another sample rate. Zoom in on them to see their spectrum.");
        }

        Warning = string.Join(' ', warnings);
    }

    private void ShowNothing(string message)
    {
        Range = RangeHint = Warning = string.Empty;
        Spectrum.ShowRecorded(null, message);
        Histogram.ShowRecorded(null, message);
    }
}
