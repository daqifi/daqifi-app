using Avalonia.Media;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using OxyPlot;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

public sealed class CursorTests
{
    private static List<DataPoint> Line(params double[] values) => [.. values.Select((value, n) => new DataPoint(n * 10, value))];

    private static CursorMeasurement Of(List<DataPoint> points, double a, double b) => CursorMeasurement.Of(points.ToArray(), a, b);

    [Fact]
    public void Measurement_IsOfTheSamplesFromOneCursorToTheOther_WithBothEnds()
    {
        var measured = Of(Line(9, 1, 2, 3, 4, 9), 10, 40);
        Assert.Equal((1, 4, 3), (measured.ValueA, measured.ValueB, measured.Delta));
        Assert.Equal(4, measured.Between.Count);
        Assert.Equal(2.5, measured.Between.Mean);
        Assert.Equal(3, measured.Between.PeakToPeak);
        Assert.Equal(Math.Sqrt(7.5), measured.Between.Rms, 1e-12);
    }

    [Fact]
    public void Measurement_WithTheCursorsSwapped_ChangesOnlyTheSign()
    {
        var line = Line(9, 1, 2, 3, 4, 9);
        Assert.Equal(-Of(line, 10, 40).Delta, Of(line, 40, 10).Delta);
        Assert.Equal(Of(line, 10, 40).Between, Of(line, 40, 10).Between);
    }

    [Theory]
    [InlineData(14, 1)]
    [InlineData(16, 2)]
    [InlineData(-4, 9)]
    [InlineData(-30, double.NaN)]
    [InlineData(80, double.NaN)]
    public void Value_IsOfTheNearestSample_AndNothingPastTheEnds(double at, double expected) =>
        Assert.Equal(expected, Of(Line(9, 1, 2, 3), at, 0).ValueA);

    /// <summary>A line with a break: the break is not a sample, and in the middle of it the line has no value.</summary>
    [Fact]
    public void Measurement_GoesOverABreakInTheLine()
    {
        List<DataPoint> points = [new(0, 1), new(10, 2), DataPoint.Undefined, new(500, 3), new(510, double.NaN), new(520, 5)];
        var measured = Of(points, 0, 520);
        Assert.Equal(4, measured.Between.Count);
        Assert.Equal(11 / 4.0, measured.Between.Mean);
        Assert.True(double.IsNaN(Of(points, 250, 0).ValueA));
        Assert.Equal(2, Of(points, 15, 0).ValueA);
        Assert.Equal(3, Of(points, 495, 0).ValueA);
    }

    [Fact]
    public void Measurement_OfNothing_HasNoValues()
    {
        Assert.Equal(0, Of([], 0, 10).Between.Count);
        Assert.True(double.IsNaN(Of([], 0, 10).ValueA));
        Assert.Equal(0, Of([DataPoint.Undefined, DataPoint.Undefined], 0, 10).Between.Count);
        Assert.Equal(0, Of(Line(1, 2, 3), 12, 18).Between.Count);
    }

    /// <summary>The search of the place gives the same as a look at each point, wherever the breaks are.</summary>
    [Fact]
    public void Measurement_FindsTheSamePlaceAsALookAtEachPoint()
    {
        var random = new Random(5);
        for (var run = 0; run < 300; run++)
        {
            var points = new List<DataPoint>();
            for (var n = 0; n < random.Next(1, 40); n++)
            {
                points.Add(random.Next(4) == 0 ? DataPoint.Undefined : new DataPoint(n * 10, n));
            }

            var (a, b) = (random.Next(-20, 400), random.Next(-20, 400));
            var expected = points.Where(p => p.X >= Math.Min(a, b) && p.X <= Math.Max(a, b)).Select(p => p.Y).ToArray();
            Assert.Equal(SampleStatistics.Of(expected), Of(points, a, b).Between);
        }
    }

    [Fact]
    public void Cursors_GoToSamples_AndMeasureEachLine()
    {
        var cursors = new CursorsViewModel(() =>
        [
            new CursorSource("AI0", Brushes.Red, "V", Line([.. Enumerable.Range(0, 100).Select(n => n / 100.0)])),
            new CursorSource("AI1", Brushes.Blue, "", Line(5, 5, 5), IsExact: false),
        ], secondsPerUnit: 0.001) { IsOn = true };
        cursors.Place(0, 900);
        cursors.Measure();
        Assert.Equal((300, 600), (cursors.A, cursors.B));
        Assert.Equal(("300.00 ms", "3.333 Hz"), (cursors.DeltaTime, cursors.Rate));
        Assert.Equal(["AI0", "AI1"], cursors.Rows.Select(row => row.Name));
        Assert.Equal(("300.0 mV", "600.0 mV", "300.0 mV", "450.0 mV"),
            (cursors.First!.A, cursors.First.B, cursors.First.Delta, cursors.First.Mean));
        // The second line stopped before the cursors.
        Assert.Equal(("—", "—", "—"), (cursors.Rows[1].A, cursors.Rows[1].Delta, cursors.Rows[1].Mean));

        cursors.Move(isB: true, 123.4);
        cursors.Step(isB: false, 5);
        Assert.Equal((350, 120), (cursors.A, cursors.B));
        cursors.Move(isB: false, 0);
        cursors.Measure();
        Assert.Equal("≈5.000", cursors.Rows[1].Mean);

        cursors.IsOn = false;
        Assert.Empty(cursors.Rows);
        Assert.True(double.IsNaN(cursors.A));
    }

    /// <summary>The live graph has a break where samples are missing. The keys must bring the user to the other side.</summary>
    [Theory]
    [InlineData(10, 1, 50)]
    [InlineData(50, -1, 10)]
    [InlineData(0, 2, 50)]
    [InlineData(60, -3, 0)]
    [InlineData(0, 10, 60)]
    [InlineData(60, -10, 0)]
    [InlineData(60, 1, 60)]
    [InlineData(30, 1, 50)]
    [InlineData(30, -1, 10)]
    public void Step_GoesOverABreak(double from, int samples, double expected)
    {
        DataPoint[] points = [DataPoint.Undefined, new(0, 1), new(10, 1), DataPoint.Undefined, DataPoint.Undefined, new(50, 1), new(60, 1), DataPoint.Undefined];
        var cursors = new CursorsViewModel(() => [new CursorSource("AI0", Brushes.Red, "V", points)], secondsPerUnit: 1) { IsOn = true };
        cursors.Place(0, 60);
        cursors.Move(isB: false, from);
        Assert.Equal(from, cursors.A);
        cursors.Step(isB: false, samples);
        Assert.Equal(expected, cursors.A);
    }

    [Theory]
    [InlineData(0.12034567, "120.35 ms")]
    [InlineData(1.2034567, "1.2035 s")]
    [InlineData(0.000025, "25.000 µs")]
    [InlineData(-0.5, "-500.00 ms")]
    [InlineData(0, "0.0000 s")]
    public void Duration_HasFiveDigits(double seconds, string expected) => Assert.Equal(expected, LabFormat.Duration(seconds));
}
