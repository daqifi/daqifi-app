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

    [Fact]
    public void Statistics_OfTwoBlocks_AreThoseOfOne()
    {
        var random = new Random(8);
        double[] values = [.. Enumerable.Range(0, 1000).Select(_ => 1000 + random.NextDouble())];
        foreach (var cut in new[] { 0, 1, 2, 500, 999, 1000 })
        {
            var (all, both) = (SampleStatistics.Of(values), SampleStatistics.Of(values.AsSpan(0, cut)).With(SampleStatistics.Of(values.AsSpan(cut))));
            Assert.Equal((all.Count, all.Minimum, all.Maximum), (both.Count, both.Minimum, both.Maximum));
            Assert.Equal(all.Mean, both.Mean, 1e-11);
            Assert.Equal(all.Deviation, both.Deviation, 1e-11);
            Assert.Equal(all.Rms, both.Rms, 1e-11);
        }
    }

    /// <summary>The plot of a long recording has some of the samples. The numbers must become those of all of them.</summary>
    [Fact]
    public async Task LongRecording_GetsTheNumbersOfAllItsSamples()
    {
        double[] values = [.. Enumerable.Range(0, 1000).Select(n => n % 10 == 0 ? 10.0 : 1)];
        var recording = new ArrayRecording(values);
        var plotted = Enumerable.Range(0, 100).Select(n => new DataPoint(n * 10, 10)).ToList();
        var reads = 0;
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        CursorSource Source(int channel, bool isExact = false) => new($"AI{channel}", Brushes.Red, "V", plotted, isExact)
        {
            MeanBetween = (_, _) => 7,
            Exact = new ExactRead(channel, (from, to, token) =>
            {
                Interlocked.Increment(ref reads);
                return RecordedStatistics.Between(recording, new SignalKey("1", $"AI{channel}"), ArrayRecording.T0 + (long)(from * 10_000), ArrayRecording.T0 + (long)(to * 10_000), token);
            }),
        };
        var lines = new List<CursorSource> { Source(0), Source(1) };
        var dragEnds = new TaskCompletionSource();
        var cursors = new CursorsViewModel(() => lines, secondsPerUnit: 0.001, posted.Enqueue) { IsOn = true, Settled = Settled };
        // As Task.Delay does: WaitAsync alone takes no notice of a cancelled token once the drag has ended.
        Task Settled(CancellationToken token) => token.IsCancellationRequested ? Task.FromCanceled(token) : dragEnds.Task.WaitAsync(token);
        cursors.Place(0, 900);
        cursors.Measure();
        Assert.Equal(("≈7.000 V", "≈10.00 V", true), (cursors.Rows[1].Mean, cursors.Rows[1].Rms, cursors.IsReading));
        Assert.Contains("reads all the samples now", cursors.Rows[1].Hint);
        // A drag: the read of the place before must not count.
        cursors.Move(isB: true, 700);
        cursors.Measure();
        cursors.Measure();
        dragEnds.SetResult();
        await Finish();

        // From 300 to 700 with both ends: 41 samples of 10 V and 360 of 1 V.
        Assert.Equal((2, false), (reads, cursors.IsReading));
        Assert.Equal(["1.920 V", "1.920 V"], cursors.Rows.Select(row => row.Mean));
        Assert.Equal(("3.335 V", "9.000 V"), (cursors.Rows[0].Rms, cursors.Rows[0].PeakToPeak));
        Assert.Contains("all 401 samples", cursors.Rows[0].Hint);

        // A new line reads only itself, and the known lines keep their numbers.
        lines.Add(Source(2));
        cursors.Measure();
        Assert.Equal(["1.920 V", "1.920 V", "≈7.000 V"], cursors.Rows.Select(row => row.Mean));
        await Finish();
        Assert.Equal((3, "1.920 V"), (reads, cursors.Rows[2].Mean));

        // The cursor moves when a read is ready and not shown yet: from 300 to 310 there are 2 samples of 10 V and 9 of 1 V.
        cursors.Move(isB: true, 900);
        cursors.Measure();
        await cursors.Work.WaitAsync(TimeSpan.FromSeconds(10));
        // Taken out here: the read of the next place can be ready at once.
        Action[] late = [.. posted];
        posted.Clear();
        cursors.Move(isB: true, 310);
        cursors.Measure();
        Assert.Equal("≈7.000 V", cursors.Rows[0].Mean);
        Assert.NotEmpty(late);
        Array.ForEach(late, show => show());
        Assert.Equal("≈7.000 V", cursors.Rows[0].Mean);
        await Finish();
        Assert.Equal("2.636 V", cursors.Rows[0].Mean);
        reads = 3;

        // A deleted recording: the numbers of the plot stay, and it is not read again and again.
        recording.IsGone = true;
        cursors.Move(isB: true, 600);
        cursors.Measure();
        await Finish();
        cursors.Measure();
        Assert.Equal((6, false, "≈7.000 V"), (reads, cursors.IsReading, cursors.Rows[0].Mean));

        async Task Finish()
        {
            await cursors.Work.WaitAsync(TimeSpan.FromSeconds(10));
            while (posted.TryDequeue(out var action)) { action(); }
        }
    }

    /// <summary>The plot can have other samples of each line. After the read, A and B must be of the part that the other numbers are of.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LineWithNoPointAtACursor_GetsItsSampleThere(bool isBBeforeA)
    {
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var recording = new ArrayRecording([0, 1, 2, 3], [.. Enumerable.Range(0, 4).Select(n => ArrayRecording.T0 + n * 10 * TimeSpan.TicksPerMillisecond)]);
        CursorSource Source(string name, params DataPoint[] points) => new(name, Brushes.Red, "V", points, IsExact: false)
        {
            Exact = new ExactRead(name, (from, to, token) =>
                RecordedStatistics.Between(recording, new SignalKey("1", name), ArrayRecording.T0 + (long)(from * 10_000), ArrayRecording.T0 + (long)(to * 10_000), token)),
        };
        CursorSource[] lines = [Source("AI0", new(0, 0), new(10, 1), new(20, 2), new(30, 3)), Source("AI1", new(0, 0), new(30, 3))];
        var cursors = new CursorsViewModel(() => lines, secondsPerUnit: 0.001, posted.Enqueue) { IsOn = true };
        cursors.Place(0, 30);
        (cursors.A, cursors.B) = isBBeforeA ? (20, 10) : (10, 20);
        cursors.Measure();
        Assert.Equal("1.000 V", isBBeforeA ? cursors.Rows[0].B : cursors.Rows[0].A);
        Assert.All([cursors.Rows[1].A, cursors.Rows[1].B, cursors.Rows[1].Delta], text => Assert.StartsWith("≈", text));

        await cursors.Work.WaitAsync(TimeSpan.FromSeconds(10));
        while (posted.TryDequeue(out var action)) { action(); }
        Assert.All(cursors.Rows, row => Assert.Equal(
            isBBeforeA ? ("2.000 V", "1.000 V", "-1.000 V", "1.000 V") : ("1.000 V", "2.000 V", "1.000 V", "1.000 V"), (row.A, row.B, row.Delta, row.PeakToPeak)));
    }

    [Fact]
    public async Task ReadThatFails_LeavesTheNumbersOfThePlot()
    {
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var source = new CursorSource("AI0", Brushes.Red, "V", Line(1, 2, 3, 4), IsExact: false)
        {
            Exact = new ExactRead(0, (_, _, _) => throw new IOException("The disk is gone.")),
        };
        var cursors = new CursorsViewModel(() => [source], secondsPerUnit: 1, posted.Enqueue) { IsOn = true };
        cursors.Place(0, 3);
        cursors.Measure();
        await cursors.Work.WaitAsync(TimeSpan.FromSeconds(10));
        while (posted.TryDequeue(out var action)) { action(); }
        Assert.False(cursors.IsReading);
        Assert.StartsWith("≈", cursors.First!.Mean);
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
