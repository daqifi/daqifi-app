using Daqifi.SignalLab.Analysis;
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
        Assert.Equal((106 * Second, Rate / 2), _spectrogram.Copy(new float[4 * Spectrogram.Rows]));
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
        Assert.Equal(Rate, _spectrogram.Copy(new float[4 * Spectrogram.Rows]).MaximumHz);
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
