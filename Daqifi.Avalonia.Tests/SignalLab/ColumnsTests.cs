using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

public sealed class ColumnsTests
{
    /// <summary>The search must find the same end as a look at each sample, also with gaps and at the last sample.</summary>
    [Fact]
    public void EndOf_IsTheSameAsALookAtEachSample()
    {
        var random = new Random(4);
        for (var run = 0; run < 2000; run++)
        {
            var seconds = new double[random.Next(1, 60)];
            for (var i = 1; i < seconds.Length; i++) { seconds[i] = seconds[i - 1] + (random.Next(8) == 0 ? 5 : random.NextDouble()); }
            var first = random.Next(seconds.Length);
            var to = seconds[first] + random.NextDouble() * 12;
            var expected = first + 1;
            while (expected < seconds.Length && seconds[expected] < to) { expected++; }

            Assert.Equal(expected, Columns.EndOf(seconds, first, to));
        }
    }

    [Fact]
    public void Extremes_AreThePlacesOfTheLowestAndTheHighest()
    {
        double[] values = [9, 2, 2, 5, 7, 7, 1, 8];

        Assert.Equal((1, 4), Columns.Extremes(values, 1, 6));
        Assert.Equal((3, 3), Columns.Extremes(values, 3, 4));
        Assert.Equal((6, 0), Columns.Extremes(values, 0, 8));
    }
}
