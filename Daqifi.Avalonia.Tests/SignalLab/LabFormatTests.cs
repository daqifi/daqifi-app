using System.Globalization;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

public class LabFormatTests
{
    public LabFormatTests() => CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

    [Theory]
    [InlineData(1.23456, "V", "1.235 V")]
    [InlineData(-12.3456, "V", "-12.35 V")]
    [InlineData(0.0123456, "V", "12.35 mV")]
    [InlineData(0.99997, "V", "1.000 V")]
    [InlineData(0.0000012, "V", "1.200 µV")]
    [InlineData(1e-15, "V", "0.000 nV")]
    [InlineData(0, "V", "0.000 V")]
    [InlineData(1234.5, "V", "1234 V")]
    [InlineData(0.0123456, "", "0.01235")]
    [InlineData(0.0298, "", "0.02980")]
    [InlineData(0.123456, "", "0.1235")]
    [InlineData(0.0000123, "", "1.230E-5")]
    [InlineData(12345678, "", "1.235E+7")]
    [InlineData(double.NaN, "V", "—")]
    public void Value_HasFourDigits(double value, string unit, string expected) =>
        Assert.Equal(expected, LabFormat.Value(value, unit));

    [Theory]
    [InlineData(50.0123, 0.244, "50.01 Hz")]
    [InlineData(50.0123, 13.7, "50 Hz")]
    [InlineData(1234.56, 0.244, "1.23456 kHz")]
    [InlineData(0.012345, 0.000244, "0.01235 Hz")]
    [InlineData(1.0 / 65536, 1.0 / 65536, "0.000015 Hz")]
    [InlineData(1234.56, 13.7, "1.235 kHz")]
    public void Frequency_HasTheDigitsThatTheBinsCanTellApart(double hz, double bin, string expected) =>
        Assert.Equal(expected, LabFormat.Frequency(hz, bin));

    [Theory]
    [InlineData(500, 10, 50)]
    [InlineData(1759, 8, 500)]
    [InlineData(0.5, 5, 0.1)]
    [InlineData(1, 1, 1)]
    [InlineData(0, 5, 1)]
    [InlineData(double.NaN, 5, 1)]
    public void Step_IsARoundNumber(double span, int most, double expected) =>
        Assert.Equal(expected, AxisScale.Step(span, most), 1e-12);

    [Fact]
    public void Lines_IncludeBothEnds()
    {
        Assert.Equal([-0.2, -0.1, 0, 0.1, 0.2, 0.3], AxisScale.Lines(-0.2, 0.3, 0.1).Select(v => Math.Round(v, 9)));
        Assert.Equal([0.5, 1, 2, 5, 10, 20], AxisScale.LogLines(0.4, 20).Select(l => Math.Round(l.Value, 9)));
        Assert.Equal([1.0, 10], AxisScale.LogLines(0.4, 20).Where(l => l.IsDecade).Select(l => l.Value));
    }

    [Fact]
    public void SteadyRange_GrowsAtOnce_AndShrinksOnlyAfterAWhile()
    {
        var range = new SteadyRange(holdSeconds: 2);
        range.Fit(-80, 0, 0);
        range.Fit(-100, 20, 0.1);
        Assert.Equal((-100, 20), (range.Low, range.High));

        range.Fit(-80, 0, 1);
        range.Fit(-80, 0, 2.9);
        Assert.Equal((-100, 20), (range.Low, range.High));
        range.Fit(-80, 0, 3.1);
        Assert.Equal((-80, 0), (range.Low, range.High));

        // A wide frame starts the wait again.
        range.Fit(-80, 20, 4);
        range.Fit(-80, 0, 5);
        range.Fit(-80, 20, 6.5);
        range.Fit(-80, 0, 7.1);
        Assert.Equal(20, range.High);
    }

    /// <summary>The number keyboard of a phone can have the point only, also where the language has a comma.</summary>
    [Theory]
    [InlineData("de-DE", "3,5", true, 3.5)]
    [InlineData("de-DE", "-3.5", true, -3.5)]
    [InlineData("en-US", "3.5", true, 3.5)]
    [InlineData("en-US", "3,5", false, 0)]
    [InlineData("en-US", "", false, 0)]
    [InlineData("en-US", "NaN", false, 0)]
    public void A_typed_number_can_have_a_point_in_each_language(string culture, string text, bool isNumber, double expected)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);

        Assert.Equal(isNumber, LabFormat.TryRead(text, out var value));
        if (isNumber) { Assert.Equal(expected, value); }
    }
}
