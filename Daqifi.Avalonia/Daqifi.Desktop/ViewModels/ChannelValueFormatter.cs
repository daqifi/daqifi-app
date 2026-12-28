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

    /// <summary>The decimals of a value in volts, and the fewest of a scaled value.</summary>
    internal const int Decimals = 3;

    /// <summary>Formats <paramref name="channel"/>'s current <see cref="IChannel.ActiveSample"/>.</summary>
    public static string Format(IChannel channel)
    {
        // One read: the value and whether it was scaled come from the same sample (DataSample.IsScaled).
        // The current scaling settings are not the answer, because the user can switch scaling
        // between samples, and the reader thread can publish a newer sample at any moment.
        var sample = channel.ActiveSample;
        return Format(sample?.Value, channel.IsAnalog, sample?.IsScaled == true, sample?.ScaledDecimals ?? Decimals, sample?.ScaledUnit);
    }

    /// <summary>
    /// Formats one value. An analog value has three decimals and the unit "V". A scaled value has
    /// <paramref name="scaledUnit"/>, the unit that the user gave, or none: the scale expression can turn volts
    /// into anything (°C, psi, %), and the app does not know which. It has <paramref name="scaledDecimals"/> decimals, which come from the expression and
    /// not from the value, so the width of the text does not jump while the value changes. A digital
    /// value is HIGH or LOW.
    /// </summary>
    public static string Format(double? value, bool isAnalog, bool isScaled, int scaledDecimals = Decimals, string? scaledUnit = null)
    {
        if (value is not { } v) return NoValue;
        if (!isAnalog) return v > 0.5 ? "HIGH" : "LOW";
        return isScaled ? WithUnit(v.ToString(ScaledFormat(scaledDecimals)), scaledUnit) : $"{v:F3} V";
    }

    /// <summary><paramref name="number"/> with its unit after it, when there is one.</summary>
    internal static string WithUnit(string number, string? unit) => string.IsNullOrEmpty(unit) ? number : $"{number} {unit}";

    /// <summary>The format of a scaled value with <paramref name="decimals"/> decimals.</summary>
    internal static string ScaledFormat(int decimals) => decimals switch
    {
        <= Decimals => "F3",
        4 => "F4",
        5 => "F5",
        _ => "F6",
    };
}
