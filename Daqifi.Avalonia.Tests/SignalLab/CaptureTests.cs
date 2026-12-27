using Daqifi.Desktop.Channel;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

[Collection(Signals.SignalLabWorker)]
public sealed class CaptureTests : IDisposable
{
    private const long Period = TimeSpan.TicksPerSecond / 1000;
    private static readonly SignalKey Source = new("SN1", "AI0");
    private static readonly SignalKey Other = new("SN1", "AI1");
    private readonly SignalLabEngine _engine = new();
    private long _tick = 1_000_000;

    public void Dispose() => _engine.Dispose();

    [Theory]
    [InlineData(TriggerKind.Rising, new double[] { 0, 1, 2, 3, 2, 1, 0, 3 }, new[] { 3, 7 })]
    [InlineData(TriggerKind.Falling, new double[] { 3, 2, 3, 0, 3, 3, 1 }, new[] { 1, 3, 6 })]
    [InlineData(TriggerKind.Above, new double[] { 3, 3, 0, 3 }, new[] { 0, 1, 3 })]
    [InlineData(TriggerKind.Below, new double[] { 3, 0, 3 }, new[] { 1 })]
    public void Detector_FiresWhereTheSignalMeetsTheLevel(TriggerKind kind, double[] values, int[] expected) =>
        Assert.Equal(expected, All(new TriggerDetector(kind, 2.5, 0), values));

    /// <summary>The first sample is above the level already, so the signal did not go up through it.</summary>
    [Fact]
    public void Detector_NeedsToSeeTheOtherSideFirst() =>
        Assert.Equal([3], All(new TriggerDetector(TriggerKind.Rising, 1, 0), [5, 5, 0, 5]));

    [Fact]
    public void Detector_WithHysteresis_FiresOneTimeForEachCycleOfANoisySignal()
    {
        var values = Signals.Add(Signals.Sine(10_000, 1000, 2, 1, phase: -1.5), Signals.Noise(10_000, 0.05, seed: 3));
        Assert.True(All(new TriggerDetector(TriggerKind.Rising, 0, 0), values).Count > 25);
        Assert.Equal(20, All(new TriggerDetector(TriggerKind.Rising, 0, 0.4), values).Count);
    }

    [Fact]
    public void Detector_DoesNotFireOnASignalThatStaysAtTheLevel() =>
        Assert.Empty(All(new TriggerDetector(TriggerKind.Rising, 1, 0), [1, 1, 1, 1]));

    [Theory]
    [InlineData(50.0)]
    [InlineData(123.4567)]
    public void Frequency_OfASine(double hertz)
    {
        var values = Signals.Sine(1000, 1000, hertz, 2, dc: 1);
        double[] seconds = [.. Enumerable.Range(0, 1000).Select(n => n / 1000.0)];
        Assert.Equal(hertz, CycleTiming.Frequency(seconds, values, 1, 0.2), hertz * 0.001);
    }

    [Fact]
    public void Frequency_OfHalfACycle_IsNotKnown() =>
        Assert.True(double.IsNaN(CycleTiming.Frequency([0, 1, 2], [0, 1, 0], 0.5, 0)));

    /// <summary>Some of the cycles have no sample past the hysteresis. This gave 368 Hz for a sine of 450 Hz.</summary>
    [Theory]
    [InlineData(320.7, true)]
    [InlineData(450.3, false)]
    [InlineData(499.9, false)]
    public void Frequency_WithFewerThanThreeSamplesInACycle_IsNotKnown(double hertz, bool isKnown)
    {
        double[] seconds = [.. Enumerable.Range(0, 1000).Select(n => n / 1000.0)];
        var frequency = CycleTiming.Frequency(seconds, Signals.Sine(1000, 1000, hertz, 1), 0, 0.4);
        Assert.Equal(isKnown ? hertz : double.NaN, frequency, 0.5);
    }

    /// <summary>At this phase each second cycle has no sample past the hysteresis. This gave 200 Hz.</summary>
    [Fact]
    public void Frequency_WhenEachSecondCycleIsMissed_IsNotKnown()
    {
        double[] seconds = [.. Enumerable.Range(0, 1000).Select(n => n / 1000.0)];
        double[] values = [.. seconds.Select(t => Math.Sin(2 * Math.PI * 400 * t - Math.PI / 10))];
        var (lowest, highest) = (values.Min(), values.Max());
        Assert.True(double.IsNaN(CycleTiming.Frequency(seconds, values, (lowest + highest) / 2, (highest - lowest) / 5)));
    }

    [Fact]
    public void Detector_DoesNotFireOnASampleThatIsNotANumber() =>
        Assert.Equal([3], All(new TriggerDetector(TriggerKind.Rising, 1, 0), [0, double.NaN, 0, 2]));

    /// <summary>The samples before and after the trigger are the right ones, and the edge is at zero.</summary>
    [Fact]
    public void Single_KeepsTheSamplesAroundTheEdge_AndStops()
    {
        var task = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Single, 0.5, 0.1, SamplesBefore: 30, SamplesAfter: 70), Other);
        for (var n = 0; n < 1000; n++) { SendFrame(n < 400 ? 0 : 1, n); }

        var state = Eventually(task, s => s.Status == CaptureStatus.Done);
        var capture = state.Newest!;
        Assert.True(capture.IsTriggered);
        Assert.Equal(1, state.Triggers);
        Assert.Equal(100, capture.SourceTrace.Values.Length);
        Assert.Equal((0.0, 1.0), (capture.SourceTrace.Values[29], capture.SourceTrace.Values[30]));
        // The step is between two samples, and the level is half way.
        Assert.Equal(-0.0005, capture.SourceTrace.Seconds[29], 1e-9);
        Assert.Equal(0.0005, capture.SourceTrace.Seconds[30], 1e-9);
        Assert.Equal(1_000_000 + 400 * Period, capture.TriggerTicks);

        // The other channel has the same frames.
        Assert.Equal(Enumerable.Range(370, 100).Select(n => (double)n), capture.Traces[1].Values);
        Assert.Equal(capture.SourceTrace.Seconds, capture.Traces[1].Seconds);
    }

    /// <summary>An edge that comes before there are enough samples in front of it cannot be shown whole.</summary>
    [Fact]
    public void Edge_WithTooFewSamplesBeforeIt_IsLeftOut()
    {
        var task = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Normal, 0.5, 0.1, 50, 50));
        for (var n = 0; n < 300; n++) { SendFrame(n is >= 10 and < 20 or >= 200 ? 1 : 0, n); }

        var capture = Eventually(task, s => s.Newest is not null).Newest!;
        Assert.Equal(1_000_000 + 200 * Period, capture.TriggerTicks);
    }

    [Fact]
    public void Normal_WaitsForever_AndAuto_ShowsTheSignal()
    {
        var normal = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Normal, 5, 0.1, 50, 50));
        var auto = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Auto, 5, 0.1, 50, 50));
        for (var n = 0; n < 300; n++) { SendFrame(1, n); }

        var state = Eventually(auto, s => s.Newest is not null);
        Assert.False(state.Newest!.IsTriggered);
        Assert.Equal(0, state.Triggers);
        Assert.Null(normal.State.Newest);
        Assert.Equal(CaptureStatus.Armed, normal.State.Status);
    }

    [Fact]
    public void NoLevel_MeansTheMiddleOfTheSignal()
    {
        var task = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Normal, null, null, 100, 100));
        foreach (var value in Signals.Sine(3000, 1000, 20, 2, dc: 7)) { SendFrame(value, 0); }

        var capture = Eventually(task, s => s.Newest is not null).Newest!;
        Assert.Equal(7, capture.Level, 0.05);
        Assert.Equal(0.2, capture.Hysteresis, 0.01);
    }

    /// <summary>The new run starts its clock again. A capture must not join the end of one run to the start of the next.</summary>
    [Fact]
    public void Capture_NeverHasTwoRunsInIt()
    {
        var task = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Single, 0.5, 0.1, 50, 50));
        for (var n = 0; n < 200; n++) { SendFrame(0, n); }
        _tick = 5000;
        for (var n = 0; n < 400; n++) { SendFrame(n is >= 20 and < 30 or >= 300 ? 1 : 0, n); }

        var capture = Eventually(task, s => s.Newest is not null).Newest!;
        Assert.Equal(5000 + 300 * Period, capture.TriggerTicks);
        Assert.Equal(0.099, capture.SourceTrace.Seconds[^1] - capture.SourceTrace.Seconds[0], 1e-9);
    }

    /// <summary>
    /// One sample in a second, 0 V before the stop and 1 V after the next start six seconds later, on the same
    /// clock. No run has an edge in it, and six intervals are not more than what some lost samples make.
    /// </summary>
    [Theory]
    [InlineData(50)]
    [InlineData(0)]
    public void Edge_BetweenTwoRuns_IsNoTrigger_AndOneInTheNewRunIs(int before)
    {
        var task = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Single, 0.5, 0.1, before, 100 - before), Other);
        for (var n = 0; n < 60; n++) { SendSlow(0); }
        Eventually(task, s => s.Status == CaptureStatus.Armed);

        _engine.StartRun();
        _tick += 5 * TimeSpan.TicksPerSecond;
        var start = _tick;
        for (var n = 0; n < 200; n++) { SendSlow(1); }
        Assert.True(SpinWait.SpinUntil(() => _engine.IsAsleep, TimeSpan.FromSeconds(10)));
        Assert.Null(task.State.Newest);
        Assert.Equal(CaptureStatus.Armed, task.State.Status);

        for (var n = 0; n < 40; n++) { SendSlow(0); }
        for (var n = 0; n < 110; n++) { SendSlow(1); }
        var capture = Eventually(task, s => s.Newest is not null).Newest!;
        Assert.Equal(start + 240 * TimeSpan.TicksPerSecond, capture.TriggerTicks);
        Assert.All(capture.Traces, t => Assert.Equal(100, t.Values.Length));

        void SendSlow(double value)
        {
            Send(Source, value);
            Send(Other, value);
            _tick += TimeSpan.TicksPerSecond;
        }
    }

    /// <summary>The stream stops after the edge and before the last sample of the picture.</summary>
    [Fact]
    public void Capture_ThatWasNotComplete_IsNotFinishedWithTheNextRun()
    {
        var task = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Single, 0.5, 0.1, 50, 50));
        for (var n = 0; n < 120; n++) { SendFrame(n < 100 ? 0 : 1, n); }
        Eventually(task, s => s.Status == CaptureStatus.Fired);

        _engine.StartRun();
        for (var n = 0; n < 200; n++) { SendFrame(1, n); }
        Eventually(task, s => s.Status == CaptureStatus.Armed);
        Assert.True(SpinWait.SpinUntil(() => _engine.IsAsleep, TimeSpan.FromSeconds(10)));
        Assert.Null(task.State.Newest);
    }

    /// <summary>The first samples do not show how large the signal gets.</summary>
    [Fact]
    public void NoLevel_FindsAPulseAfterAFlatLine()
    {
        var task = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Single, null, null, 50, 50));
        for (var n = 0; n < 200; n++) { SendFrame(0, n); }
        Eventually(task, s => s.Status == CaptureStatus.Armed);
        for (var n = 0; n < 200; n++) { SendFrame(n is >= 100 and < 110 ? 5 : 0, n); }

        var capture = Eventually(task, s => s.Newest is not null).Newest!;
        Assert.Equal(1_000_000 + 300 * Period, capture.TriggerTicks);
        Assert.Equal(2.5, capture.Level, 1e-9);
    }

    [Fact]
    public void NoLevel_FollowsASlowSignal_AndForgetsASpike()
    {
        var task = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Single, null, null, 50, 50));
        SendFrame(100, 0);
        foreach (var value in Signals.Sine(4000, 1000, 2, 1))
        {
            SendFrame(value, 0);
            if (_tick % (50 * Period) == 0) { Thread.Sleep(1); }
        }

        Assert.InRange(Eventually(task, s => s.Newest is not null).Newest!.Level, -0.5, 0.5);
    }

    /// <summary>The user drags the level and leaves the hysteresis empty. One spike made that 0.25 V, and nothing fired any more.</summary>
    [Fact]
    public void Level_WithAutomaticHysteresis_ForgetsASpike()
    {
        var task = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Normal, 1, null, 50, 50));
        Send(5, count: 500);
        var before = Eventually(task, s => s.Triggers > 0).Triggers;
        // More than one, because the search leaves out some samples after a capture.
        for (var i = 0; i < 10; i++)
        {
            SendFrame(6, 0);
            SendFrame(1, 0);
            Thread.Sleep(20);
        }

        before = task.State.Triggers;
        for (var i = 0; i < 100 && task.State.Triggers < before + 3; i++) { Send(5, count: 100); }
        Assert.True(task.State.Triggers >= before + 3);
        Assert.InRange(task.State.Newest!.Hysteresis, 0.005, 0.05);

        void Send(double hertz, int count)
        {
            foreach (var value in Signals.Sine(count, 1000, hertz * 10, 0.1, dc: 1)) { SendFrame(value, 0); }
            Thread.Sleep(5);
        }
    }

    /// <summary>25 single samples are lost, one at a time, which gave 226 Hz.</summary>
    [Fact]
    public void Trace_WithSingleLostSamples_HasALongestPartWithoutThem()
    {
        int[] at = [.. Enumerable.Range(0, 1000).Where(n => n >= 400 || n % 16 != 1)];
        var trace = new CaptureTrace(Source, [.. at.Select(n => n / 1000.0)], [.. at.Select(n => n % 4 == 0 ? 1.0 : 0)]);
        var whole = trace.WithoutGap();
        Assert.Equal(250, CycleTiming.Frequency(trace.Seconds.AsSpan(whole), trace.Values.AsSpan(whole), 0.5, 0.2), 0.01);
        // The last lost sample is number 385, so the part has 386 to 999.
        Assert.Equal((at.Length - 614)..at.Length, whole);
    }

    /// <summary>19 of 1000 samples are lost, which gave 49 Hz.</summary>
    [Fact]
    public void Trace_WithLostSamples_HasALongestPartWithoutThem()
    {
        int[] at = [.. Enumerable.Range(0, 1020).Where(n => n is < 400 or >= 419)];
        var trace = new CaptureTrace(Source, [.. at.Select(n => n / 1000.0)], [.. at.Select(n => Math.Sin(2 * Math.PI * 50 * n / 1000))]);
        var whole = trace.WithoutGap();
        Assert.Equal(400..1001, whole);
        Assert.Equal(50, CycleTiming.Frequency(trace.Seconds.AsSpan(whole), trace.Values.AsSpan(whole), 0, 0.2), 0.01);
        Assert.Equal(0..3, new CaptureTrace(Source, [0, 1, 2], [0, 0, 0]).WithoutGap());
        Assert.Equal(0..1, new CaptureTrace(Source, [0], [0]).WithoutGap());
    }

    [Fact]
    public void Auto_KeepsTheLastTriggeredCapture_AfterAStop_AndTheWorkerSleeps()
    {
        var task = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Auto, 0.5, 0.1, 50, 50));
        for (var n = 0; n < 300; n++) { SendFrame(n >= 150 ? 1 : 0, n); }
        Eventually(task, s => s.Triggers == 1);

        Assert.True(SpinWait.SpinUntil(() => _engine.IsAsleep, TimeSpan.FromSeconds(10)));
        Assert.True(task.State.Newest!.IsTriggered);
    }

    [Fact]
    public void AnotherDevice_IsNotInTheCapture()
    {
        var task = Add(new CaptureSettings(TriggerKind.Rising, TriggerMode.Single, 0.5, 0.1, 10, 10), new SignalKey("SN2", "AI0"));
        for (var n = 0; n < 100; n++)
        {
            Send(new SignalKey("SN2", "AI0"), n);
            SendFrame(n < 50 ? 0 : 1, n);
        }

        Assert.Single(Eventually(task, s => s.Newest is not null).Newest!.Traces);
    }

    private static List<int> All(TriggerDetector detector, double[] values)
    {
        var found = new List<int>();
        for (var at = detector.Find(values, 0); at >= 0; at = detector.Find(values, at + 1)) { found.Add(at); }
        return found;
    }

    private CaptureTask Add(CaptureSettings settings, params SignalKey[] others)
    {
        var task = new CaptureTask(Source, others, settings);
        _engine.Add(task);
        return task;
    }

    private void SendFrame(double source, double other)
    {
        Send(Source, source);
        Send(Other, other);
        _tick += Period;
    }

    private void Send(SignalKey key, double value) => _engine.Log(new DataSample
    {
        DeviceSerialNo = key.DeviceSerial, ChannelName = key.Name, Value = value, TimestampTicks = _tick,
    });

    private static CaptureState Eventually(CaptureTask task, Func<CaptureState, bool> condition)
    {
        Assert.True(SpinWait.SpinUntil(() => condition(task.State), TimeSpan.FromSeconds(10)), $"The capture did not get there in 10 s: {task.State}");
        return task.State;
    }
}
