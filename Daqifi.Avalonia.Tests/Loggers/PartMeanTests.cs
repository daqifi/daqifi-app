using Daqifi.Desktop.Logger;
using OxyPlot;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>The same hard cases as <see cref="VisibleRangeStatsTests"/> has, for a mean from parts.</summary>
public sealed class PartMeanTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void The_mean_survives_values_that_cancel(int perPart) =>
        Assert.Equal(1.0 / 3, PartMean.Over(Parts(perPart, 1e16, 1, -1e16), 0, 10));

    [Theory]
    [InlineData(1e308)]
    [InlineData(-1e308)]
    [InlineData(double.MaxValue)]
    public void The_mean_survives_a_sum_that_would_overflow(double reading)
    {
        foreach (var perPart in new[] { 1, 7, 100 })
        {
            var mean = PartMean.Over(Parts(perPart, [.. Enumerable.Repeat(reading, 100)]), 0, 200)!.Value;
            Assert.Equal(1, mean / reading, 12);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void The_mean_survives_large_values_of_opposite_signs(int perPart) =>
        Assert.Equal(0.0, PartMean.Over(Parts(perPart, double.MaxValue, -double.MaxValue), 0, 10));

    [Fact]
    public void A_part_that_is_only_partly_in_the_range_does_not_count()
    {
        var parts = Parts(2, 1, 6, 1, 2, 1, 1);

        Assert.Equal(1.25, PartMean.Over(parts, 1, 5));
        Assert.Null(PartMean.Over(parts, 3, 4));
    }

    [Fact]
    public void A_reading_that_is_not_finite_does_not_count() =>
        Assert.Equal(2, PartMean.Over(Parts(4, 1, double.PositiveInfinity, double.NaN, 3), 0, 10));

    private static List<PartMean> Parts(int perPart, params double[] values)
    {
        var parts = new List<PartMean>();
        foreach (var chunk in values.Select((y, x) => new DataPoint(x, y)).Chunk(perPart))
        {
            var part = new PartMean();
            foreach (var point in chunk) { part.Add(point); }
            parts.Add(part);
        }

        return parts;
    }
}
