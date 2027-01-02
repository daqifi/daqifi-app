using Daqifi.SignalLab.Analysis;
using Daqifi.SignalLab.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The spectrum over time: what is in which column. ReferenceTests has the values of the cells.</summary>
public class SpectrogramTests
{
    private const long Second = TimeSpan.TicksPerSecond;
    private const double Rate = 1000;

    /// <summary>One bin for each row, so that bin n is row n.</summary>
    private readonly Spectrogram _spectrogram = new(columns: 4, ticksPerColumn: Second);

    [Fact]
    public void NewColumns_PushOutTheOldest_InTheOrderOfTime()
    {
        for (var n = 0; n < 6; n++) { Add(second: 100 + n, tone: 10 + n); }

        Assert.Equal([12, 13, 14, 15], Tones());
        Assert.Equal((106 * Second, new FrequencyScale(0, Rate / 2, IsLog: false)), _spectrogram.Copy(new float[4 * Spectrogram.Rows]));
    }

    [Fact]
    public void Column_KeepsTheHighestOfItsFrames()
    {
        _spectrogram.Add(100 * Second, Power((20, 1)), Rate, true);
        _spectrogram.Add(100 * Second + 1, Power((20, 0.01), (30, 0.1)), Rate, true);

        var cells = Cells();
        Assert.Equal((0f, -10f), (cells[3 * Spectrogram.Rows + 20], cells[3 * Spectrogram.Rows + 30]));
    }

    [Fact]
    public void ColumnsBetweenTwoFrames_AreEmptyOnlyAfterAGap()
    {
        Add(100, 10);
        Add(102, 20);
        Assert.Equal([null, 10, 20, 20], Tones());

        Add(104, 30, isContinuous: false);
        Assert.Equal([20, 20, null, 30], Tones());

        _spectrogram.EndAt(106 * Second);
        Assert.Equal([null, 30, null, null], Tones());
    }

    [Fact]
    public void NewRun_OrAnotherRate_StartsAgain()
    {
        Add(100, 10);
        Add(5, 20, isContinuous: false);
        Assert.Equal([null, null, null, 20], Tones());

        _spectrogram.Add(6 * Second, Power((30, 1)), 2 * Rate, true);
        Assert.Equal([null, null, null, 30], Tones());
        Assert.Equal(Rate, _spectrogram.Copy(new float[4 * Spectrogram.Rows]).Scale.ToHz);
    }

    /// <summary>A longer frame has its middle earlier than the short one before it.</summary>
    [Fact]
    public void FrameOfALittleEarlier_GoesToItsOwnColumn()
    {
        Add(101, 10);
        Add(100, 20);
        Assert.Equal([null, null, 20, 10], Tones());
    }

    /// <summary>129 bins and 2,049 bins have the tone in the same row.</summary>
    [Theory]
    [InlineData(256)]
    [InlineData(512)]
    [InlineData(4096)]
    [InlineData(65536)]
    public void Row_HasTheSameFrequency_AtEachLengthOfAFrame(int length)
    {
        var power = new double[length / 2 + 1];
        power[length / 4] = 1;
        _spectrogram.Add(100 * Second, power, Rate, true);
        // Half of the bins is 250 Hz, which is the edge between row 127 and row 128.
        Assert.InRange(Tones()[3]!.Value, 127, 128);
    }

    [Fact]
    public void Recording_ShowsWhenATonePlays_AndWhereAGapIs()
    {
        // 10 s of 100 Hz, 10 s of 300 Hz, then a gap of 10 s and 10 s of 300 Hz again.
        double[] values = [.. Signals.Sine(10_000, Rate, 100, 1), .. Signals.Sine(20_000, Rate, 300, 1)];
        long[] ticks = [.. Enumerable.Range(0, 30_000).Select(n => 1_000_000 + (n < 20_000 ? n : n + 10_000L) * Second / 1000)];

        var result = RecordedSpectrum.Of(values, ticks, new SpectrumSettings(512), columns: 40)!;

        var tones = Tones(result.OverTime!);
        Assert.All(tones[1..9], row => Assert.InRange(row!.Value, 51, 52));
        Assert.All(tones[11..19], row => Assert.InRange(row!.Value, 153, 154));
        Assert.All(tones[21..29], row => Assert.Null(row));
        Assert.All(tones[31..39], row => Assert.InRange(row!.Value, 153, 154));
    }

    /// <summary>A column of a long recording has many frames. A sound that is in only one of them must show.</summary>
    [Fact]
    public void ShortSound_DoesNotGetLost_InALongRecording()
    {
        var values = Signals.Noise(400_000, 0.001, 1);
        for (var n = 0; n < 100; n++) { values[123_456 + n] += Math.Sin(2 * Math.PI * 0.2 * n); }
        long[] ticks = [.. Enumerable.Range(0, values.Length).Select(n => n * Second / 1000L)];

        var overTime = RecordedSpectrum.Of(values, ticks, new SpectrumSettings(256), columns: 100)!.OverTime!;
        var cells = new float[overTime.Columns * Spectrogram.Rows];
        overTime.Copy(cells);

        var highest = Array.IndexOf(cells, cells.Where(float.IsFinite).Max());
        Assert.InRange(highest / Spectrogram.Rows, 30, 31);
        Assert.InRange(highest % Spectrogram.Rows, 100, 104);
    }

    /// <summary>The last samples of a part are fewer than a step. A sound in them shows, at the end and before a gap.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SoundInTheLastSamples_Shows(bool isBeforeAGap)
    {
        const int Samples = 128_255;
        var values = new double[Samples + (isBeforeAGap ? 1000 : 0)];
        for (var n = Samples - 100; n < Samples; n++) { values[n] = Math.Sin(2 * Math.PI * 0.2 * n); }
        long[] ticks = [.. Enumerable.Range(0, values.Length).Select(n => (n + (n < Samples ? 0 : 5000)) * Second / 1000L)];

        var overTime = RecordedSpectrum.Of(values, ticks, new SpectrumSettings(256), columns: 600)!.OverTime!;
        var cells = CellsOf(overTime);
        var highest = Array.IndexOf(cells, cells.Where(float.IsFinite).Max());
        Assert.InRange(cells[highest], -20, 0);
        Assert.InRange(highest % Spectrogram.Rows, 100, 104);
        var seconds = (highest / Spectrogram.Rows + 0.5 - overTime.Columns) * overTime.SecondsPerColumn + ticks[^1] / (double)Second;
        Assert.InRange(seconds, 127.9, 128.4);
    }

    /// <summary>The blocks of a recording end anywhere. The result is that of all the samples at once.</summary>
    [Theory]
    [InlineData(1, 300)]
    [InlineData(333, 256)]
    [InlineData(4096, 4096)]
    [InlineData(70_000, 1024)]
    public void BlocksOfAnySize_GiveTheSameSpectrum(int blockSize, int length)
    {
        length = 1 << (int)Math.Log2(length);
        var random = new Random(blockSize);
        var values = Signals.Noise(40_000, 1, 3);
        var ticks = new long[values.Length];
        // Long and short parts, one clock that goes back, and samples with the same time.
        for (var (n, left) = (1, 9000); n < ticks.Length; n++, left--)
        {
            var step = left > 0 ? 10_000 : n == 30_000 ? -500_000 : random.Next(4) == 0 ? 0 : random.Next(2, 90) * 10_000L;
            if (left <= 0) { left = random.Next(1, 6000); }
            ticks[n] = ticks[n - 1] + step;
        }

        for (var n = 0; n < ticks.Length; n++) { ticks[n] += 100 * Second; }
        var whole = RecordedSpectrum.Of(values, ticks, new SpectrumSettings(length), columns: 50)!;
        var parts = new SampleParts(RecordedSpectrum.ShortestFrame);
        InBlocks((_, t) => parts.Feed(t));
        parts.End();
        var inBlocks = RecordedSpectrum.Of(parts, InBlocks, new SpectrumSettings(length), CancellationToken.None, columns: 50)!;

        Assert.True(parts.Parts.Count > 3);
        Assert.Equal((whole.Frames, whole.Used, whole.AtOtherRates), (inBlocks.Frames, inBlocks.Used, inBlocks.AtOtherRates));
        Assert.Equal(whole.Frame.Power, inBlocks.Frame.Power);
        Assert.Equal(CellsOf(whole.OverTime!), CellsOf(inBlocks.OverTime!));

        void InBlocks(SampleTaker take)
        {
            for (var from = 0; from < values.Length; from += blockSize)
            {
                var size = Math.Min(blockSize, values.Length - from);
                take(values.AsSpan(from, size), ticks.AsSpan(from, size));
            }
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(500, 1)]
    public void Parts_HaveEachSampleOnce(int samplesInAPart, int shortest)
    {
        // 20 parts at 1 kHz with one sample missing between them.
        long[] ticks = [.. Enumerable.Range(0, 20 * samplesInAPart).Select(n => (n + (n / samplesInAPart)) * Second / 1000)];
        var parts = new SampleParts(shortest);
        parts.Feed(ticks);
        parts.End();
        Assert.Equal(ticks.Length, parts.Count);
        Assert.Equal(ticks.Length, parts.Parts.Sum(p => p.Count));
        if (samplesInAPart > 1) { Assert.Equal(Enumerable.Range(0, 20).Select(n => new SamplePart(n * 500, 500, 1000)), parts.Parts); }
    }

    /// <summary>A bearing has two tones 1 Hz apart. In the whole picture they are in one row, and in a range they are two lines.</summary>
    [Fact]
    public void Range_ShowsTwoLines_ThatAreOneInTheWholePicture()
    {
        var values = Signals.Add(Signals.Sine(100_000, Rate, 120, 1), Signals.Sine(100_000, Rate, 121, 1));
        long[] ticks = [.. Enumerable.Range(0, values.Length).Select(n => n * Second / 1000L)];
        Assert.Single(Lines(default));
        Assert.Equal([120.0, 121.0], Lines(new FrequencyRange(100, 140)), (a, b) => Math.Abs(a - b) < 0.2);
        Assert.Equal([120.0, 121.0], Lines(new FrequencyRange(100, 140, IsLog: true)), (a, b) => Math.Abs(a - b) < 0.2);

        // The places in the middle column that are higher than both neighbours.
        List<double> Lines(FrequencyRange range)
        {
            var overTime = RecordedSpectrum.Of(values, ticks, new SpectrumSettings(8192), columns: 10, range: range)!.OverTime!;
            var cells = new float[overTime.Columns * Spectrogram.Rows];
            var scale = overTime.Copy(cells).Scale;
            var column = cells[(5 * Spectrogram.Rows)..(6 * Spectrogram.Rows)];
            var lines = new List<double>();
            for (var row = 0; row < column.Length; row++)
            {
                if (column[row] < -6) { continue; }
                var from = row;
                while (row + 1 < column.Length && column[row + 1] >= -6) { row++; }
                lines.Add(scale.Hz((Array.IndexOf(column, column[from..(row + 1)].Max()) + 0.5) / Spectrogram.Rows));
            }

            return lines;
        }
    }

    /// <summary>In a window of the usual size the picture has 66 rows for the 256 of the cells. A tone is one of these.</summary>
    [Theory]
    [InlineData(66, 300)]
    [InlineData(256, 300)]
    [InlineData(100, 7)]
    public void SmallPicture_KeepsEachThinLine_AndAShortSound(int height, int width)
    {
        const int columns = 300;
        var rows = Enumerable.Range(0, height).Select(y => (Spectrogram.Rows * (height - 1 - y) / height, Spectrogram.Rows * (height - y) / height - 1)).ToArray();
        for (var tone = 0; tone < Spectrogram.Rows; tone++)
        {
            var cells = Enumerable.Repeat(-70f, columns * Spectrogram.Rows).ToArray();
            for (var column = 150; column < columns; column++) { cells[column * Spectrogram.Rows + tone] = -17; }
            cells[10 * Spectrogram.Rows + tone] = -5;
            var picture = new float[width * height];

            SpectrogramPlot.Shrink(cells, columns, rows, width, picture);

            var line = Enumerable.Range(0, height).Single(y => picture[y * width + width - 1] == -17);
            Assert.InRange(tone, rows[line].Item1, rows[line].Item2);
            Assert.Equal(-5, picture[line * width + 10 * width / columns]);
        }
    }

    [Fact]
    public void SmallPicture_IsEmpty_OnlyWhereEachCellIs()
    {
        var cells = Enumerable.Repeat(float.NaN, 4 * Spectrogram.Rows).ToArray();
        cells[3 * Spectrogram.Rows + 5] = -40;
        var picture = new float[2];

        SpectrogramPlot.Shrink(cells, 4, [(0, Spectrogram.Rows - 1)], 2, picture);

        Assert.Equal([float.NaN, -40], picture);
    }

    [Fact]
    public void Range_ThatTheSignalDoesNotHave_IsTheWholeAxis()
    {
        var whole = new FrequencyScale(0, 500, IsLog: false);
        Assert.Equal(whole, new FrequencyRange(600, 800).Of(500, 1));
        Assert.Equal(whole, new FrequencyRange(300, 200).Of(500, 1));
        Assert.Equal(new FrequencyScale(300, 500, IsLog: false), new FrequencyRange(300, 800).Of(500, 1));
        Assert.Equal(new FrequencyScale(1, 200, IsLog: true), new FrequencyRange(null, 200, IsLog: true).Of(500, 1));
    }

    private void Add(long second, int tone, bool isContinuous = true) => _spectrogram.Add(second * Second, Power((tone, 1)), Rate, isContinuous);

    private static double[] Power(params (int Bin, double Value)[] tones)
    {
        var power = new double[Spectrogram.Rows + 1];
        foreach (var (bin, value) in tones) { power[bin] = value; }
        return power;
    }

    private float[] Cells() => CellsOf(_spectrogram);

    private int?[] Tones() => Tones(_spectrogram);

    /// <summary>The row of the highest cell of each column, or null in a column without a frame.</summary>
    private static int?[] Tones(Spectrogram spectrogram) =>
    [
        .. CellsOf(spectrogram).Chunk(Spectrogram.Rows).Select(column => float.IsNaN(column[0]) ? (int?)null : Array.IndexOf(column, column.Max())),
    ];

    private static float[] CellsOf(Spectrogram spectrogram)
    {
        var cells = new float[spectrogram.Columns * Spectrogram.Rows];
        spectrogram.Copy(cells);
        return cells;
    }
}
