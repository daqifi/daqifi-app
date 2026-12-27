using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>The histogram and the statistics of the last seconds of one signal.</summary>
public sealed partial class HistogramViewModel : LabToolViewModel
{
    private Histogram? _readHistogram;

    public HistogramViewModel(SignalLabEngine? engine, SignalLabSettings settings, Func<long> nowMs) : base(engine, nowMs) =>
        _span = SpanChoices.FirstOrDefault(c => c.Value == settings.HistogramSeconds, SpanChoices[1]);

    public static IReadOnlyList<LabChoice<int>> SpanChoices { get; } = [new(1, "Last 1 s"), new(10, "Last 10 s"), new(60, "Last 60 s")];

    /// <summary>How much of the signal is counted.</summary>
    [ObservableProperty]
    private LabChoice<int> _span;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private Histogram? _histogram;

    [ObservableProperty] private string _mean = string.Empty;
    [ObservableProperty] private string _deviation = string.Empty;
    [ObservableProperty] private string _rms = string.Empty;
    [ObservableProperty] private string _minimum = string.Empty;
    [ObservableProperty] private string _maximum = string.Empty;
    [ObservableProperty] private string _peakToPeak = string.Empty;
    [ObservableProperty] private string _count = string.Empty;

    public override bool HasResult => Histogram is not null;

    protected override string WhatItShows => "the histogram";

    protected override LabTask CreateTask(SignalKey key) => new HistogramTask(key, TimeSpan.FromSeconds(Span.Value));

    protected override bool Take(LabTask task, bool withNumbers)
    {
        if (((HistogramTask)task).Newest is not { } newest) { return false; }
        Histogram = newest;
        if (!withNumbers || ReferenceEquals(newest, _readHistogram)) { return false; }
        ShowNumbers(newest);
        return true;
    }

    /// <summary>Shows the histogram of a recording, or <paramref name="message"/> when there is none.</summary>
    internal void ShowRecorded(Histogram? histogram, string message = "")
    {
        Message = message;
        if (histogram is null)
        {
            Clear();
            return;
        }

        Histogram = histogram;
        ShowNumbers(histogram);
    }

    private void ShowNumbers(Histogram newest)
    {
        _readHistogram = newest;
        var statistics = newest.Statistics;
        Mean = LabFormat.Value(statistics.Mean, Unit);
        Deviation = LabFormat.Value(statistics.Deviation, Unit);
        Rms = LabFormat.Value(statistics.Rms, Unit);
        Minimum = LabFormat.Value(statistics.Minimum, Unit);
        Maximum = LabFormat.Value(statistics.Maximum, Unit);
        PeakToPeak = LabFormat.Value(statistics.PeakToPeak, Unit);
        Count = statistics.Count.ToString("N0", CultureInfo.CurrentCulture);
    }

    protected override void Clear()
    {
        Histogram = _readHistogram = null;
        Mean = Deviation = Rms = Minimum = Maximum = PeakToPeak = Count = string.Empty;
    }

    partial void OnSpanChanged(LabChoice<int> value) => RestartAndSave();
}
