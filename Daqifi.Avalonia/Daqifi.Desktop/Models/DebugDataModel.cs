using System.Collections.ObjectModel;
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

    /// <summary>How this collection, which a view shows, reaches the UI thread.</summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    [ObservableProperty]
    private ObservableCollection<DebugDataModel> _entries = new();

    [ObservableProperty]
    private DebugDataModel? _latestEntry;

    // The entries that the UI thread has not taken yet, and whether it was asked to take them.
    // Both are read and written under the lock of the queue.
    private readonly Queue<DebugDataModel> _pending = new();
    private bool _isUpdateQueued;

    /// <summary>
    /// Shows <paramref name="entry"/> as the newest one. Does not wait for the UI thread: the caller
    /// is the thread that reads the stream, and a reader that waits for a busy UI loses frames.
    /// </summary>
    public void AddEntry(DebugDataModel entry)
    {
        lock (_pending)
        {
            // The list would drop the older ones too, so a UI that stops cannot fill the memory.
            if (_pending.Count == MaxEntries) { _pending.Dequeue(); }
            _pending.Enqueue(entry);

            if (_isUpdateQueued) { return; }
            _isUpdateQueued = true;
        }

        if (UiThread.IsCurrent)
        {
            ShowPending();
            return;
        }

        // Background, so that frames that come faster than the UI shows them do not hold up clicks.
        UiThread.Post(ShowPending, DispatcherPriority.Background);
    }

    private void ShowPending()
    {
        DebugDataModel[] added;
        lock (_pending)
        {
            _isUpdateQueued = false;
            added = [.. _pending];
            _pending.Clear();
        }

        // Clear() can have taken them.
        if (added.Length == 0) { return; }

        foreach (var entry in added) { Entries.Insert(0, entry); }
        while (Entries.Count > MaxEntries) { Entries.RemoveAt(Entries.Count - 1); }
        LatestEntry = added[^1];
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
}
