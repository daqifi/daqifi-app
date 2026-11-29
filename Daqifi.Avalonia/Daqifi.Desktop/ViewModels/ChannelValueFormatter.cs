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
    public static string Format(IChannel channel)
    {
        // The sample first, then whether it was scaled: see IChannel.IsActiveSampleScaled. The current
        // scaling settings are not the answer, because the user can switch scaling between samples.
        var value = channel.ActiveSample?.Value;
        return Format(value, channel.IsAnalog, channel.IsActiveSampleScaled);
    }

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
}
