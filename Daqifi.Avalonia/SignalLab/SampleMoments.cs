using Daqifi.Desktop.Channel;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.SignalLab;

/// <summary>Which inputs of a board have their sample from the same moment.</summary>
/// <remarks>
/// A Nyquist 1 has five converters that measure on the tick, one for each of five inputs. One more converter measures
/// the other inputs after the tick, one after another, and the firmware has their values ready only for the next
/// frame. So in one frame they can be one sample older than the five. See docs/signal-lab-accuracy.md.
/// </remarks>
internal static class SampleMoments
{
    private const string Nyquist1 = "Nq1";

    private static readonly int[] OnTheTick = [4, 8, 10, 12, 14];

    /// <summary>What the user must know before a formula uses <paramref name="inputs"/> together, or an empty text.</summary>
    public static string NoteFor(IEnumerable<IChannel> inputs)
    {
        var analog = inputs.Where(c => c.Type == ChannelType.Analog && string.Equals(c.DeviceName, Nyquist1, StringComparison.OrdinalIgnoreCase))
            .ToLookup(c => OnTheTick.Contains(c.Index));
        return analog[false].FirstOrDefault() is { } late && analog[true].FirstOrDefault() is { } onTheTick
            ? $"{late.Name} can be one sample older than {onTheTick.Name}, so the result is wrong for a fast signal. "
                + "AI4, AI8, AI10, AI12 and AI14 are measured at the same moment."
            : string.Empty;
    }
}
