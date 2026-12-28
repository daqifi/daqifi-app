using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Daqifi.Desktop.ViewModels;

/// <summary>A unit for the length of a recording.</summary>
public sealed record RecordingPlanUnit(TimeSpan Length, string Label, string ShortLabel)
{
    public override string ToString() => Label;
}

/// <summary>
/// What starts and stops a recording when the user is not there: a time after which it stops, and an alarm that
/// starts it. The desktop and the phone each hold one.
/// </summary>
/// <remarks>
/// It is not saved. A limit from last week that nobody remembers would cut a long recording short, and the lost data
/// does not come back.
/// <see cref="Amount"/> and <see cref="Unit"/> are what the user edits. They count together, after <see cref="Apply"/>:
/// a recording that runs would stop at 1 minute while the user is on the way from 30 minutes to 1 hour.
/// </remarks>
public sealed partial class RecordingPlan : ObservableObject
{
    /// <summary>Longer than any run, and far from the end of <see cref="TimeSpan"/>.</summary>
    private const double MAX_HOURS = 10_000;

    public static IReadOnlyList<RecordingPlanUnit> Units { get; } =
    [
        new(TimeSpan.FromSeconds(1), "seconds", "s"),
        new(TimeSpan.FromMinutes(1), "minutes", "min"),
        new(TimeSpan.FromHours(1), "hours", "h"),
    ];

    /// <summary>The number that the user typed. Empty: a recording runs until the user stops it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _amount = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private RecordingPlanUnit _unit = Units[1];

    /// <summary>The next alarm during a stream starts a recording.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSet), nameof(Description))]
    private bool _startsOnAlarm;

    /// <summary>How long a recording is, or null when it has no limit.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSet), nameof(Description))]
    private TimeSpan? _length;

    /// <summary>The length for the button, such as "5 min". Empty without a limit.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Description))]
    private string _summary = string.Empty;

    private TimeSpan? EditedLength =>
        double.TryParse(Amount, NumberStyles.Float, CultureInfo.CurrentCulture, out var amount)
        && amount > 0 && amount * Unit.Length.TotalHours <= MAX_HOURS
            ? amount * Unit.Length
            : null;

    /// <summary>There is a text, and it is not a length. The recording then has no limit.</summary>
    public bool HasError => !string.IsNullOrWhiteSpace(Amount) && EditedLength is null;

    public bool IsSet => StartsOnAlarm || Length is not null;

    /// <summary>The whole plan, for the tool tip and a screen reader.</summary>
    public string Description => (StartsOnAlarm, Length is not null) switch
    {
        (true, true) => $"Records {Summary} at each alarm",
        (true, false) => "Records from the next alarm",
        (false, true) => $"A recording stops after {Summary}",
        _ => "Stop a recording after a time, or start it at an alarm",
    };

    /// <summary>The user is done: the number and the unit now count.</summary>
    public void Apply()
    {
        Length = EditedLength;
        Summary = Length is null ? string.Empty : $"{Amount.Trim()} {Unit.ShortLabel}";
    }

    /// <summary>Whether a recording that has run for <paramref name="elapsed"/> must stop now.</summary>
    public bool IsOver(TimeSpan elapsed) => Length is { } length && elapsed >= length;
}
