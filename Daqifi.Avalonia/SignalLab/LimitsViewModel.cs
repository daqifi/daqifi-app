using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Helpers;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>One line of the table: a time that the signal was past the limit.</summary>
/// <param name="Start">The time on the axis of the plot.</param>
public sealed record LimitRow(LimitEvent Event, string Start, string Duration, string Extreme)
{
    /// <summary>What a screen reader says for the line.</summary>
    public override string ToString() => $"Start {Start}, duration {Duration}, farthest {Extreme}";
}

/// <summary>The times that a recorded signal was past a limit, and the limit.</summary>
/// <param name="alarmOf">The alarm of a signal in the live graph. Its limit is the first one to look for.</param>
public sealed partial class LimitsViewModel(Func<SignalKey, AlarmDefinition?> alarmOf) : ObservableObject
{
    private string _unit = string.Empty;
    private bool _isFilling;
    private SignalKey? _signal;

    /// <summary>The user changed the limit.</summary>
    public event Action? Changed;

    public static IReadOnlyList<LabChoice<AlarmKind>> KindChoices => AlarmsViewModel.KindChoices;

    [ObservableProperty]
    private LabChoice<AlarmKind> _kind = AlarmsViewModel.KindChoices[0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LevelText))]
    private double? _level;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HysteresisText))]
    private double _hysteresis;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows))]
    private IReadOnlyList<LimitRow> _rows = [];

    [ObservableProperty]
    private LimitRow? _selected;

    /// <summary>What the view says in place of a table.</summary>
    [ObservableProperty]
    private string _message = string.Empty;

    [ObservableProperty] private string _count = string.Empty;
    [ObservableProperty] private string _total = string.Empty;
    [ObservableProperty] private string _longest = string.Empty;
    [ObservableProperty] private string _farthest = string.Empty;

    /// <summary>The title of the farthest value, which is the highest or the lowest one.</summary>
    [ObservableProperty] private string _farthestTitle = string.Empty;

    public bool HasRows => Rows.Count > 0;

    public string LevelText { get => Level?.ToString("G6", CultureInfo.CurrentCulture) ?? string.Empty; set => Level = Read(value, Level); }

    /// <summary>How far the value must come back before the event ends. An empty box is zero.</summary>
    public string HysteresisText
    {
        get => Hysteresis == 0 ? string.Empty : Hysteresis.ToString("G6", CultureInfo.CurrentCulture);
        set => Hysteresis = string.IsNullOrWhiteSpace(value) ? 0 : Math.Abs(Read(value, Hysteresis) ?? 0);
    }

    /// <summary>The limit, or null while there is no level.</summary>
    internal LimitSettings? Settings => Level is { } level ? new LimitSettings(Kind.Value, level, Hysteresis) : null;

    /// <summary>
    /// Another signal: its limit is the one of its alarm, or none. The same signal in the next recording keeps
    /// its limit, because the user compares the two.
    /// </summary>
    internal void Show(LabSignal? signal)
    {
        ShowNothing(string.Empty);
        if (signal is null) { return; }
        _unit = signal.Unit;
        if (_signal == signal.Identity) { return; }
        _signal = signal.Identity;
        _isFilling = true;
        var alarm = alarmOf(signal.Identity);
        Kind = KindChoices.First(c => c.Value == (alarm?.Kind ?? AlarmKind.Above));
        Level = alarm?.Level;
        Hysteresis = alarm?.Hysteresis ?? 0;
        _isFilling = false;
    }

    /// <summary>Goes back to the limit that the user had for a recording.</summary>
    internal void Restore(RecordedLabState state)
    {
        _isFilling = true;
        Kind = KindChoices.FirstOrDefault(c => c.Value == state.LimitKind, Kind);
        (Level, Hysteresis) = (state.LimitLevel, state.LimitHysteresis);
        _isFilling = false;
    }

    /// <summary>Shows what was found.</summary>
    /// <param name="origin">The time of 0 on the axis of the plot.</param>
    internal void Show(RecordedLimits limits, long origin)
    {
        var (search, (kind, level, _)) = (limits.Search, limits.Settings);
        var isAbove = kind == AlarmKind.Above;
        if (search.Count == 0)
        {
            ShowNothing(limits.Samples.Count == 0
                ? "This part of the recording has no samples."
                : $"The signal is never {(isAbove ? "above" : "below")} {LabFormat.Value(level, _unit)} in this part. "
                    + $"Its {(isAbove ? "highest" : "lowest")} value is {LabFormat.Value(isAbove ? limits.Samples.Maximum : limits.Samples.Minimum, _unit)}.");
            return;
        }

        // The digits tell the two nearest samples from each other. The mean interval has the gaps in it, so it is too long.
        var interval = search.ShortestInterval / (double)TimeSpan.TicksPerMillisecond;
        var last = Selected?.Event.FromTicks;
        Rows = [.. search.Events.Select(RowOf)];
        // The user moved the level a little: the same event is still the one to look at.
        Selected = last is null ? null : Rows.FirstOrDefault(r => r.Event.FromTicks <= last && r.Event.ToTicks >= last);
        Message = string.Empty;
        Count = search.Count.ToString("N0", CultureInfo.CurrentCulture);
        Total = LabFormat.Duration(SecondsOf(search.TotalTicks));
        Longest = LabFormat.Duration(SecondsOf(search.Longest!.Ticks));
        Farthest = LabFormat.Value(search.Farthest!.Extreme, _unit);
        FarthestTitle = isAbove ? "HIGHEST" : "LOWEST";

        LimitRow RowOf(LimitEvent e) => new(
            e,
            ElapsedTimeFormat.FormatPrecise((e.FromTicks - origin) / (double)TimeSpan.TicksPerMillisecond, CultureInfo.CurrentCulture, sampleIntervalMs: interval),
            // It was longer than what the samples show.
            (e.IsOpen ? "≥ " : string.Empty) + LabFormat.Duration(SecondsOf(e.Ticks)),
            LabFormat.Value(e.Extreme, _unit));
    }

    internal void ShowNothing(string message)
    {
        Message = message;
        Rows = [];
        Selected = null;
        Count = Total = Longest = Farthest = FarthestTitle = string.Empty;
    }

    private static double SecondsOf(long ticks) => ticks / (double)TimeSpan.TicksPerSecond;

    partial void OnKindChanged(LabChoice<AlarmKind> value) => Tell();

    partial void OnLevelChanged(double? value) => Tell();

    partial void OnHysteresisChanged(double value) => Tell();

    private void Tell()
    {
        if (!_isFilling) { Changed?.Invoke(); }
    }

    /// <summary>The number in a box. A text that is no number changes nothing.</summary>
    private static double? Read(string? text, double? last)
    {
        if (string.IsNullOrWhiteSpace(text)) { return null; }
        return double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) && double.IsFinite(value) ? value : last;
    }
}
