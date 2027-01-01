using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Helpers;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>One line of the table of bands.</summary>
public sealed record BandRow(BandLevel Level, string Name, string Mean, string Highest)
{
    /// <summary>What a screen reader says for the line.</summary>
    public override string ToString() => $"{Name}, mean {Mean}, highest {Highest}";
}

/// <summary>The levels of a recorded signal in bands of frequencies.</summary>
public sealed partial class BandsViewModel : ObservableObject
{
    /// <summary>More bands have no place in the picture.</summary>
    private const int MostOwnBands = 40;

    private BandChoice? _choice;
    private bool _isFilling;
    private FrequencyBand? _chosen;

    /// <summary>The user changed the bands, or how they show.</summary>
    public event Action? Changed;

    public static IReadOnlyList<LabChoice<BandKind>> KindChoices { get; } =
    [
        new(BandKind.Octave, "Octave"),
        new(BandKind.ThirdOctave, "Third-octave"),
        new(BandKind.Own, "My bands"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOwn), nameof(OwnHint))]
    private LabChoice<BandKind> _kind = KindChoices[1];

    /// <summary>The bands that the user wrote, such as "10-100; 100-400".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OwnHint))]
    private string _ownText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLinear), nameof(ViewName), nameof(Scale))]
    private bool _isDecibels = true;

    /// <summary>The value that is 0 dB, or null for 1.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReferenceText), nameof(Scale))]
    private double? _reference;

    [ObservableProperty]
    private LabSignal? _signal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Scale))]
    private string _unit = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows))]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private IReadOnlyList<BandRow> _rows = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedText))]
    private BandRow? _selected;

    /// <summary>The time of 0 on the axis of the plot.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedText))]
    private long _origin;

    /// <summary>The level of the whole signal without its mean.</summary>
    [ObservableProperty]
    private string _all = string.Empty;

    /// <summary>What the view says in place of the picture.</summary>
    [ObservableProperty]
    private string _message = string.Empty;

    /// <summary>What went wrong with the file, or an empty text.</summary>
    [ObservableProperty]
    private string _exportProblem = string.Empty;

    /// <summary>The lab measures another part or other bands. The last result stays on the screen, but a file with it would be of the wrong part.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private bool _isStale;

    private RecordedBands? _result;

    public bool HasRows => Rows.Count > 0;

    public bool IsOwn => Kind.Value == BandKind.Own;

    public bool IsLinear { get => !IsDecibels; set { if (value) { IsDecibels = false; } } }

    /// <summary>The name of the way that shows now, for the phone's one button.</summary>
    public string ViewName => IsDecibels ? "dB" : "LINEAR";

    public LevelScale Scale => new(IsDecibels, Reference, Unit);

    public string ReferenceText
    {
        get => Reference?.ToString("G6", CultureInfo.CurrentCulture) ?? string.Empty;
        set => Reference = LimitsViewModel.Read(value, Reference) is { } number ? number > 0 ? number : Reference : null;
    }

    /// <summary>Why the text of the user gives no bands, or an empty text.</summary>
    public string OwnHint => !IsOwn || string.IsNullOrWhiteSpace(OwnText) || Choice is not null ? string.Empty : HowToWrite;

    private static string HowToWrite => $"Write each band as two frequencies in Hz, the lower one first: 10-100; 100-400. {MostOwnBands} bands are the most.";

    /// <summary>The selected band, for the title of its graph.</summary>
    public string SelectedText => Selected is not { } row ? string.Empty
        : $"{row.Name}: highest {row.Highest} at {TimeOf(row.Level)}, over {LabFormat.Seconds(row.Level.FrameSeconds)}";

    /// <summary>The bands to measure, or null when the user wrote none.</summary>
    internal BandChoice? Choice => _choice ??= !IsOwn ? new BandChoice(Kind.Value) : TryRead(OwnText, out var bands) ? new BandChoice(BandKind.Own, bands) : null;

    /// <summary>What the lab says when there is no <see cref="Choice"/>.</summary>
    internal string WhyNoChoice => string.IsNullOrWhiteSpace(OwnText) ? "Write your bands in the settings, for example 10-100; 100-400." : HowToWrite;

    public void Show(LabSignal? signal)
    {
        ShowNothing(string.Empty);
        (Signal, Unit) = (signal, signal?.Unit ?? string.Empty);
    }

    /// <summary>Goes back to what the user had for a recording.</summary>
    internal void Restore(RecordedLabState state)
    {
        _isFilling = true;
        Kind = KindChoices.FirstOrDefault(c => c.Value == state.BandKind, Kind);
        (OwnText, IsDecibels, Reference) = (state.OwnBands ?? string.Empty, state.IsBandsDecibels, state.BandReference);
        _isFilling = false;
    }

    /// <summary>Shows what was measured.</summary>
    /// <param name="origin">The time of 0 on the axis of the plot.</param>
    public void Show(RecordedBands result, long origin)
    {
        if (result.Levels.Count == 0)
        {
            ShowNothing(LeftOut(result) is { Length: > 0 } why ? why : "This part is too short for a band. Zoom out to see one.");
            return;
        }

        (_result, IsStale) = (result, false);
        (Origin, Message) = (origin, string.Empty);
        All = Scale.Text(result.AcRms);
        Rows = [.. result.Levels.Select(l => new BandRow(l, l.Band.Name, Scale.Text(l.Rms), Scale.Text(l.Highest)))];
        // The band that the user chose, also in the next part, channel or recording. Else the one that has the most.
        _isFilling = true;
        Selected = Rows.FirstOrDefault(r => r.Level.Band == _chosen) ?? Rows.MaxBy(r => r.Level.Rms);
        _isFilling = false;
    }

    internal void ShowNothing(string message)
    {
        (_result, IsStale) = (null, false);
        (Message, All, ExportProblem) = (message, string.Empty, string.Empty);
        (Rows, Selected) = ([], null);
    }

    /// <summary>Which bands of the user are not there and why, or an empty text.</summary>
    internal static string LeftOut(RecordedBands result)
    {
        var words = new List<string>();
        if (result.TooFast.Count > 0)
        {
            words.Add($"{Names(result.TooFast)}: above half of the sample rate, which is {LabFormat.Rate(result.RateHz / 2)}.");
        }

        var (longer, slower) = (result.TooSlow.Where(result.IsLongerPartEnough).ToList(), result.TooSlow.Where(b => !result.IsLongerPartEnough(b)).ToList());
        if (longer.Count > 0)
        {
            words.Add($"{Names(longer)}: needs {LabFormat.Seconds(Math.Ceiling(longer.Max(RecordedBands.SecondsFor)))} without a gap.");
        }

        if (slower.Count > 0) { words.Add($"{Names(slower)}: too slow or too narrow for this sample rate."); }
        return string.Join(' ', words);

        static string Names(IEnumerable<FrequencyBand> bands) => string.Join(", ", bands.Select(b => b.Name));
    }

    /// <summary>
    /// Reads "10-100; 100-400". A comma with a space after it can also be between two bands. Without one it is in a number.
    /// </summary>
    internal static bool TryRead(string text, out IReadOnlyList<FrequencyBand> bands)
    {
        var read = new List<FrequencyBand>();
        bands = read;
        foreach (var part in Separator().Split(text))
        {
            if (string.IsNullOrWhiteSpace(part)) { continue; }
            if (Band().Match(part) is not { Success: true } match
                || !LabFormat.TryRead(match.Groups[1].Value, out var from) || !LabFormat.TryRead(match.Groups[2].Value, out var to)
                || from <= 0 || to <= from) { return false; }
            read.Add(new FrequencyBand(from, to, $"{Text(from)}–{Text(to)} Hz"));
        }

        return read.Count is > 0 and <= MostOwnBands;

        static string Text(double hz) => hz.ToString("G6", CultureInfo.CurrentCulture);
    }

    [GeneratedRegex(@"[;\r\n]|,\s")]
    private static partial Regex Separator();

    [GeneratedRegex(@"^\s*([0-9.,]+)\s*(?:-|–|to)\s*([0-9.,]+)\s*(?:Hz)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Band();

    [RelayCommand]
    private void NextView() => IsDecibels = !IsDecibels;

    private bool CanExport => HasRows && !IsStale;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task Export()
    {
        if (_result is not { } result || Signal is not { } signal) { return; }
        ExportProblem = await BandExport.RunAsync(signal.Name, result, Unit, Origin) ?? string.Empty;
    }

    private string TimeOf(BandLevel level) => ElapsedTimeFormat.FormatPrecise(
        (level.HighestTicks - Origin) / (double)TimeSpan.TicksPerMillisecond, CultureInfo.CurrentCulture, sampleIntervalMs: level.FrameSeconds * 100);

    partial void OnSelectedChanged(BandRow? value)
    {
        if (!_isFilling && value is not null) { _chosen = value.Level.Band; }
    }

    partial void OnKindChanged(LabChoice<BandKind> value) => Tell();

    partial void OnOwnTextChanged(string value) => Tell();

    partial void OnIsDecibelsChanged(bool value) => Tell();

    partial void OnReferenceChanged(double? value) => Tell();

    private void Tell()
    {
        _choice = null;
        if (!_isFilling) { Changed?.Invoke(); }
    }
}
