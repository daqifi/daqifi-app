// Avalonia-only: no upstream counterpart, so no @port marker.

using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop;

/// <summary>
/// The inputs the app had selected on each board when it last left this run, by serial number
/// (#878). A connect of the same board later in the run turns them on again: the desktop in
/// <see cref="ConnectionManager.Connect"/>, the phone in its connect default (#1200).
/// </summary>
/// <remarks>
/// In memory only, on purpose. The first connect of a board in a run still starts from the app's
/// own set (#165 on the desktop, every analog input on the phone, #838), so a new run never
/// inherits a set that nobody chose in it. A channel set that must survive a restart is a profile,
/// and an active profile wins over this set on both shells (#829). Thread-safe.
/// </remarks>
internal sealed class ChannelSetMemory
{
    private readonly Dictionary<string, List<(ChannelType Type, int Index)>> _setsBySerial =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records <paramref name="selected"/> as the set of the board <paramref name="serial"/>. An
    /// empty set is recorded too: a board the user cleared comes back cleared. A board with no
    /// serial number cannot be told from another one, so nothing is recorded for it.
    /// </summary>
    public void Remember(string? serial, IEnumerable<(ChannelType Type, int Index)> selected)
    {
        if (string.IsNullOrWhiteSpace(serial)) { return; }
        var set = selected.Distinct().ToList();
        lock (_setsBySerial)
        {
            _setsBySerial[serial] = set;
        }
    }

    /// <summary>The set recorded for the board <paramref name="serial"/>, or <c>null</c> if this run has not seen it leave.</summary>
    public IReadOnlyList<(ChannelType Type, int Index)>? Recall(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) { return null; }
        lock (_setsBySerial)
        {
            return _setsBySerial.TryGetValue(serial, out var set) ? set : null;
        }
    }
}
