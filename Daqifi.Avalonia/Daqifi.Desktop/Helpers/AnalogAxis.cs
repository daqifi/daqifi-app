using System.Globalization;
using OxyPlot.Axes;

namespace Daqifi.Desktop.Helpers;

/// <summary>
/// The analog (volts) Y axis of the Live Graph, the Logged Data plot and the mobile session plot. Each
/// label carries exactly the decimals that the tick spacing needs, so two ticks never share a label
/// and all labels on the axis have the same number of decimals (<c>0.0100, 0.0105 … 0.0125</c>).
/// </summary>
/// <remarks>
/// Issue #781: a fixed <c>StringFormat = "0.###"</c> rounded ticks 0.5 mV apart to three decimals, so a
/// signal between 10.0 mV and 12.5 mV read <c>0.012, 0.012, 0.011, 0.011, 0.01</c>.
/// </remarks>
public sealed class AnalogAxis : LinearAxis
{
    /// <summary>The most decimals a label carries (the limit of <see cref="Math.Round(double, int)"/>).</summary>
    public const int MAX_DECIMALS = 15;

    /// <summary>The format used when there is no valid tick spacing yet (before the first layout).</summary>
    private const string FALLBACK_FORMAT = "0.####";

    /// <inheritdoc />
    protected override string FormatValueOverride(double x) => Format(x, ActualMajorStep, ActualCulture);

    /// <summary>
    /// The fewest decimals that write every multiple of <paramref name="step"/> exactly: 1 for 0.5,
    /// 2 for 0.05, 4 for 0.0005, 0 for 1 or more.
    /// </summary>
    public static int DecimalsFor(double step)
    {
        if (!double.IsFinite(step) || step <= 0)
        {
            return 0;
        }

        for (var decimals = 0; decimals < MAX_DECIMALS; decimals++)
        {
            var scaled = step * Math.Pow(10, decimals);
            // A relative tolerance absorbs binary noise such as 0.0005 * 10^4 = 5.000000000000001.
            if (Math.Abs(scaled - Math.Round(scaled)) <= 1e-9 * scaled)
            {
                return decimals;
            }
        }

        return MAX_DECIMALS;
    }

    /// <summary>
    /// Writes the tick value <paramref name="value"/> with the decimals that <paramref name="step"/>
    /// needs (see <see cref="DecimalsFor"/>). A value that rounds to zero reads <c>0</c>, never
    /// <c>-0</c>.
    /// </summary>
    public static string Format(double value, double step, IFormatProvider culture)
    {
        if (!double.IsFinite(step) || step <= 0)
        {
            return value.ToString(FALLBACK_FORMAT, culture);
        }

        var decimals = DecimalsFor(step);
        // Adding 0.0 turns -0 into 0, so float noise just below zero does not print "-0.000".
        var rounded = Math.Round(value, decimals) + 0.0;
        return rounded.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), culture);
    }
}
