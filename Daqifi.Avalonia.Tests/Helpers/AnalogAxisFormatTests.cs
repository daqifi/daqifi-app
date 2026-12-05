using System.Globalization;
using Daqifi.Desktop.Helpers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Helpers;

/// <summary>
/// Issue #781: the analog axis wrote its ticks with a fixed <c>"0.###"</c>, so ticks 0.5 mV apart read
/// <c>0.012, 0.012, 0.011, 0.011</c>. These tests pin the replacement: the decimals come from the tick
/// spacing, so neighbouring ticks always differ.
/// </summary>
public class AnalogAxisFormatTests
{
    private static string Format(double value, double step) =>
        AnalogAxis.Format(value, step, CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(5, 0)]
    [InlineData(1, 0)]
    [InlineData(0.5, 1)]
    [InlineData(0.2, 1)]
    [InlineData(0.05, 2)]
    [InlineData(0.01, 2)]
    [InlineData(0.0005, 4)]
    [InlineData(0.0001, 4)]
    [InlineData(0.00005, 5)]
    [InlineData(0.025, 3)]
    public void The_decimals_are_the_fewest_that_write_the_step_exactly(double step, int expected)
    {
        Assert.Equal(expected, AnalogAxis.DecimalsFor(step));
    }

    /// <summary>The issue's verification step 1: steps of 0.5, 0.05 and 0.0005 V give distinct labels.</summary>
    [Theory]
    [InlineData(0.5, -2.0, "-2.0", "-1.5", "-1.0", "-0.5", "0.0", "0.5", "1.0", "1.5", "2.0")]
    [InlineData(0.05, 0.1, "0.10", "0.15", "0.20", "0.25", "0.30", "0.35", "0.40", "0.45", "0.50")]
    [InlineData(0.0005, 0.0100, "0.0100", "0.0105", "0.0110", "0.0115", "0.0120", "0.0125", "0.0130", "0.0135", "0.0140")]
    public void Ticks_one_step_apart_read_as_distinct_labels(double step, double first, params string[] expected)
    {
        // Ticks built the way OxyPlot builds them: by repeated addition, so they carry binary noise.
        var labels = new List<string>();
        var tick = first;
        for (var i = 0; i < expected.Length; i++, tick += step)
        {
            labels.Add(Format(tick, step));
        }

        Assert.Equal(expected, labels);
        Assert.Equal(labels.Count, labels.Distinct().Count());
    }

    /// <summary>The exact values from the issue's screenshot, which <c>"0.###"</c> wrote as 0.012 twice.</summary>
    [Fact]
    public void The_issue_ticks_no_longer_collide()
    {
        Assert.NotEqual(Format(0.0125, 0.0005), Format(0.0120, 0.0005));
        Assert.Equal("0.0125", Format(0.0125, 0.0005));
        Assert.Equal("0.0120", Format(0.0120, 0.0005));
    }

    [Fact]
    public void Float_noise_just_below_zero_reads_zero_not_minus_zero()
    {
        Assert.Equal("0.0000", Format(-1e-18, 0.0005));
        Assert.Equal("0", Format(-1e-12, 1));
    }

    [Fact]
    public void Large_steps_write_whole_numbers()
    {
        Assert.Equal("10", Format(10, 5));
        Assert.Equal("-5", Format(-5, 5));
    }

    [Fact]
    public void The_culture_decides_the_decimal_separator()
    {
        Assert.Equal("0,0115", AnalogAxis.Format(0.0115, 0.0005, CultureInfo.GetCultureInfo("de-DE")));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_missing_step_falls_back_to_a_short_general_format(double step)
    {
        Assert.Equal("1.25", Format(1.25, step));
    }
}
