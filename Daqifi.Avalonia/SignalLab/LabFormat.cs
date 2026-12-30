using System.Globalization;

namespace Daqifi.SignalLab;

/// <summary>How the lab writes numbers: enough digits to be useful, and no more than are true.</summary>
public static class LabFormat
{
    private static readonly (double Factor, string Prefix)[] Prefixes = [(1, ""), (1e-3, "m"), (1e-6, "µ"), (1e-9, "n")];

    /// <summary>
    /// The number that the user typed. Also with a point where the language of the system has a comma: the number
    /// keyboard of a phone can have the point only.
    /// </summary>
    public static bool TryRead(string? text, out double value) =>
        (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
         || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        && double.IsFinite(value);

    /// <summary>A frequency, with the digits that a bin of <paramref name="binWidthHz"/> can tell apart.</summary>
    public static string Frequency(double hz, double binWidthHz)
    {
        var (value, unit) = Math.Abs(hz) >= 1000 ? (hz / 1000, "kHz") : (hz, "Hz");
        // A peak is between two bins, and its place is good to about a tenth of one.
        var step = binWidthHz / 10 * (unit == "kHz" ? 1e-3 : 1);
        var digits = step > 0 ? Math.Clamp((int)Math.Ceiling(-Math.Log10(step)), 0, 6) : 0;
        return $"{value.ToString("F" + digits, CultureInfo.CurrentCulture)} {unit}";
    }

    /// <summary>A value with four digits: <c>1.234 V</c>, <c>12.34 mV</c>. A value with no unit gets no prefix.</summary>
    public static string Value(double value, string unit)
    {
        if (!double.IsFinite(value)) { return "—"; }
        var size = Math.Abs(value);
        if (unit.Length == 0 && size is > 0 and < 1)
        {
            // Zeros at the end stay, so that the digits of a list are in line.
            return value.ToString(size < 1e-4 ? "0.000E+0" : "F" + (3 - (int)Math.Floor(Math.Log10(size))), CultureInfo.CurrentCulture);
        }

        var (factor, prefix) = (1.0, string.Empty);
        if (unit.Length > 0 && size > 0)
        {
            (factor, prefix) = Prefixes.FirstOrDefault(p => size >= p.Factor * 0.99995, Prefixes[^1]);
        }

        var scaled = value / factor;
        var whole = Math.Abs(scaled) < 1 ? 1 : (int)Math.Floor(Math.Log10(Math.Abs(scaled)) + 1e-5) + 1;
        var text = whole > 6
            ? scaled.ToString("0.###E+0", CultureInfo.CurrentCulture)
            : scaled.ToString("F" + Math.Clamp(4 - whole, 0, 3), CultureInfo.CurrentCulture);
        return unit.Length == 0 ? text : $"{text} {prefix}{unit}";
    }

    /// <summary>A measured time with five digits: <c>120.35 ms</c>, <c>1.2035 s</c>.</summary>
    public static string Duration(double seconds)
    {
        var size = Math.Abs(seconds);
        var (factor, unit) = size is >= 1 or 0 ? (1.0, "s") : size >= 1e-3 ? (1e3, "ms") : (1e6, "µs");
        return $"{Digits(seconds * factor, 5)} {unit}";
    }

    /// <summary>A measured frequency with four digits: <c>8.313 Hz</c>, <c>1.250 kHz</c>.</summary>
    public static string Rate(double hz) => hz >= 1000 ? $"{Digits(hz / 1000, 4)} kHz" : $"{Digits(hz, 4)} Hz";

    /// <summary>A part of 1, in percent. An empty text when there is no number to show.</summary>
    public static string Percent(double? part, int digits = 3) =>
        part is not { } value ? string.Empty : double.IsFinite(value) ? $"{Digits(value * 100, digits)} %" : "—";

    public static string Decibels(double? decibels) =>
        decibels is not { } value ? string.Empty : double.IsFinite(value) ? $"{value.ToString("F1", CultureInfo.CurrentCulture)} dB" : "—";

    private static string Digits(double value, int digits)
    {
        var whole = value == 0 ? 1 : (int)Math.Floor(Math.Log10(Math.Abs(value)) + 1e-9) + 1;
        return value.ToString("F" + Math.Clamp(digits - whole, 0, 6), CultureInfo.CurrentCulture);
    }

    /// <summary>A value that can be wrong by <paramref name="doubt"/>. It gets a sign when that is more than the digits hide.</summary>
    public static string Value(double value, string unit, double doubt) =>
        (doubt > 0.001 * Math.Abs(value) ? "≈" : string.Empty) + Value(value, unit);

    public static string Seconds(double seconds) => seconds < 1
        ? $"{(seconds * 1000).ToString("F0", CultureInfo.CurrentCulture)} ms"
        : $"{seconds.ToString(seconds < 10 ? "F1" : "F0", CultureInfo.CurrentCulture)} s";
}
