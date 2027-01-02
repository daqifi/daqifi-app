using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop;

/// <summary>
/// The inputs the app had selected on each board when it was last used, by serial number (#878).
/// The next connect of the same board turns them on again: the desktop in
/// <see cref="ConnectionManager.Connect"/>, the phone in its connect default (#1200).
/// </summary>
/// <remarks>
/// The settings file keeps the set too, so it is there after a restart of the app, as the rate and
/// the names of the inputs are. It is the app's own set: what the board reports as on is still
/// cleared at the connect (#165). An active profile wins over this set on both shells (#829).
/// <para>
/// An empty set counts only in the run that made it. After a restart a board with no selection
/// starts as a board the app never saw: no input on the desktop, every analog input on the phone
/// (#838). Thread-safe.
/// </para>
/// </remarks>
/// <param name="settings">Where the sets survive a restart; <c>null</c> for nowhere.</param>
internal sealed class ChannelSetMemory(Func<DaqifiSettings?>? settings = null)
{
    private readonly Dictionary<string, List<(ChannelType Type, int Index)>> _setsBySerial =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tells the user about a set that came back from an earlier run.</summary>
    public RestoredInputsNotice Restored { get; } = new();

    /// <summary>
    /// Records <paramref name="selected"/> as the set of the board <paramref name="serial"/>. An
    /// empty set is recorded too: a board the user cleared comes back cleared in this run. A board
    /// with no serial number cannot be told from another one, so nothing is recorded for it.
    /// </summary>
    public void Remember(string? serial, IEnumerable<(ChannelType Type, int Index)> selected)
    {
        if (string.IsNullOrWhiteSpace(serial)) { return; }
        var set = selected.Distinct().ToList();
        lock (_setsBySerial)
        {
            _setsBySerial[serial] = set;
        }

        settings?.Invoke()?.RememberChannelSet(serial, set);
        Restored.Remove(serial);
    }

    /// <summary>
    /// The set recorded for the board <paramref name="serial"/>, in this run or else in an earlier
    /// one; <c>null</c> if there is none.
    /// </summary>
    public IReadOnlyList<(ChannelType Type, int Index)>? Recall(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) { return null; }
        lock (_setsBySerial)
        {
            if (_setsBySerial.TryGetValue(serial, out var set)) { return set; }
        }

        return settings?.Invoke()?.RememberedChannelSet(serial);
    }

    /// <summary>
    /// The caller turns on <paramref name="channels"/>, the set that <see cref="Recall"/> gave: says so to the user
    /// when it is from an earlier run, and gives the device the rate of the profile that the set ran at. That
    /// profile is not active after a restart, and without its rate the inputs of a vibration setup came back at
    /// 100 Hz. A profile that is active is applied again after this and wins.
    /// </summary>
    public void BringBack(IStreamingDevice device, IReadOnlyList<IChannel> channels)
    {
        var chosen = device.StreamingFrequency;
        var memory = settings?.Invoke();
        if (memory?.RememberedProfileRate(device.DeviceSerialNo) is { } hz)
        {
            device.StreamingFrequency = Math.Clamp(hz, 1, device.MaxStreamingFrequency);
            memory.NoteProfileRate(device.DeviceSerialNo, hz);
        }

        if (!IsFromEarlierRun(device.DeviceSerialNo)) { return; }

        Restored.Add(device, channels, startClean: () =>
        {
            // A rate that the user picks removes the one of the profile, also when it is the same rate.
            if (memory?.RememberedProfileRate(device.DeviceSerialNo) is null) { return; }
            device.StreamingFrequency = chosen;
            memory.NoteProfileRate(device.DeviceSerialNo, null);
        });
    }

    /// <summary>Whether <see cref="Recall"/> gives a set that no connect or run of this run of the app has recorded.</summary>
    public bool IsFromEarlierRun(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) { return false; }
        lock (_setsBySerial)
        {
            return !_setsBySerial.ContainsKey(serial);
        }
    }
}
