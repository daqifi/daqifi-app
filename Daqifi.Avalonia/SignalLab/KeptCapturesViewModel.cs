using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.SignalLab;

/// <summary>A row of the list of kept captures.</summary>
public sealed partial class KeptCaptureViewModel(KeptCapture kept) : ObservableObject
{
    public KeptCapture Kept { get; } = kept;

    public string Name => Kept.Header.Signals[0].Name;

    public IBrush Color => global::Avalonia.Media.Color.TryParse(Kept.Header.Signals[0].Color, out var color) ? new ImmutableSolidColorBrush(color) : Brushes.LightGray;

    public string Detail
    {
        get
        {
            var time = new DateTime(Kept.Header.TriggerTicks);
            var others = Kept.Header.Signals.Count - 1;
            return $"{time.ToString("g", CultureInfo.CurrentCulture)}  ·  {Kept.Header.Counts[0].ToString("N0", CultureInfo.CurrentCulture)} samples"
                + (others == 0 ? "" : $"  ·  +{others}");
        }
    }

    /// <summary>The first push on the bin asks, the second one deletes.</summary>
    [ObservableProperty]
    private bool _isAsking;
}

/// <summary>The captures that the user keeps in the app, and the export of one to a file.</summary>
/// <param name="library">Where they are kept.</param>
/// <param name="capture">The capture view: what it shows can be kept, and a kept capture shows there.</param>
/// <param name="export">Asks where to and writes the file. It returns what went wrong, or null.</param>
public sealed partial class KeptCapturesViewModel(
    CaptureLibrary library, CaptureViewModel capture, Func<NamedCapture, Task<string?>> export) : ObservableObject
{
    private readonly HashSet<string> _deleted = [];
    private bool _isLoaded;

    /// <summary>The capture of the stream that the user kept last, and its row.</summary>
    private (Capture Capture, KeptCaptureViewModel Row)? _lastKept;

    /// <summary>The newest first.</summary>
    public ObservableCollection<KeptCaptureViewModel> Items { get; } = [];

    public bool IsEmpty => Items.Count == 0;

    /// <summary>Whether there is a kept capture, also before the list was read.</summary>
    [ObservableProperty]
    private bool _hasAny = library.HasAny();

    /// <summary>The list is in the live lab only: a kept capture in the lab of a recording would look like a part of that.</summary>
    public bool HasList => !capture.IsRecorded;

    /// <summary>The kept capture that the view shows, or null.</summary>
    public KeptCaptureViewModel? Opened { get; private set; }

    /// <summary>What went wrong, or an empty text.</summary>
    [ObservableProperty]
    private string _error = string.Empty;

    /// <summary>What the view shows is in the list already.</summary>
    public bool IsShownKept => capture.IsKept || (_lastKept is { } last && ReferenceEquals(last.Capture, capture.Capture));

    public bool CanKeep => capture.HasResult && !IsShownKept;


    public bool CanExport => capture.HasResult;

    /// <summary>The list shows: reads it, and forgets the questions of the last time. Another copy of the app can have changed the folder.</summary>
    [RelayCommand]
    private async Task Load()
    {
        Error = string.Empty;
        foreach (var item in Items) { item.IsAsking = false; }
        // The user can keep and delete captures while this reads: only the rows from before can go.
        var before = Items.ToList();
        if (await Task.Run(() => Try(library.List)) is not { } kept) { return; }
        _isLoaded = true;
        foreach (var gone in before.Where(i => kept.All(k => k.Path != i.Kept.Path))) { Remove(gone); }
        foreach (var one in kept.Where(k => !_deleted.Contains(k.Path) && Items.All(i => i.Kept.Path != k.Path)))
        {
            var at = Items.TakeWhile(i => i.Kept.Header.TriggerTicks >= one.Header.TriggerTicks).Count();
            Items.Insert(at, new KeptCaptureViewModel(one));
        }

        TellCount();
    }

    [RelayCommand(CanExecute = nameof(CanKeep))]
    private async Task Keep()
    {
        Error = string.Empty;
        if (!CanKeep || capture.Shown is not { } shown) { return; }
        if (!_isLoaded) { await Load(); }
        if (await Task.Run(() => Try(() => library.Keep(shown))) is not { } kept)
        {
            Error = "The capture could not be kept. Make space on the disk, or export it to a file.";
            return;
        }

        var row = new KeptCaptureViewModel(kept);
        Items.Insert(0, row);
        _lastKept = (shown.Capture, row);
        TellCount();
        OnShownChanged();
    }

    [RelayCommand]
    private async Task Open(KeptCaptureViewModel item)
    {
        Error = string.Empty;
        if (await Task.Run(() => library.Open(item.Kept)) is not { } named)
        {
            Error = "This capture could not be read.";
            return;
        }

        capture.ShowKept(named);
        Opened = item;
    }

    [RelayCommand]
    private async Task Delete(KeptCaptureViewModel item)
    {
        Error = string.Empty;
        if (!item.IsAsking)
        {
            foreach (var other in Items) { other.IsAsking = other == item; }
            return;
        }

        var isGone = await Task.Run(() => Try(() =>
        {
            library.Delete(item.Kept);
            return item;
        })) is not null;
        if (!isGone)
        {
            item.IsAsking = false;
            Error = "This capture could not be deleted.";
            return;
        }

        _deleted.Add(item.Kept.Path);
        Remove(item);
        TellCount();
    }

    /// <summary>A capture is not in the folder any more. When it still shows, the user can keep it again.</summary>
    private void Remove(KeptCaptureViewModel item)
    {
        Items.Remove(item);
        if (_lastKept?.Row == item) { _lastKept = null; }
        if (Opened == item)
        {
            Opened = null;
            capture.IsKept = false;
        }

        OnShownChanged();
    }

    private void TellCount()
    {
        HasAny = Items.Count > 0;
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task Export()
    {
        Error = string.Empty;
        if (capture.Shown is { } shown && await export(shown) is { } error) { Error = error; }
    }

    /// <summary>The view shows another capture, or none.</summary>
    internal void OnShownChanged()
    {
        OnPropertyChanged(nameof(IsShownKept));
        KeepCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
    }

    private static T? Try<T>(Func<T> work) where T : class
    {
        try
        {
            return work();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Error(ex, "The signal lab could not use its folder of captures");
            return null;
        }
    }
}
