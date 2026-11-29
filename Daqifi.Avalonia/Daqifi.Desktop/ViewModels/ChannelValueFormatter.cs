using Daqifi.Desktop.Channel;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// Formats a channel's live value the same way everywhere it is shown: the Channels pane tiles and
/// the Live Graph legend.
/// </summary>
public static class ChannelValueFormatter
{
    /// <summary>Shown when the channel has no sample yet.</summary>
    public const string NoValue = "—";

    /// <summary>Formats <paramref name="channel"/>'s current <see cref="IChannel.ActiveSample"/>.</summary>
    public static string Format(IChannel channel) =>
        Format(channel.ActiveSample?.Value, channel.IsAnalog, IsScaled(channel));

    /// <summary>
    /// Formats one value. An analog value has three decimals and the unit "V". A scaled value has no
    /// unit: the scale expression can turn volts into anything (°C, psi, %), and the app does not
    /// know which. A digital value is HIGH or LOW.
    /// </summary>
    public static string Format(double? value, bool isAnalog, bool isScaled)
    {
        if (value is not { } v) return NoValue;
        if (!isAnalog) return v > 0.5 ? "HIGH" : "LOW";
        return isScaled ? $"{v:F3}" : $"{v:F3} V";
    }

    // The same test AbstractChannel.ActiveSample applies before it scales a sample: an active
    // switch over an invalid expression leaves the samples raw, so they are still volts.
    private static bool IsScaled(IChannel channel) =>
        channel.IsScalingActive && channel.HasValidExpression;
}
