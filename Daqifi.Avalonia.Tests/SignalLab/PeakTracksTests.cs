using Avalonia.Media;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The peaks of a recording over time, and against an earlier recording. ReferenceTests compares the numbers with SciPy.</summary>
public sealed class PeakTracksTests : IDisposable
{
    private const double Rate = 1000;
    private static readonly long T0 = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc).Ticks;
    private static readonly long Before = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
    private static readonly SignalKey Key = new("SN1", "AI0");
    private static readonly SignalKey OldKey = new("SN2", "Pump");
    private static readonly SpectrumSettings Settings = new(1024);
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>A machine that goes off and on again has one line with a break, and not two peaks.</summary>
    [Fact]
    public void APeakThatComesBack_IsTheSamePeak()
    {
        var values = Signals.Noise(120_000, rms: 0.01, seed: 3);
        for (var n = 0; n < values.Length; n++)
        {
            if (n is < 40_000 or >= 80_000) { values[n] += Math.Sin(2 * Math.PI * 100 * n / Rate); }
        }

        var track = Assert.Single(Find(values).Tracks);
        Assert.Equal(2.0 / 3, track.Presence, 0.02);
        Assert.Equal(Math.Sqrt(0.5), track.Rms, 0.02);
        Assert.Equal([0, 80], track.Moments.Where(m => m.IsStart).Select(m => Math.Round(SecondsOf(m.Ticks) / 5) * 5));
    }

    /// <summary>A line of a motor that runs up goes through a line that stays. Each one goes on as it did.</summary>
    [Fact]
    public void TwoPeaksThatCross_GoOn()
    {
        var values = new double[120_000];
        for (var n = 0; n < values.Length; n++)
        {
            var t = n / Rate;
            values[n] = Math.Sin(2 * Math.PI * 150 * t) + 0.5 * Math.Sin(2 * Math.PI * (100 * t + 0.5 * t * t));
        }

        var tracks = Find(values).Tracks;
        Assert.Equal(2, tracks.Count);
        Assert.InRange(tracks[0].HighestHz - tracks[0].LowestHz, 0, 3);
        Assert.Equal((101, 219), (Math.Round(tracks[1].LowestHz), Math.Round(tracks[1].HighestHz)), new Near(1.5));
    }

    [Fact]
    public void AGap_BreaksTheLine_AndNoiseHasNoPeak()
    {
        var values = Signals.Sine(60_000, Rate, 100, 1);
        var ticks = Times(values.Length, T0);
        for (var n = 30_000; n < ticks.Length; n++) { ticks[n] += 20_003 * TimeSpan.TicksPerMillisecond; }
        var track = Assert.Single(PeakTracks.Of(values, ticks, Settings)!.Tracks);
        Assert.Equal(2, track.Moments.Count(m => m.IsStart));
        Assert.DoesNotContain(track.Moments, m => SecondsOf(m.Ticks) is > 30 and < 50);

        Assert.Empty(Find(Signals.Noise(200_000, rms: 1, seed: 9)).Tracks);
        Assert.Null(PeakTracks.Of(new double[100], Times(100, T0), Settings));
    }

    /// <summary>A part between two long gaps counts as long as it is, and not as long as a moment of the whole recording.</summary>
    [Fact]
    public void AShortPart_CountsAsLongAsItIs()
    {
        var (values, ticks) = (new List<double>(), new List<long>());
        // 100 s at 50 Hz. Then five times 1.2 s at 200 Hz, and the last one is half as high, with half an hour between them.
        Add(100_000, 0, 50, 1);
        for (var i = 0; i < 5; i++) { Add(1_200, 100 + 1800 * (i + 1), 200, i == 4 ? 0.5 : 1); }

        var tracks = PeakTracks.Of([.. values], [.. ticks], Settings)!.Tracks;
        Assert.Equal([100 / 106.0, 6 / 106.0], tracks.Select(t => t.Presence), (x, y) => Math.Abs(x - y) < 1e-9);
        Assert.Equal(Math.Sqrt((4 + 0.25) / 5 / 2), tracks[1].Rms, 0.002);

        void Add(int count, int second, double hz, double height)
        {
            values.AddRange(Signals.Sine(count, Rate, hz, height));
            ticks.AddRange(Times(count, T0 + second * TimeSpan.TicksPerSecond));
        }
    }

    /// <summary>A strong peak is not the weak one beside it that grew (seen on a board). At the same place, or with about the same level, it is.</summary>
    [Theory]
    [InlineData(2, 0.001, false)]
    [InlineData(0.65, 0.001, false)]
    [InlineData(2, 0.5, true)]
    [InlineData(0.3, 0.001, true)]
    public void AWeakPeak_BesideAStrongOne_IsAnotherPeak(double binsAway, double height, bool isSame)
    {
        var now = Find(Signals.Sine(60_000, Rate, 50, 1));
        var earlier = Find(Signals.Sine(60_000, Rate, 50 + binsAway * now.BinWidthHz, height));

        Assert.Single(earlier.Tracks);
        Assert.Equal([isSame ? 0 : -1], now.SameIn(earlier));
        Assert.Equal([isSame ? 0 : -1], earlier.SameIn(now));
    }

    /// <summary>The recording to compare with is of another day and another board, and the user moved it by 2 s.</summary>
    [Fact]
    public async Task Lab_ComparesWithAnEarlierRecording()
    {
        var now = Signals.Add(Signals.Sine(60_000, Rate, 50.4, 1), Signals.Sine(60_000, Rate, 170, 0.1));
        var earlier = Signals.Add(Signals.Sine(90_000, Rate, 50, 0.5), Signals.Sine(90_000, Rate, 300, 0.2));
        // What is after the same part of the time does not count.
        for (var n = 59_000; n < earlier.Length; n++) { earlier[n] = Math.Sin(2 * Math.PI * 410 * n / Rate); }
        var lab = Lab();
        await Open(lab, new ArrayRecording(now, Times(now.Length, T0)));
        Assert.Equal(["50.4 Hz||100 %", "170.0 Hz||100 %"], lab.Peaks.Rows.Select(r => $"{r.Frequency}|{r.Change}|{r.Presence}").Select(OneDigit));
        Assert.False(lab.Peaks.IsComparing);

        lab.SetCompared(Compared(new ArrayRecording(earlier, Times(earlier.Length, Before)), shift: 2));
        // The file must not have the table from before the comparison.
        Assert.False(lab.Peaks.ExportCommand.CanExecute(null));
        await lab.Work;
        Assert.True(lab.Peaks.ExportCommand.CanExecute(null));

        Assert.Equal("Yesterday", lab.Peaks.EarlierName);
        Assert.Equal(["50.4 Hz|+6.0 dB", "170.0 Hz|new", "300.0 Hz|gone"], lab.Peaks.Rows.Select(r => $"{r.Frequency}|{r.Change}").Select(OneDigit));
        Assert.Contains("Earlier: 50.0", lab.Peaks.SelectedText);
        Assert.EndsWith(" in Yesterday", lab.Peaks.SelectedText);
        Assert.Equal(string.Empty, lab.Warning);
        // On the clock of this recording: the middle of the first frame of 4.096 s, after the 2 s.
        Assert.InRange(SecondsOf(lab.Peaks.Selected!.Earlier!.Moments[0].Ticks), 4.04, 4.06);

        // Another way to show it reads nothing, and a comparison that ends neither.
        lab.Peaks.IsLinear = true;
        Assert.False(lab.IsBusy);
        Assert.StartsWith("707", lab.Peaks.Rows[0].Level);
        lab.SetCompared(null);
        Assert.False(lab.IsBusy);
        Assert.Equal((2, string.Empty), (lab.Peaks.Rows.Count, lab.Peaks.Rows[0].Change));
    }

    [Fact]
    public async Task Lab_SaysWhyItDoesNotCompare()
    {
        var values = Signals.Sine(20_000, Rate, 50, 1);
        var lab = Lab();
        lab.SetCompared(Compared(new ArrayRecording(values, Times(values.Length, Before)), shift: 300));
        await Open(lab, new ArrayRecording(values, Times(values.Length, T0)));
        Assert.Equal(("Yesterday has too few samples at this time to compare.", 1, false), (lab.Warning, lab.Peaks.Rows.Count, lab.Peaks.IsComparing));

        lab.SetCompared(Compared(new ArrayRecording(values, Times(values.Length, Before)), shift: 0) with { Signals = new Dictionary<SignalKey, SignalKey>() });
        await lab.Work;
        Assert.Equal("Yesterday does not have this channel in the same unit.", lab.Warning);

        // Half of the rate: frames that are twice as long.
        lab.SetCompared(Compared(new ArrayRecording(values, [.. Times(values.Length, 0).Select(t => Before + 2 * t)]), shift: 0));
        await lab.Work;
        Assert.StartsWith("The peaks of Yesterday are 0.122 Hz wide and those here 0.244 Hz", lab.Warning);
    }

    /// <summary>An older app does not know the tool, and would take a file with its name for a damaged one.</summary>
    [Fact]
    public async Task ThePeaksOfARecording_AreThereAgain_AndAnOlderAppCanReadTheFile()
    {
        var recording = new ArrayRecording(Signals.Sine(5_000, Rate, 50, 1), Times(5_000, T0)) { Id = Guid.NewGuid() };
        var lab = Lab();
        await Open(lab, recording);
        lab.Peaks.IsDecibels = false;
        lab.IsOpen = false;
        Assert.Equal(RecordedTool.Spectrum, new RecordedLabStore(StorePath).Newest!.Tool);

        var next = Lab();
        next.SetRecording(recording, [new LabSignal(Key, Brushes.Red, "V")]);
        Assert.Equal((true, false), (next.IsPeaks, next.Peaks.IsDecibels));
    }

    [Fact]
    public void TheFile_HasBothRecordings()
    {
        var peaks = new PeaksViewModel(Lab().Spectrum);
        peaks.Show(new LabSignal(Key, Brushes.Red, "V"));
        var now = Find(Signals.Sine(30_000, Rate, 50, 1));
        var earlier = Find(Signals.Add(Signals.Sine(30_000, Rate, 50, 0.1), Signals.Sine(30_000, Rate, 300, 0.05)));
        peaks.Show(new FoundPeaks(now, earlier, "Old", T0, (T0, T0 + 1)));
        using var writer = new StringWriter();
        PeakExport.Write(writer, peaks.Rows, "Old", "V", T0, ';');
        var lines = writer.ToString().Split("\r\n");
        Assert.Equal("Frequency (Hz);Lowest frequency (Hz);Highest frequency (Hz);RMS (V);Highest RMS (V);Time of the highest (s);Part of the time (%);Frequency (Hz), Old;RMS (V), Old;Change (dB)", lines[0]);
        Assert.Equal((4, ""), (lines.Length, lines[3]));
        Assert.Equal(20, double.Parse(lines[1].Split(';')[9], System.Globalization.CultureInfo.InvariantCulture), 0.01);
        Assert.StartsWith(";;;;;;;", lines[2]);
        Assert.EndsWith(";", lines[2]);
    }

    private sealed class Near(double limit) : IEqualityComparer<(double, double)>
    {
        public bool Equals((double, double) x, (double, double) y) => Math.Abs(x.Item1 - y.Item1) <= limit && Math.Abs(x.Item2 - y.Item2) <= limit;

        public int GetHashCode((double, double) value) => 0;
    }

    /// <summary>"50.402 Hz|..." to "50.4 Hz|...".</summary>
    private static string OneDigit(string row)
    {
        var at = row.IndexOf(' ');
        return double.Parse(row[..at], System.Globalization.CultureInfo.CurrentCulture).ToString("F1", System.Globalization.CultureInfo.CurrentCulture) + row[at..];
    }

    private static ComparedPart Compared(IRecording recording, double shift) =>
        new(recording, "Yesterday", new Dictionary<SignalKey, SignalKey> { [Key] = OldKey }, Before - (long)(shift * TimeSpan.TicksPerSecond));

    private static PeakTracks Find(double[] values) => PeakTracks.Of(values, Times(values.Length, T0), Settings)!;

    private static long[] Times(int count, long first) => [.. Enumerable.Range(0, count).Select(n => first + n * TimeSpan.TicksPerMillisecond)];

    private static double SecondsOf(long ticks) => (ticks - T0) / (double)TimeSpan.TicksPerSecond;

    private string StorePath => Path.Combine(_folder, "recordings.json");

    private RecordedLabViewModel Lab() => new(action => action(), new CaptureLibrary(Path.Combine(_folder, "captures")), _ => null,
        new RecordedLabStore(StorePath), new LimitSetStore(Path.Combine(_folder, "tests.json"))) { IsPeaks = true };

    private static async Task Open(RecordedLabViewModel lab, IRecording recording)
    {
        lab.SetRecording(recording, [new LabSignal(Key, Brushes.Red, "V")]);
        lab.IsOpen = true;
        lab.SetRange(new DateTime(T0, DateTimeKind.Utc), 0, 60_000);
        await lab.Work;
    }
}
