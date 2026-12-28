using System.Globalization;

namespace Daqifi.SignalLab.Views;

/// <summary>The numbers along an axis: as many digits as two lines need to be different, and no more.</summary>
internal static class Numbers
{
    public static string Of(double value, double step, double low, double high, string unit)
    {
        var isSmall = unit.Length > 0 && Math.Max(Math.Abs(low), Math.Abs(high)) < 0.1;
        var factor = isSmall ? 1000 : 1;
        return $"{Fixed(value * factor, step * factor)} {(isSmall ? "m" : "")}{unit}".TrimEnd();
    }

    public static string Time(double seconds, double step)
    {
        var (factor, unit) = step >= 0.1 ? (1.0, "s") : step >= 1e-4 ? (1e3, "ms") : (1e6, "µs");
        return $"{Fixed(seconds * factor, step * factor)} {unit}";
    }

    private static string Fixed(double value, double step)
    {
        // Not "-0" for a line at zero that the rounding put a little below it.
        if (Math.Abs(value) < step / 1000) { value = 0; }
        return value.ToString("F" + Math.Clamp((int)Math.Ceiling(-Math.Log10(step) - 1e-9), 0, 6), CultureInfo.CurrentCulture);
    }
}
