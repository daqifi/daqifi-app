// Downstream addition (#662) — no upstream counterpart, so no `// @port:` marker.

using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// The gaps in the streams of one recording's devices, from its start to its end (#662).
/// </summary>
/// <remarks>
/// It takes the difference of two totals that a device never resets. The device's own
/// <see cref="AbstractStreamingDevice.StreamGapCount"/> starts at zero with the stream and not with the
/// recording, so a recording that starts in a preview would get the gaps from before it.
/// </remarks>
internal sealed class RecordingGaps
{
    private readonly Dictionary<AbstractStreamingDevice, (long Gaps, TimeSpan Time)> _before = [];

    /// <summary>Starts to count for the device of each channel. A device that is here already keeps its start.</summary>
    internal void Add(IEnumerable<IChannel> channels)
    {
        lock (_before)
        {
            foreach (var channel in channels)
            {
                if (channel is AbstractChannel { Owner: AbstractStreamingDevice device }) { _before.TryAdd(device, device.TotalGaps); }
            }
        }
    }

    /// <summary>The gaps until now, of all devices together. Null when no device counts them.</summary>
    internal (long Gaps, TimeSpan Time)? Count()
    {
        lock (_before)
        {
            if (_before.Count == 0) { return null; }
            var (gaps, time) = (0L, TimeSpan.Zero);
            foreach (var (device, before) in _before)
            {
                var now = device.TotalGaps;
                gaps += now.Gaps - before.Gaps;
                time += now.Time - before.Time;
            }

            return (gaps, time);
        }
    }
}
