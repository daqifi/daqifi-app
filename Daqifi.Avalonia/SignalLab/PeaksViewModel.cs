using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Helpers;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>One line of the table of peaks.</summary>
/// <param name="Now">The peak in this recording. Null when only the recording to compare with has it.</param>
/// <param name="Earlier">The same peak in the recording to compare with, or null. Its times are those of this recording.</param>
/// <param name="Change">How much the level changed, "new" or "gone". Empty without a recording to compare with.</param>
public sealed record PeakRow(PeakTrack? Now, PeakTrack? Earlier, string Frequency, string Level, string Presence, string Change)
{
    public bool IsGone => Now is null;

    public double FrequencyHz => (Now ?? Earlier)!.FrequencyHz;

    public double ChangeDecibels => Now is { } now && Earlier is { } earlier ? 20 * Math.Log10(now.Rms / earlier.Rms) : double.NaN;

    /// <summary>What a screen reader says for the line.</summary>
    public override string ToString() => IsGone ? $"{Frequency}, gone" : $"{Frequency}, {Level}, there {Presence} of the time{(Change.Length > 0 ? $", change {Change}" : string.Empty)}";
}

/// <summary>What the lab found of the peaks of a recording.</summary>
/// <param name="Earlier">The peaks of the recording to compare with, on the clock of this one. Null without one.</param>
/// <param name="EarlierName">The name of that recording. It is there also when the recording has no peaks to show.</param>
/// <param name="Origin">The time of 0 on the axis of the plot.</param>
public sealed record FoundPeaks(PeakTracks Now, PeakTracks? Earlier, string? EarlierName, long Origin, (long From, long To) Span);

/// <summary>The peaks of the spectrum of a recording, how they change with time, and what they were in an earlier recording.</summary>
/// <param name="spectrum">It has the window and the length of a frame. The peaks are those of its spectrum.</param>
public sealed partial class PeaksViewModel(SpectrumViewModel spectrum) : ObservableObject
{
    /// <summary>More lines than this say nothing in the picture.</summary>
    internal const int MostRows = 12;

    private FoundPeaks? _found;
    private bool _isFilling;
    private double _chosenHz = double.NaN;

    /// <summary>The user changed how the levels show.</summary>
    public event Action? Changed;

    public SpectrumViewModel Spectrum { get; } = spectrum;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLinear), nameof(ViewName), nameof(Scale))]
    private bool _isDecibels = true;

    [ObservableProperty]
    private LabSignal? _signal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Scale))]
    private string _unit = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows))]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private IReadOnlyList<PeakRow> _rows = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedText), nameof(SelectedTrend), nameof(SelectedEarlier))]
    private PeakRow? _selected;

    /// <summary>The name of the recording to compare with, or an empty text.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsComparing))]
    private string _earlierName = string.Empty;

    /// <summary>The time of 0 on the axis of the plots.</summary>
    [ObservableProperty]
    private long _origin;

    /// <summary>The time that the plots show.</summary>
    [ObservableProperty]
    private (long From, long To) _span;

    /// <summary>What the view says in place of the picture.</summary>
    [ObservableProperty]
    private string _message = string.Empty;

    /// <summary>What went wrong with the file, or an empty text.</summary>
    [ObservableProperty]
    private string _exportProblem = string.Empty;

    /// <summary>The lab looks at another part or another recording. The last result stays on the screen, but a file with it would be of the wrong one.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private bool _isStale;

    public bool HasRows => Rows.Count > 0;

    public bool IsComparing => EarlierName.Length > 0;

    public bool IsLinear { get => !IsDecibels; set { if (value) { IsDecibels = false; } } }

    /// <summary>The name of the way that shows now, for the phone's one button.</summary>
    public string ViewName => IsDecibels ? "dB" : "LINEAR";

    public LevelScale Scale => new(IsDecibels, null, Unit);

    public LevelTrend? SelectedTrend => TrendOf(Selected?.Now, _found?.Now);

    public LevelTrend? SelectedEarlier => TrendOf(Selected?.Earlier, _found?.Earlier);

    /// <summary>The selected peak, for the title of its graph.</summary>
    public string SelectedText
    {
        get
        {
            if (Selected is not { } row || _found is not { } found) { return string.Empty; }
            // The name is last: it can be long, and a small phone cuts the end.
            var before = row.Earlier is { } earlier ? $"Earlier: {LabFormat.Frequency(earlier.FrequencyHz, found.Earlier!.BinWidthHz)}, {Scale.Text(earlier.Rms)} in {EarlierName}" : string.Empty;
            if (row.Now is not { } now) { return $"{row.Frequency}: not found here. {before}"; }
            var width = found.Now.BinWidthHz;
            var moves = LabFormat.Frequency(now.LowestHz, width) is var low && LabFormat.Frequency(now.HighestHz, width) is var high && low != high
                ? $"from {low} to {high}, " : string.Empty;
            return $"{row.Frequency}: {moves}highest {Scale.Text(now.Highest.Rms)} at {TimeOf(now.Highest.Ticks, found)}{(before.Length > 0 ? $". {before}" : string.Empty)}";
        }
    }

    public void Show(LabSignal? signal)
    {
        ShowNothing(string.Empty);
        (Signal, Unit) = (signal, signal?.Unit ?? string.Empty);
    }

    internal void Restore(RecordedLabState state)
    {
        _isFilling = true;
        IsDecibels = state.IsPeaksDecibels;
        _isFilling = false;
    }

    public void Show(FoundPeaks found)
    {
        var (now, earlier) = (found.Now, found.Earlier);
        var same = earlier is null ? null : now.SameIn(earlier);
        // The strongest ones. A weaker one of the other recording still counts as the same peak, so that none is called new that is not.
        List<PeakRow> rows =
        [
            .. now.Tracks.Take(MostRows).Select((track, i) =>
            {
                var before = same is not null && same[i] >= 0 ? earlier!.Tracks[same[i]] : null;
                var row = new PeakRow(track, before, LabFormat.Frequency(track.FrequencyHz, now.BinWidthHz), Scale.Text(track.Rms), PartOf(track), string.Empty);
                return earlier is null ? row : row with { Change = before is null ? "new" : ChangeOf(row.ChangeDecibels) };
            }),
        ];
        if (earlier is not null)
        {
            rows.AddRange(earlier.Tracks.Take(MostRows).Where((_, i) => !same!.Contains(i))
                .Select(track => new PeakRow(null, track, LabFormat.Frequency(track.FrequencyHz, earlier.BinWidthHz), "—", "—", "gone")));
        }

        (_found, IsStale) = (found, false);
        (Origin, Span, EarlierName) = (found.Origin, found.Span, earlier is null ? string.Empty : found.EarlierName ?? string.Empty);
        Message = rows.Count > 0 ? string.Empty : "No peak is high enough over the noise in this part.";
        // The peak that the user chose, also in the next part, channel or recording. Else the strongest one.
        _isFilling = true;
        Rows = rows;
        Selected = rows.Where(r => Math.Abs(r.FrequencyHz - _chosenHz) <= 0.03 * _chosenHz).MinBy(r => Math.Abs(r.FrequencyHz - _chosenHz)) ?? rows.FirstOrDefault();
        _isFilling = false;
    }

    internal void ShowNothing(string message)
    {
        (_found, IsStale) = (null, false);
        (Message, ExportProblem, EarlierName) = (message, string.Empty, string.Empty);
        (Rows, Selected) = ([], null);
    }

    [RelayCommand]
    private void NextView() => IsDecibels = !IsDecibels;

    private bool CanExport => HasRows && !IsStale;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task Export()
    {
        if (Signal is not { } signal) { return; }
        ExportProblem = await PeakExport.RunAsync(signal.Name, Rows, IsComparing ? EarlierName : null, Unit, Origin) ?? string.Empty;
    }

    private static string PartOf(PeakTrack track) => $"{(track.Presence * 100).ToString("F0", CultureInfo.CurrentCulture)} %";

    private static string ChangeOf(double decibels)
    {
        var change = Math.Round(decibels, 1);
        return $"{(change > 0 ? "+" : string.Empty)}{(change + 0.0).ToString("F1", CultureInfo.CurrentCulture)} dB";
    }

    private static string TimeOf(long ticks, FoundPeaks found) => ElapsedTimeFormat.FormatPrecise(
        (ticks - found.Origin) / (double)TimeSpan.TicksPerMillisecond, CultureInfo.CurrentCulture, sampleIntervalMs: found.Now.MomentSeconds * 100);

    private LevelTrend? TrendOf(PeakTrack? track, PeakTracks? tracks) => track is null || tracks is null ? null
        : new LevelTrend([.. track.Moments.Select(m => new BandMoment(m.Ticks, m.Rms, m.IsStart))], tracks.MomentSeconds, Span);

    partial void OnSelectedChanged(PeakRow? value)
    {
        if (!_isFilling && value is not null) { _chosenHz = value.FrequencyHz; }
    }

    partial void OnIsDecibelsChanged(bool value)
    {
        if (!_isFilling) { Changed?.Invoke(); }
    }
}
