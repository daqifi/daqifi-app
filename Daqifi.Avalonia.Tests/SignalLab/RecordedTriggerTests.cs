using Avalonia.Media;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The triggers in a recording, and the capture around each one.</summary>
public sealed class RecordedTriggerTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private const double Rate = 1000;
    private static readonly long T0 = ArrayRecording.T0;
    private static readonly SignalKey Key = new("SN1", "AI0");

    private static CaptureSettings Settings(
        TriggerKind kind = TriggerKind.Rising, double? level = null, double? hysteresis = null, int before = 25, int after = 75) =>
        new(kind, TriggerMode.Auto, level, hysteresis, before, after);

    private static RecordedTriggers Find(IRecording recording, CaptureSettings settings, long from = 0, long to = long.MaxValue) =>
        RecordedTriggers.Find(recording, Key, from, to, settings, null, CancellationToken.None)!;

    /// <summary>The time of each edge is known from the formula of the sine, much closer than one sample.</summary>
    [Theory]
    [InlineData(TriggerKind.Rising, 0)]
    [InlineData(TriggerKind.Falling, 0.5)]
    public void Edges_AreAllFound_AtTheirExactTime(TriggerKind kind, double part)
    {
        const double frequency = 7.3;
        var triggers = Find(new ArrayRecording(Signals.Sine(10_000, Rate, frequency, 2, phase: -1, dc: 5)), Settings(kind));
        // sin(2 pi f t - 1) goes through 0 at t = (n + part + 1 / 2 pi) / f.
        var expected = Enumerable.Range(0, 100).Select(n => (n + part + 1 / (2 * Math.PI)) / frequency).TakeWhile(t => t < 9.999).ToArray();
        Assert.Equal(expected.Length, triggers.Places.Count);
        Assert.All(expected.Zip(triggers.Places), pair =>
            Assert.Equal(pair.First, (pair.Second.Ticks - T0 - pair.Second.Early) / TimeSpan.TicksPerSecond, 2e-6));
        Assert.Equal((10_000, 3, 7), (triggers.Samples.Count, Math.Round(triggers.Samples.Minimum, 3), Math.Round(triggers.Samples.Maximum, 3)));
    }

    /// <summary>Noise on a slow edge crosses the level many times. That is one trigger.</summary>
    [Fact]
    public void Noise_MakesNoMoreTriggers()
    {
        var values = Signals.Add(Signals.Sine(20_000, Rate, 0.5, 2, phase: -1), Signals.Noise(20_000, 0.05, seed: 3));
        Assert.Equal(10, Find(new ArrayRecording(values), Settings(hysteresis: 0.5)).Places.Count);
        Assert.True(Find(new ArrayRecording(values), Settings(level: 0, hysteresis: 0)).Places.Count > 50);
    }

    /// <summary>A signal that stays above the level would fire with each sample. The next trigger is after the capture.</summary>
    [Fact]
    public void ALevel_FiresOneTimeForEachCapture()
    {
        var values = new double[1000];
        for (var n = 300; n < 550; n++) { values[n] = 5; }
        var places = Find(new ArrayRecording(values), Settings(TriggerKind.Above, level: 1)).Places;
        Assert.Equal([T0 + 300 * Ms, T0 + 401 * Ms, T0 + 502 * Ms], places.Select(p => p.Ticks));
    }

    /// <summary>Nobody knows what the signal did in the gap, so the first sample after it is no edge.</summary>
    [Fact]
    public void AGap_IsNoEdge()
    {
        var values = new double[400];
        for (var n = 200; n < 400; n++) { values[n] = 5; }
        var ticks = Enumerable.Range(0, 400).Select(n => T0 + n * Ms + (n >= 200 ? 60_000 * Ms : 0)).ToArray();
        Assert.Single(Find(new ArrayRecording(values), Settings(level: 1)).Places);
        Assert.Empty(Find(new ArrayRecording(values, ticks), Settings(level: 1)).Places);
    }

    /// <summary>The part starts one sample before a gap. Only the samples after the gap tell that it is one.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(1)]
    public void AGapAfterTheFirstSample_IsNoEdge(int block)
    {
        double[] values = [0, 5, 5, 5, 0, 5];
        long[] ticks = [T0, T0 + 3_600_000 * Ms, T0 + 3_600_001 * Ms, T0 + 3_600_002 * Ms, T0 + 3_600_003 * Ms, T0 + 3_600_004 * Ms];
        var search = new TriggerSearch(TriggerKind.Rising, 1, 0.1, 0);
        for (var i = 0; i < values.Length; i += block) { search.Feed(values.AsSpan(i, block), ticks.AsSpan(i, block)); }
        search.End();
        Assert.Equal(ticks[5], Assert.Single(search.Places).Ticks);
    }

    /// <summary>The last sample comes after a gap and is the only one there. The user keeps it and gets it back.</summary>
    [Fact]
    public void ACaptureOfOneSample_CanBeKept()
    {
        var triggers = Find(new ArrayRecording([0, 0, 0, 5], [T0, T0 + Ms, T0 + 2 * Ms, T0 + 5000 * Ms]), Settings(TriggerKind.Above, level: 1));
        var capture = triggers.Take(Assert.Single(triggers.Places), [], CancellationToken.None)!;
        Assert.Equal([5], capture.SourceTrace.Values);

        var folder = Path.Combine(Path.GetTempPath(), $"signal-lab-{Guid.NewGuid():N}");
        try
        {
            new CaptureLibrary(folder).Keep(new NamedCapture(capture, [new CaptureSignal(Key, "AI0", Colors.Orange.ToString(), "V")]));
            var kept = Assert.Single(new CaptureLibrary(folder).List());
            Assert.Equal([5], new CaptureLibrary(folder).Open(kept)!.Capture.SourceTrace.Values);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Capture_HasTheSamplesAroundTheTrigger_OfEachChannelOfTheDevice()
    {
        var values = Signals.Sine(10_000, Rate, 7.3, 2, phase: -1);
        var triggers = Find(new ArrayRecording(values), Settings());
        var place = triggers.Places[3];
        var capture = triggers.Take(place, [Key, new SignalKey("SN1", "AI1"), new SignalKey("SN2", "AI0")], CancellationToken.None)!;
        Assert.Equal(["AI0", "AI1"], capture.Traces.Select(t => t.Signal.Name));
        var at = (int)((place.Ticks - T0) / Ms);
        Assert.Equal(values[(at - 25)..(at + 75)], capture.SourceTrace.Values);
        Assert.Equal(values[(at - 25)..(at + 75)], capture.Traces[1].Values);
        Assert.InRange(capture.SourceTrace.Seconds[25], 0, 0.001);
        Assert.InRange(capture.SourceTrace.Seconds[24], -0.001, 0);
        var steps = capture.SourceTrace.Seconds.Zip(capture.SourceTrace.Seconds.Skip(1), (a, b) => b - a);
        Assert.All(steps, step => Assert.Equal(0.001, step, 1e-12));
        Assert.Equal((place.Ticks, true), (capture.TriggerTicks, capture.IsTriggered));
    }

    /// <summary>At its start and at its end a recording has fewer samples than a capture wants.</summary>
    [Fact]
    public void Capture_IsShorter_WhereTheRecordingEnds()
    {
        var values = new double[100];
        for (var n = 10; n < 90; n++) { values[n] = 5; }
        for (var n = 95; n < 100; n++) { values[n] = 5; }
        var triggers = Find(new ArrayRecording(values), Settings(level: 1));
        Assert.Equal(2, triggers.Places.Count);
        Assert.Equal(values[..85], triggers.Take(triggers.Places[0], [], CancellationToken.None)!.SourceTrace.Values);
        Assert.Equal(values[70..], triggers.Take(triggers.Places[1], [], CancellationToken.None)!.SourceTrace.Values);

        var first = Find(new ArrayRecording([5]), Settings(TriggerKind.Above, level: 1));
        Assert.Equal([5], first.Take(first.Places[0], [], CancellationToken.None)!.SourceTrace.Values);
    }

    [Fact]
    public void Capture_DoesNotGoAcrossAGap()
    {
        var values = new double[200];
        for (var n = 100; n < 200; n++) { values[n] = 5; }
        // The stream stopped for a second, ten samples before the edge and again twenty after it.
        var ticks = Enumerable.Range(0, 200).Select(n => T0 + n * Ms + (n >= 90 ? 1000 * Ms : 0) + (n >= 120 ? 1000 * Ms : 0)).ToArray();
        var triggers = Find(new ArrayRecording(values, ticks), Settings(level: 1));
        Assert.Equal(values[90..120], triggers.Take(Assert.Single(triggers.Places), [], CancellationToken.None)!.SourceTrace.Values);
    }

    /// <summary>The interval at the trigger is much shorter than the others, and the capture still has all its samples.</summary>
    [Fact]
    public void Capture_IsWhole_WhenTheTimesAreNotEven()
    {
        var values = new double[400];
        for (var n = 200; n < 400; n++) { values[n] = 5; }
        var ticks = Enumerable.Range(0, 400).Select(n => T0 + n * Ms - (n >= 200 ? Ms * 9 / 10 : 0)).ToArray();
        var triggers = Find(new ArrayRecording(values, ticks), Settings(level: 1));
        Assert.Equal(values[175..275], triggers.Take(triggers.Places[0], [], CancellationToken.None)!.SourceTrace.Values);
    }

    [Fact]
    public void ALotOfTriggers_AreCut_AndItSaysSo()
    {
        var search = new TriggerSearch(TriggerKind.Rising, 0.5, 0.1, 0);
        var values = Enumerable.Range(0, 2 * TriggerSearch.MostPlaces + 2).Select(n => (double)(n % 2)).ToArray();
        search.Feed(values.AsSpan(0, values.Length - 2), [.. Enumerable.Range(0, values.Length - 2).Select(n => T0 + n * Ms)]);
        Assert.False(search.IsCut);
        search.Feed(values.AsSpan(values.Length - 2), [T0 + (values.Length - 2) * Ms, T0 + (values.Length - 1) * Ms]);
        search.End();
        Assert.Equal((TriggerSearch.MostPlaces, true), (search.Places.Count, search.IsCut));
    }

    [Fact]
    public async Task Lab_StepsFromTriggerToTrigger()
    {
        var recording = new ArrayRecording(Signals.Sine(10_000, Rate, 10, 2, phase: -1));
        var lab = Lab(recording);
        await lab.Work;
        Assert.Equal("1 / 100", lab.TriggerPosition);
        Assert.Equal("10,000 · 9.9990 s", lab.Range);
        Assert.False(lab.PreviousTriggerCommand.CanExecute(null));
        // The first edge is at 1 / (2 pi 10 Hz) = 15.9 ms, so the sample after it fires.
        Assert.Equal(16, lab.MarkerAt);

        // Two quick steps: the picture of the first one need not come, but the count must.
        lab.NextTriggerCommand.Execute(null);
        lab.NextTriggerCommand.Execute(null);
        await lab.Work;
        Assert.Equal(("3 / 100", 216.0), (lab.TriggerPosition, lab.MarkerAt));
        Assert.Equal(T0 + 216 * Ms, lab.Capture.Capture!.TriggerTicks);

        lab.PreviousTriggerCommand.Execute(null);
        await lab.Work;
        Assert.Equal(("2 / 100", 116.0), (lab.TriggerPosition, lab.MarkerAt));
    }

    /// <summary>The user drags the level or zooms: the picture stays at the trigger that it showed.</summary>
    [Fact]
    public async Task Lab_StaysAtTheSameTrigger_WhenTheSearchChanges()
    {
        var lab = Lab(new ArrayRecording(Signals.Sine(10_000, Rate, 10, 2, phase: -1)));
        await lab.Work;
        for (var n = 0; n < 40; n++) { lab.NextTriggerCommand.Execute(null); }
        await lab.Work;
        Assert.Equal("41 / 100", lab.TriggerPosition);

        lab.Capture.Level = 1;
        await lab.Work;
        Assert.Equal("41 / 100", lab.TriggerPosition);
        Assert.Equal(1, lab.Capture.Capture!.Level);

        lab.SetRange(new DateTime(T0), 4000, 5000);
        await lab.Work;
        Assert.Equal("1 / 10", lab.TriggerPosition);
        Assert.InRange(lab.MarkerAt, 4016, 4030);
    }

    /// <summary>The user looks at the spectrum and comes back. All that the tool showed is there again, with no new search.</summary>
    [Fact]
    public async Task Lab_ShowsTheSameAgain_AfterAnotherTool()
    {
        var recording = new ArrayRecording(Signals.Sine(10_000, Rate, 10, 2, phase: -1));
        var lab = Lab(recording);
        await lab.Work;
        lab.NextTriggerCommand.Execute(null);
        await lab.Work;
        lab.IsSpectrum = true;
        await lab.Work;
        Assert.True(double.IsNaN(lab.MarkerAt));

        var reads = recording.Reads;
        lab.IsCapture = true;
        await lab.Work;
        Assert.Equal(("2 / 100", "10,000 · 9.9990 s", 116.0), (lab.TriggerPosition, lab.Range, lab.MarkerAt));
        // Only the samples around the trigger, of the two channels. The recording starts too near to it, so the
        // first channel is read one more time to know that there is nothing before.
        Assert.Equal(3, recording.Reads - reads);
    }

    [Fact]
    public async Task Lab_SaysWhyThereIsNoCapture()
    {
        var recording = new ArrayRecording(Signals.Sine(10_000, Rate, 10, 2));
        var lab = Lab(recording);
        lab.Capture.Level = 3;
        await lab.Work;
        Assert.Contains("Nothing triggers", lab.Capture.Message);
        Assert.Equal("10,000 · 9.9990 s", lab.Range);
        Assert.False(lab.NextTriggerCommand.CanExecute(null));
        Assert.Empty(lab.TriggerPosition);

        lab.SetRange(T0 + 100_000 * Ms, T0 + 200_000 * Ms);
        await lab.Work;
        Assert.Contains("no samples", lab.Capture.Message);

        recording.IsGone = true;
        lab.SetRange(T0, T0 + 5000 * Ms);
        await lab.Work;
        Assert.Contains("not in the app any more", lab.Capture.Message);
    }

    private static RecordedLabViewModel Lab(IRecording recording)
    {
        var lab = new RecordedLabViewModel(action => action(), new CaptureLibrary(Path.Combine(Path.GetTempPath(), "no-captures")));
        lab.SetRecording(recording, [new LabSignal(Key, Brushes.Red, "V"), new LabSignal(new SignalKey("SN1", "AI1"), Brushes.Blue, "V")]);
        lab.IsCapture = true;
        lab.SetRange(new DateTime(T0), 0, 10_000);
        lab.IsOpen = true;
        return lab;
    }
}
