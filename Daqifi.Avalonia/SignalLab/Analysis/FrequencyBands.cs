using System.Globalization;

namespace Daqifi.SignalLab.Analysis;

/// <summary>Which bands of frequencies to measure.</summary>
public enum BandKind
{
    /// <summary>Each band ends at two times the frequency where it starts.</summary>
    Octave,

    /// <summary>Three bands in each octave.</summary>
    ThirdOctave,

    /// <summary>The bands that the user wrote.</summary>
    Own,
}

/// <summary>A band of frequencies.</summary>
/// <param name="Name">The frequency in its middle, as a round number, or both of its ends.</param>
public readonly record struct FrequencyBand(double FromHz, double ToHz, string Name)
{
    public double WidthHz => ToHz - FromHz;
}

/// <summary>The bands that a user can choose.</summary>
/// <param name="Own">The bands of the user, for <see cref="BandKind.Own"/>.</param>
public sealed record BandChoice(BandKind Kind, IReadOnlyList<FrequencyBand>? Own = null);

/// <summary>
/// The bands of an octave and of a third of one. Their middles are 1000 Hz x 10^(n/10), or 10^(3n/10) for a whole octave, as
/// in IEC 61260-1 with its base-10 system. Only the places of the bands are from there: see <see cref="RecordedBands"/>.
/// </summary>
public static class FrequencyBands
{
    /// <summary>The round numbers of the ten third-octaves in a decade.</summary>
    private static readonly double[] RoundNumbers = [1, 1.25, 1.6, 2, 2.5, 3.15, 4, 5, 6.3, 8];

    /// <summary>The bands that are between the two frequencies with all of their width, the lowest first.</summary>
    public static IEnumerable<FrequencyBand> Between(BandKind kind, double lowestHz, double highestHz)
    {
        if (!(lowestHz > 0) || !double.IsFinite(highestHz)) { yield break; }
        // The middles are at 10^(n/10) Hz. 1000 Hz is n = 30, which is an octave too.
        var step = kind == BandKind.Octave ? 3 : 1;
        var n = (int)Math.Floor(10 * Math.Log10(lowestHz) / step) * step;
        for (; ; n += step)
        {
            var (from, to) = (Math.Pow(10, (n - step / 2.0) / 10), Math.Pow(10, (n + step / 2.0) / 10));
            if (to > highestHz) { yield break; }
            if (from >= lowestHz) { yield return new FrequencyBand(from, to, NameOf(n)); }
        }
    }

    private static string NameOf(int n)
    {
        var decade = (int)Math.Floor(n / 10.0);
        var hz = RoundNumbers[n - 10 * decade] * Math.Pow(10, decade);
        return hz >= 1000 ? $"{(hz / 1000).ToString("G4", CultureInfo.CurrentCulture)} kHz" : $"{hz.ToString("G4", CultureInfo.CurrentCulture)} Hz";
    }
}
