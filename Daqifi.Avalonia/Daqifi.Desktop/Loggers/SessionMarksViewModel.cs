using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Desktop.Logger;

/// <summary>One marker in the list of Logged Data.</summary>
/// <param name="mark">What the session holds.</param>
/// <param name="x">Its place on the time axis, in milliseconds.</param>
public sealed partial class SessionMarkViewModel(SessionMark mark, double x) : ObservableObject
{
    public long Ticks { get; } = mark.Ticks;

    public double X { get; } = x;

    /// <summary>The time as the axis writes it.</summary>
    public string Time { get; } = ElapsedTimeFormat.FormatPrecise(x, sampleIntervalMs: 1);

    [ObservableProperty]
    private string _name = mark.Name;
}

/// <summary>The markers of the session that Logged Data shows: the user can go to one, name it, add one and delete it.</summary>
/// <param name="show">Puts a place of the time axis in the middle of the plot.</param>
/// <param name="middle">The place of the time axis in the middle of the plot.</param>
/// <param name="changed">The markers changed: draw and save them.</param>
public sealed partial class SessionMarksViewModel(Action<double> show, Func<double> middle, Action<IReadOnlyList<SessionMark>> changed) : ObservableObject
{
    private DateTime? _first;

    public ObservableCollection<SessionMarkViewModel> Items { get; } = [];

    public bool HasAny => Items.Count > 0;

    /// <summary>The database does not have the markers as they show here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    private bool _isUnsaved;

    /// <summary>For the tool tip of the button.</summary>
    public string Summary => Items.Count switch
    {
        _ when IsUnsaved => "The markers are not saved",
        0 => "Markers: name a moment of the recording",
        1 => "1 marker",
        var count => $"{count} markers",
    };

    /// <summary>The list for a spreadsheet: a time and a name in each line.</summary>
    public string Text => string.Join(Environment.NewLine, Items.Select(item => $"{item.Time}\t{item.Name}"));

    /// <param name="first">The time at zero of the time axis, or null when no session shows.</param>
    internal void Load(DateTime? first, IReadOnlyList<SessionMark> marks)
    {
        _first = first;
        foreach (var item in Items) { item.PropertyChanged -= OnNameChanged; }
        Items.Clear();
        if (first is { } start)
        {
            foreach (var mark in marks) { Insert(mark, start); }
        }

        TellCount();
    }

    /// <summary>TRY AGAIN, after a write that failed.</summary>
    [RelayCommand]
    private void Save() => changed(Current());

    [RelayCommand]
    private void Show(SessionMarkViewModel item) => show(item.X);

    /// <summary>The marker that the user added last, so that its name can be typed at once.</summary>
    internal SessionMarkViewModel? Newest { get; private set; }

    [RelayCommand]
    private void Add()
    {
        if (_first is not { } first || middle() is not (var x and >= 0) || !double.IsFinite(x)) { return; }
        var ticks = first.Ticks + (long)(x * TimeSpan.TicksPerMillisecond);
        // A second click without a move of the plot is the same moment. Two names there cover each other.
        Newest = Items.FirstOrDefault(item => item.Ticks == ticks);
        if (Newest is not null) { return; }
        Newest = Insert(new SessionMark(ticks, SessionMarks.NextName(Current())), first);
        TellCount();
        changed(Current());
    }

    [RelayCommand]
    private void Delete(SessionMarkViewModel item)
    {
        item.PropertyChanged -= OnNameChanged;
        Items.Remove(item);
        TellCount();
        changed(Current());
    }

    private SessionMarkViewModel Insert(SessionMark mark, DateTime first)
    {
        var item = new SessionMarkViewModel(mark, (mark.Ticks - first.Ticks) / (double)TimeSpan.TicksPerMillisecond);
        item.PropertyChanged += OnNameChanged;
        Items.Insert(Items.TakeWhile(other => other.Ticks <= mark.Ticks).Count(), item);
        return item;
    }

    private void OnNameChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => changed(Current());

    private IReadOnlyList<SessionMark> Current() => [.. Items.Select(item => new SessionMark(item.Ticks, item.Name))];

    private void TellCount()
    {
        OnPropertyChanged(nameof(HasAny));
        OnPropertyChanged(nameof(Summary));
    }
}
