using Avalonia.Media;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The levels in bands of frequencies. ReferenceTests compares the numbers with SciPy.</summary>
public sealed class RecordedBandsTests : IDisposable
{
    private const double Rate = 1000;
    private static readonly long T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
    private static readonly SignalKey Key = new("SN1", "AI0");
    private static readonly SignalKey Other = new("SN1", "AI1");
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void TheBands_HaveTheUsualNames()
    {
        Assert.Equal(["1 Hz", "2 Hz", "4 Hz", "8 Hz", "16 Hz", "31.5 Hz", "63 Hz", "125 Hz", "250 Hz", "500 Hz", "1 kHz", "2 kHz", "4 kHz", "8 kHz"],
            FrequencyBands.Between(BandKind.Octave, 0.7, 12_000).Select(b => b.Name));
        Assert.Equal(["20 Hz", "25 Hz", "31.5 Hz", "40 Hz", "50 Hz", "63 Hz", "80 Hz", "100 Hz", "125 Hz", "160 Hz", "200 Hz"],
            FrequencyBands.Between(BandKind.ThirdOctave, 17, 230).Select(b => b.Name));
        // Each band starts where the one before it ends.
        foreach (var kind in (BandKind[])[BandKind.Octave, BandKind.ThirdOctave])
        {
            var bands = FrequencyBands.Between(kind, 0.01, 20_000).ToList();
            Assert.All(bands.Zip(bands.Skip(1)), pair => Assert.Equal(pair.First.ToHz, pair.Second.FromHz, pair.First.ToHz * 1e-12));
        }
    }

    /// <summary>The powers of bands that touch add up to the power of the signal, so nothing is counted two times or lost.</summary>
    [Fact]
    public void BandsThatTouch_HaveAllOfTheSignal()
    {
        var values = Signals.Noise(200_000, rms: 1, seed: 5);
        var bands = Measure(values, new BandChoice(BandKind.Own, [Band(5, 50), Band(50, 61.7), Band(61.7, 500), Band(5, 500)]));
        var sum = Math.Sqrt(bands.Levels.Take(3).Sum(l => l.Rms * l.Rms));
        Assert.Equal(sum, bands.Levels[3].Rms, 0.003);
        Assert.Equal(Math.Sqrt(495 / 500.0), sum, 0.005);
    }

    /// <summary>A knock of 0.2 s is in the highest level and in the graph over time, at its time. A mean alone hides it.</summary>
    [Fact]
    public void AShortSound_ShowsAtItsTime()
    {
        var values = new double[60_000];
        for (var n = 42_000; n < 42_200; n++) { values[n] = Math.Sin(2 * Math.PI * 200 * n / Rate); }
        var level = Measure(values, new BandChoice(BandKind.ThirdOctave)).Levels.Single(l => l.Band.Name == "200 Hz");
        Assert.True(level.Highest > 10 * level.Rms);
        Assert.Equal(42.1, SecondsOf(level.HighestTicks), 0.2);
        Assert.Equal(42.1, SecondsOf(level.OverTime.MaxBy(m => m.Rms).Ticks), 0.2);
        Assert.Equal(0, level.OverTime.First(m => SecondsOf(m.Ticks) > 30).Rms, 1e-6);
    }

    /// <summary>No frame goes across a gap, and the graph has no line there.</summary>
    [Fact]
    public void AGap_BreaksTheGraph()
    {
        var values = Signals.Sine(60_000, Rate, 100, 1);
        var ticks = Times(values.Length);
        for (var n = 30_000; n < ticks.Length; n++) { ticks[n] += 20_003 * TimeSpan.TicksPerMillisecond; }
        var bands = RecordedBands.Of(values, ticks, new BandChoice(BandKind.Own, [Band(80, 120)]))!;
        var level = Assert.Single(bands.Levels);
        Assert.Equal(Math.Sqrt(0.5), level.Highest, 0.001);
        Assert.Equal([0, 50], level.OverTime.Where(m => m.IsStart).Select(m => Math.Round(SecondsOf(m.Ticks) / 5) * 5));
        Assert.DoesNotContain(level.OverTime, m => SecondsOf(m.Ticks) is > 30 and < 50);
    }

    /// <summary>A shorter part has no slow bands. The ones that are there are right.</summary>
    [Fact]
    public void AShortPart_HasNoSlowBands()
    {
        var bands = Measure(Signals.Sine(2_000, Rate, 100, 1), new BandChoice(BandKind.Octave));
        Assert.Equal(["16 Hz", "31.5 Hz", "63 Hz", "125 Hz", "250 Hz"], bands.Levels.Select(l => l.Band.Name));
        Assert.Equal(Math.Sqrt(0.5), bands.Levels[3].Rms, 0.001);
        Assert.Null(RecordedBands.Of(new double[100], Times(100), new BandChoice(BandKind.Octave)));
    }

    [Theory]
    [InlineData("10-100; 100-400", "10–100 Hz|100–400 Hz")]
    [InlineData(" 10 - 50.5 , 60 to 70 Hz\n80–90;", "10–50.5 Hz|60–70 Hz|80–90 Hz")]
    [InlineData("100-10", null)]
    [InlineData("0-10", null)]
    [InlineData("10", null)]
    [InlineData("10-100 100-400", null)]
    [InlineData(";", null)]
    public void TheUser_WritesBands(string text, string? names)
    {
        Assert.Equal(names is not null, BandsViewModel.TryRead(text, out var bands));
        if (names is not null) { Assert.Equal(names, string.Join('|', bands.Select(b => b.Name))); }
    }

    [Fact]
    public async Task Lab_ShowsTheBands_AndSelectsTheLoudestOne()
    {
        var lab = Lab();
        await Open(lab, new ArrayRecording(Signals.Add(Signals.Sine(60_000, Rate, 50, 1), Signals.Sine(60_000, Rate, 200, 0.1)), Times(60_000)));
        Assert.Equal("50 Hz", lab.Bands.Selected!.Name);
        Assert.Equal("-3.0 dBV", lab.Bands.Selected.Mean);
        Assert.StartsWith("60,000", lab.Range);
        Assert.Equal(string.Empty, lab.Warning);

        // What the user selects stays. To show it in volts reads nothing and computes nothing.
        lab.Bands.Selected = lab.Bands.Rows.Single(r => r.Name == "200 Hz");
        var level = lab.Bands.Selected.Level;
        lab.Bands.IsLinear = true;
        Assert.False(lab.IsBusy);
        Assert.Equal(("200 Hz", "70.71 mV"), (lab.Bands.Selected!.Name, lab.Bands.Selected.Mean));
        Assert.Same(level, lab.Bands.Selected.Level);

        // 1 mV is 0 dB now.
        (lab.Bands.IsDecibels, lab.Bands.ReferenceText) = (true, "0.001");
        Assert.Equal("37.0 dB", lab.Bands.Selected!.Mean);
        // A reference of 0 has no decibels, so it changes nothing.
        lab.Bands.ReferenceText = "0";
        Assert.Equal("0.001", lab.Bands.ReferenceText);
    }

    /// <summary>The file must not have the levels of the part before, which are on the screen until the new ones come.</summary>
    [Fact]
    public async Task Export_WaitsForTheNewLevels()
    {
        var lab = Lab();
        await Open(lab, new ArrayRecording([.. Signals.Sine(30_000, Rate, 50, 1), .. Signals.Sine(30_000, Rate, 200, 1)], Times(60_000)));
        Assert.True(lab.Bands.ExportCommand.CanExecute(null));

        lab.SetRange(T0 + 30 * TimeSpan.TicksPerSecond, T0 + 60 * TimeSpan.TicksPerSecond);
        Assert.Equal((true, false), (lab.Bands.HasRows, lab.Bands.ExportCommand.CanExecute(null)));
        await lab.Work;
        Assert.Equal(("200 Hz", true), (lab.Bands.Selected!.Name, lab.Bands.ExportCommand.CanExecute(null)));

        lab.Bands.Kind = BandsViewModel.KindChoices[0];
        Assert.False(lab.Bands.ExportCommand.CanExecute(null));
        await lab.Work;
        Assert.True(lab.Bands.ExportCommand.CanExecute(null));

        // To show them in volts measures nothing.
        lab.Bands.IsLinear = true;
        Assert.True(lab.Bands.ExportCommand.CanExecute(null));
    }

    [Fact]
    public async Task Lab_SaysWhichBandsOfTheUserAreNotThere()
    {
        var lab = Lab();
        lab.Bands.Kind = BandsViewModel.KindChoices[2];
        await Open(lab, new ArrayRecording(Signals.Sine(5_000, Rate, 50, 1), Times(5_000)));
        Assert.StartsWith("Write your bands in the settings", lab.Bands.Message);

        lab.Bands.OwnText = "40-60; 0.5-10; 400-600; 300-300.01";
        await lab.Work;
        Assert.Equal("40–60 Hz", Assert.Single(lab.Bands.Rows).Name);
        Assert.Equal("400–600 Hz: above half of the sample rate, which is 500.0 Hz. 0.5–10 Hz: needs 6.0 s without a gap. 300–300.01 Hz: too slow or too narrow for this sample rate.", lab.Warning);

        lab.Bands.OwnText = "60-40";
        Assert.False(lab.Bands.HasRows);
        Assert.StartsWith("Write each band as two frequencies", lab.Bands.Message);
        Assert.Equal(lab.Bands.Message, lab.Bands.OwnHint);
    }

    /// <summary>An older app does not know the tool, and would take a file with its name for a damaged one.</summary>
    [Fact]
    public async Task TheBandsOfARecording_AreThereAgain_AndAnOlderAppCanReadTheFile()
    {
        var recording = new ArrayRecording(Signals.Sine(5_000, Rate, 50, 1), Times(5_000)) { Id = Guid.NewGuid() };
        var lab = Lab();
        await Open(lab, recording);
        (lab.Bands.Kind, lab.Bands.OwnText, lab.Bands.IsDecibels, lab.Bands.Reference) = (BandsViewModel.KindChoices[2], "40-60", false, 0.5);
        await lab.Work;
        lab.IsOpen = false;
        Assert.Equal(RecordedTool.Spectrum, new RecordedLabStore(StorePath).Newest!.Tool);

        var next = Lab();
        next.SetRecording(recording, [new LabSignal(Key, Brushes.Red, "V")]);
        Assert.True(next.IsBands);
        Assert.Equal((BandKind.Own, "40-60", false, 0.5), (next.Bands.Kind.Value, next.Bands.OwnText, next.Bands.IsDecibels, next.Bands.Reference));
    }

    [Fact]
    public void TheFile_HasTheLevelsInTheUnitOfTheSignal()
    {
        var bands = Measure(Signals.Sine(60_000, Rate, 50, 1), new BandChoice(BandKind.Own, [Band(40, 60), Band(100.5, 200)]));
        using var writer = new StringWriter();
        BandExport.Write(writer, bands, "V", T0, ';');
        var lines = writer.ToString().Split("\r\n");
        Assert.Equal("From (Hz);To (Hz);RMS (V);Highest RMS (V);Time of the highest (s);Length of a frame (s)", lines[0]);
        Assert.Equal((4, ""), (lines.Length, lines[3]));
        Assert.StartsWith("40;60;0.707", lines[1]);
        Assert.StartsWith("100.5;200;", lines[2]);
    }

    private static FrequencyBand Band(double from, double to) => new(from, to, $"{from}–{to} Hz");

    private static RecordedBands Measure(double[] values, BandChoice choice) => RecordedBands.Of(values, Times(values.Length), choice)!;

    private static long[] Times(int count) => [.. Enumerable.Range(0, count).Select(n => T0 + n * TimeSpan.TicksPerMillisecond)];

    private static double SecondsOf(long ticks) => (ticks - T0) / (double)TimeSpan.TicksPerSecond;

    private string StorePath => Path.Combine(_folder, "recordings.json");

    private RecordedLabViewModel Lab() => new(action => action(), new CaptureLibrary(Path.Combine(_folder, "captures")), _ => null,
        new RecordedLabStore(StorePath), new LimitSetStore(Path.Combine(_folder, "tests.json"))) { IsBands = true };

    private static async Task Open(RecordedLabViewModel lab, IRecording recording)
    {
        lab.SetRecording(recording, [new LabSignal(Key, Brushes.Red, "V"), new LabSignal(Other, Brushes.Blue, "V")]);
        lab.IsOpen = true;
        lab.SetRange(T0, T0 + 600 * TimeSpan.TicksPerSecond);
        await lab.Work;
    }
}
