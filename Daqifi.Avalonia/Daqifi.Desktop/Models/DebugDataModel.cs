using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Desktop.Models;

/// <summary>
/// Model for holding real-time debug information about device data flow
/// </summary>
public partial class DebugDataModel : ObservableObject
{
    [ObservableProperty]
    private DateTime _timestamp;

    [ObservableProperty]
    private string _deviceId = string.Empty;

    [ObservableProperty]
    private int _analogDataCount;

    [ObservableProperty]
    private List<int> _rawAnalogValues = new();

    [ObservableProperty]
    private List<double> _scaledAnalogValues = new();

    [ObservableProperty]
    private string _channelEnableMask = string.Empty;

    [ObservableProperty]
    private string _channelEnableBinary = string.Empty;

    [ObservableProperty]
    private List<string> _activeChannelNames = new();

    [ObservableProperty]
    private List<int> _activeChannelIndices = new();

    /// <summary>
    /// Creates a formatted string showing the data flow visualization
    /// </summary>
    public string DataFlowVisualization
    {
        get
        {
            if (RawAnalogValues.Count == 0)
                return "No analog data";

            var lines = new List<string>
            {
                $"Device Sends: [{string.Join(", ", RawAnalogValues)}]",
                "Data Mapping:"
            };

            for (var i = 0; i < Math.Min(RawAnalogValues.Count, ActiveChannelNames.Count); i++)
            {
                var channelName = i < ActiveChannelNames.Count ? ActiveChannelNames[i] : "Unknown";
                var channelIndex = i < ActiveChannelIndices.Count ? ActiveChannelIndices[i] : -1;
                var rawValue = RawAnalogValues[i];
                var scaledValue = i < ScaledAnalogValues.Count ? ScaledAnalogValues[i] : 0.0;

                lines.Add($"  data[{i}] = {rawValue} → {channelName}(idx:{channelIndex}) = {scaledValue:F3}V");
            }

            return string.Join("\n", lines);
        }
    }

    /// <summary>
    /// Creates a summary string for logging
    /// </summary>
    public string LogSummary =>
        $"[DEBUG] {Timestamp:HH:mm:ss.fff} | Device:{DeviceId} | " +
        $"Channels:{string.Join(",", ActiveChannelNames)} | " +
        $"Raw:[{string.Join(",", RawAnalogValues)}] | " +
        $"Scaled:[{string.Join(",", ScaledAnalogValues.ConvertAll(v => v.ToString("F3")))}] | " +
        $"Mask:{ChannelEnableMask}({ChannelEnableBinary})";
}

/// <summary>
/// Collection to hold recent debug data entries
/// </summary>
public partial class DebugDataCollection : ObservableObject
{
    private const int MaxEntries = 100;

    /// <summary>The shortest time between two updates of the view. A person cannot read more of them, and the grid
    /// needs longer for its rows than the time between two frames of a fast stream.</summary>
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>How this collection, which a view shows, reaches the UI thread.</summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public ObservableCollection<DebugDataModel> Entries => _entries;

    private readonly EntryList _entries = [];

    [ObservableProperty]
    private DebugDataModel? _latestEntry;

    // The entries that the UI thread has not taken yet, and whether an update is asked for or at work.
    // Both are read and written under the lock of the queue.
    private readonly Queue<DebugDataModel> _pending = new();
    private bool _isUpdating;
    private long? _lastUpdate;

    /// <summary>
    /// Shows <paramref name="entry"/> as the newest one. Does not wait for the UI thread: the caller
    /// is the thread that reads the stream, and a reader that waits for a busy UI loses frames.
    /// </summary>
    public void AddEntry(DebugDataModel entry)
    {
        TimeSpan wait;
        lock (_pending)
        {
            // The list would drop the older ones too, so a UI that stops cannot fill the memory.
            if (_pending.Count == MaxEntries) { _pending.Dequeue(); }
            _pending.Enqueue(entry);

            if (_isUpdating) { return; }
            _isUpdating = true;
            wait = _lastUpdate is { } last ? UpdateInterval - Clock.GetElapsedTime(last) : TimeSpan.Zero;
        }

        if (wait > TimeSpan.Zero) { _ = QueueUpdateAsync(wait); }
        else if (UiThread.IsCurrent) { ShowPending(); }
        else { QueueUpdate(); }
    }

    private async Task QueueUpdateAsync(TimeSpan wait)
    {
        await Task.Delay(wait, Clock).ConfigureAwait(false);
        QueueUpdate();
    }

    // Background, so that an update does not hold up clicks.
    private void QueueUpdate() => UiThread.Post(ShowPending, DispatcherPriority.Background);

    private void ShowPending()
    {
        DebugDataModel[] added;
        lock (_pending)
        {
            added = [.. _pending];
            _pending.Clear();
            // Clear() can have taken them.
            if (added.Length == 0)
            {
                _isUpdating = false;
                return;
            }
        }

        var isMore = false;
        try
        {
            _entries.AddInFront(added);
            LatestEntry = added[^1];
        }
        finally
        {
            lock (_pending)
            {
                // The interval starts after the work, which the view does a part of here. So the UI thread is
                // free in it, also when entries came during the work.
                _lastUpdate = Clock.GetTimestamp();
                _isUpdating = isMore = _pending.Count > 0;
            }
        }

        if (isMore) { _ = QueueUpdateAsync(UpdateInterval); }
    }

    public void Clear()
    {
        UiThread.Invoke(() =>
        {
            lock (_pending) { _pending.Clear(); }
            Entries.Clear();
            LatestEntry = null;
        });
    }

    /// <summary>The newest entry first.</summary>
    private sealed class EntryList : ObservableCollection<DebugDataModel>
    {
        /// <summary>Tells the view once, however many there are: it lays out its rows again for each change.</summary>
        public void AddInFront(DebugDataModel[] added)
        {
            CheckReentrancy();
            List<DebugDataModel> shown = [.. added.Reverse(), .. Items];
            Items.Clear();
            foreach (var entry in shown.Take(MaxEntries)) { Items.Add(entry); }
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
