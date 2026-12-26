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
    private bool _isLoaded;

    /// <summary>The newest first.</summary>
    public ObservableCollection<KeptCaptureViewModel> Items { get; } = [];

    public bool IsEmpty => Items.Count == 0;

    /// <summary>The list is in the live lab only: a kept capture in the lab of a recording would look like a part of that.</summary>
    public bool HasList => !capture.IsRecorded;

    /// <summary>The kept capture that the view shows, or null.</summary>
    public KeptCaptureViewModel? Opened { get; private set; }

    /// <summary>What went wrong, or an empty text.</summary>
    [ObservableProperty]
    private string _error = string.Empty;

    public bool CanKeep => capture.HasResult && !capture.IsKept;

    public bool CanExport => capture.HasResult;

    /// <summary>The list shows: reads it the first time, and forgets the questions of the last time.</summary>
    [RelayCommand]
    private async Task Load()
    {
        Error = string.Empty;
        foreach (var item in Items) { item.IsAsking = false; }
        if (_isLoaded) { return; }
        _isLoaded = true;
        var kept = await Task.Run(() => Try(library.List)) ?? [];
        // One that was kept in the meantime is there already.
        foreach (var one in kept.Where(k => Items.All(i => i.Kept.Path != k.Path))) { Items.Add(new KeptCaptureViewModel(one)); }
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand(CanExecute = nameof(CanKeep))]
    private async Task Keep()
    {
        Error = string.Empty;
        if (capture.Shown is not { } shown) { return; }
        await Load();
        if (await Task.Run(() => Try(() => library.Keep(shown))) is not { } kept)
        {
            Error = "The capture could not be kept. Make space on the disk, or export it to a file.";
            return;
        }

        Items.Insert(0, new KeptCaptureViewModel(kept));
        OnPropertyChanged(nameof(IsEmpty));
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

        Items.Remove(item);
        OnPropertyChanged(nameof(IsEmpty));
        if (Opened != item) { return; }
        // It still shows, and the user can keep it again.
        Opened = null;
        capture.IsKept = false;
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
