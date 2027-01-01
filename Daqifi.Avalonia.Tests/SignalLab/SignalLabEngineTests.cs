using System.Diagnostics;
using System.Collections.Concurrent;
using Avalonia.Media;
using Daqifi.Desktop.Channel;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The lab from <c>ILogger.Log</c> to its results, with its real worker thread (docs/signal-lab.md, N6).</summary>
[Collection(Signals.SignalLabWorker)]
public class SignalLabEngineTests
{
    private const string Serial = "SN1";
    private const long Period = TimeSpan.TicksPerSecond / 1000;

    [Theory]
    [InlineData("AI0 - AI1")]
    [InlineData("sqrt(AI0^2 + AI1^2)")]
    public void MathChannel_HasOneExactValueForEachFrame(string text)
    {
        using var engine = new SignalLabEngine();
        var results = new ConcurrentQueue<DataSample>();
        engine.MathSampleReady = results.Enqueue;
        engine.Add(Math2(text));

        const int frames = 5000;
        var a = Signals.Noise(frames, 1, seed: 1);
        var b = Signals.Noise(frames, 1, seed: 2);
        for (var n = 0; n < frames; n++)
        {
            Send(engine, "AI0", n, a[n]);
            Send(engine, "AI1", n, b[n]);
        }

        Eventually(() => results.Count == frames);
        var n2 = 0;
        foreach (var sample in results)
        {
            var expected = text == "AI0 - AI1" ? a[n2] - b[n2] : Math.Sqrt(a[n2] * a[n2] + b[n2] * b[n2]);
            Assert.Equal(expected, sample.Value, 1e-12);
            Assert.Equal(TimeOf(n2), sample.TimestampTicks);
            Assert.Equal("M1", sample.ChannelName);
            n2++;
        }
    }

    [Fact]
    public void MathChannel_LeavesOutAFrameWithoutAllItsInputs()
    {
        using var engine = new SignalLabEngine();
        var results = new ConcurrentQueue<DataSample>();
        engine.MathSampleReady = results.Enqueue;
        engine.Add(Math2("AI0 + AI1"));

        // AI0 has frames 0, 1, 3, 4 and AI1 has frames 1, 2, 3, 4.
        foreach (var n in new[] { 0, 1, 3, 4 }) { Send(engine, "AI0", n, n); }
        foreach (var n in new[] { 1, 2, 3, 4 }) { Send(engine, "AI1", n, n); }

        Eventually(() => results.Count == 3);
        Assert.Equal([2.0, 6.0, 8.0], results.Select(s => s.Value));
    }

    [Fact]
    public void MathChannel_CountsTheFramesWithNoResult()
    {
        using var engine = new SignalLabEngine();
        Assert.True(MathExpression.TryRead("sqrt(AI0)", ["AI0"], out var expression, out _));
        var task = new MathTask(new SignalKey(Serial, "M1"), expression!, [new SignalKey(Serial, "AI0")], "#FFFFFFFF");
        engine.Add(task);
        for (var n = 0; n < 10; n++) { Send(engine, "AI0", n, n % 2 == 0 ? 4 : -4); }

        Eventually(() => task.Computed == 5 && task.Rejected == 5);
        Assert.Equal(2, task.Latest!.Value);
    }

    /// <summary>A water meter: 7.5 pulses a second for each liter a minute.</summary>
    [Fact]
    public void Frequency_InAFormula_LooksAtTheSamplesBefore()
    {
        using var engine = new SignalLabEngine();
        Assert.True(MathExpression.TryRead("freq(AI0, 1, 2.3) / 7.5 + 0 * AI0", ["AI0"], out var expression, out _));
        var key = new SignalKey(Serial, "AI0");
        var task = new MathTask(new SignalKey(Serial, "M1"), expression!, [key, key], "#FFFFFFFF");
        engine.Add(task);
        for (var n = 0; n < 3000; n++) { Send(engine, "AI0", n, n * 0.06 % 1 < 0.5 ? 3.3 : 0); }

        Eventually(() => task.Computed + task.Rejected == 3000);
        Assert.Equal(8, task.Latest!.Value, 0.01);
    }

    /// <summary>The math channel stays when the user stops, sets a lower rate and starts again.</summary>
    [Fact]
    public void MathChannel_AtALowerRate_HasOneGap_NotOneForEachSample()
    {
        using var engine = new SignalLabEngine();
        var results = new ConcurrentQueue<DataSample>();
        engine.MathSampleReady = results.Enqueue;
        engine.Add(Math2("AI0 - AI1"));
        for (var n = 0; n < 40; n++)
        {
            var frame = n < 20 ? n : 1000 + 10 * n;
            Send(engine, "AI0", frame, 1);
            Send(engine, "AI1", frame, 1);
        }

        Eventually(() => results.Count == 40);
        Assert.Equal([20], results.Select((sample, at) => (sample, at)).Where(r => r.sample.FollowsGap).Select(r => r.at));
    }

    /// <summary>The worker sleeps when a stream stops. The next stream must wake it, each time.</summary>
    [Fact]
    public void Worker_SleepsAfterAStream_AndWakesForTheNextOne()
    {
        using var engine = new SignalLabEngine();
        var results = new ConcurrentQueue<DataSample>();
        engine.MathSampleReady = results.Enqueue;
        engine.Add(Math2("AI0 + AI1"));
        for (var n = 0; n < 3; n++)
        {
            Eventually(() => engine.IsAsleep);
            Send(engine, "AI0", n, n);
            Send(engine, "AI1", n, n);
            Eventually(() => results.Count == n + 1);
        }
    }

    /// <summary>
    /// The stream stopped between the two samples of a frame. The clock of the next one starts at zero, so
    /// that sample must not hold back the new ones. All values of the old run are there when EndRun returns.
    /// </summary>
    [Fact]
    public void MathChannel_IsDoneWithTheLastRun_BeforeTheNextOne()
    {
        for (var run = 0; run < 20; run++)
        {
            using var engine = new SignalLabEngine();
            var results = new ConcurrentQueue<DataSample>();
            engine.MathSampleReady = results.Enqueue;
            engine.Add(Math2("AI0 + AI1"));
            for (var n = 1000; n < 3000; n++)
            {
                Send(engine, "AI0", n, 1);
                Send(engine, "AI1", n, 1);
            }

            Send(engine, "AI0", 9000, 1);
            engine.EndRun();
            Assert.Equal(2000, results.Count);

            engine.StartRun();
            Send(engine, "AI0", 0, 5);
            Send(engine, "AI1", 0, 5);
            Eventually(() => results.Count == 2001);
            Assert.Equal(10, results.Last().Value);
        }
    }

    [Fact]
    public void RemovedMathChannel_GivesNoMoreValues()
    {
        using var engine = new SignalLabEngine();
        var count = 0;
        engine.MathSampleReady = _ => Interlocked.Increment(ref count);
        var task = Math2("AI0 - AI1");
        engine.Add(task);
        engine.Add(new SpectrumTask(new SignalKey(Serial, "AI0"), new SpectrumSettings(256)));
        for (var n = 0; n < 2000; n++)
        {
            Send(engine, "AI0", n, 1);
            Send(engine, "AI1", n, 1);
        }

        engine.Remove(task);
        var after = Volatile.Read(ref count);
        for (var n = 2000; n < 4000; n++)
        {
            Send(engine, "AI0", n, 1);
            Send(engine, "AI1", n, 1);
        }

        Thread.Sleep(5 * SignalLabEngine.CycleMs);
        Assert.Equal(after, Volatile.Read(ref count));
    }

    [Fact]
    public void MathChannel_RefusesInputsOfTwoDevices()
    {
        Assert.True(MathExpression.TryRead("AI0 - AI1", ["AI0", "AI1"], out var expression, out _));
        Assert.Throws<ArgumentException>(() => new MathTask(
            new SignalKey(Serial, "M1"), expression!, [new SignalKey(Serial, "AI0"), new SignalKey("SN2", "AI1")], "#FFFFFFFF"));
    }

    [Fact]
    public void Spectrum_IsRoughAtOnce_ThenHasTheChosenLength()
    {
        using var engine = new SignalLabEngine();
        var task = new SpectrumTask(new SignalKey(Serial, "AI0"), new SpectrumSettings(4096));
        engine.Add(task);
        var signal = Signals.Sine(5000, 1000, 50, 2);

        for (var n = 0; n < 600; n++) { Send(engine, "AI0", n, signal[n]); }
        Eventually(() => task.State.Frame is not null && task.State.Collected == 600);
        Assert.True(task.State.IsFilling);
        Assert.Equal(257, task.State.Frame!.Power.Count);

        for (var n = 600; n < 5000; n++) { Send(engine, "AI0", n, signal[n]); }
        Eventually(() => !task.State.IsFilling && task.State.Frame!.Power.Count == 2049);
        var peak = task.State.Frame!.Peaks[0];
        Assert.Equal(50, peak.FrequencyHz, 0.01);
        Assert.Equal(2, peak.Amplitude, 0.02);
    }

    /// <summary>Also a gap that is shorter than the time between two frames: the newest frame has no samples of before it.</summary>
    [Fact]
    public void SpectrumOverTime_IsEmpty_WhereSamplesAreMissing()
    {
        using var engine = new SignalLabEngine();
        var task = new SpectrumTask(new SignalKey(Serial, "AI0"), new SpectrumSettings(256));
        engine.Add(task);
        var signal = Signals.Sine(20_000, 1000, 50, 2);
        for (var n = 0; n < 2000; n++) { Send(engine, "AI0", n, signal[n]); }
        Eventually(() => EndOf(task.OverTime) > TimeOf(1870));

        for (var n = 5000; n < 6000; n++) { Send(engine, "AI0", n, signal[n]); }
        // The last frame before the gap has its middle at 1.872 s, and the first one after it at 5.128 s or later: 65 columns.
        Eventually(() => EndOf(task.OverTime) > TimeOf(5870));
        Assert.InRange(EmptyColumns(task.OverTime, 80), 60, 79);
        Assert.Equal(0, EmptyColumns(task.OverTime, 1));
    }

    private static long EndOf(Spectrogram spectrogram) => spectrogram.Copy(new float[spectrogram.Columns * Spectrogram.Rows]).EndTicks;

    /// <summary>How many of the newest <paramref name="count"/> columns have no frame.</summary>
    private static int EmptyColumns(Spectrogram spectrogram, int count)
    {
        var cells = new float[spectrogram.Columns * Spectrogram.Rows];
        spectrogram.Copy(cells);
        return cells.Chunk(Spectrogram.Rows).TakeLast(count).Count(column => float.IsNaN(column[0]));
    }

    /// <summary>The last samples of a stream must show, however long the task waits before it looks at them.</summary>
    [Fact]
    public void Worker_DoesNotSleep_WhileATaskWaitsWithSamples()
    {
        using var engine = new SignalLabEngine();
        var task = new WaitingTask();
        engine.Add(task);
        Eventually(() => task.Runs > 0);
        Eventually(() => engine.IsAsleep);
        Assert.True(task.HasRunAfterTheWait);
    }

    private sealed class WaitingTask : LabTask
    {
        private volatile int _runs;
        private volatile bool _hasRunAfterTheWait;

        public int Runs => _runs;

        public bool HasRunAfterTheWait => _hasRunAfterTheWait;

        protected override void Run(SignalLabEngine engine)
        {
            var now = Stopwatch.GetTimestamp();
            if (_runs++ == 0) { NextAt = now + 2 * Stopwatch.Frequency; }
            else if (now >= NextAt) { _hasRunAfterTheWait = true; }
        }
    }

    [Fact]
    public void Task_ThatAnErrorStopped_SaysSo_AndTheOthersGoOn()
    {
        using var engine = new SignalLabEngine();
        var tool = new BrokenTool(engine);
        tool.Show(new LabSignal(new SignalKey(Serial, "AI0"), Brushes.Red, "V"));
        var other = new WaitingTask();
        engine.Add(other);

        Eventually(() => tool.Task.HasFailed && other.Runs > 0);
        tool.Refresh();
        Assert.Equal("This tool stopped because of an error. Select it again to start it.", tool.Message);
        Assert.Equal(1, tool.Task.Runs);
    }

    private sealed class BrokenTask : LabTask
    {
        private volatile int _runs;

        public int Runs => _runs;

        protected override void Run(SignalLabEngine engine)
        {
            _runs++;
            throw new InvalidOperationException("This task always fails.");
        }
    }

    private sealed class BrokenTool(SignalLabEngine engine) : LabToolViewModel(engine, () => 0)
    {
        public BrokenTask Task { get; } = new();

        public override bool HasResult => false;

        protected override string WhatItShows => "nothing";

        protected override LabTask CreateTask(SignalKey key) => Task;

        protected override bool Take(LabTask task, bool withNumbers) => false;

        protected override void Clear()
        {
        }
    }

    [Fact]
    public void Spectrum_DoesNotUseSamplesFromBeforeAGap()
    {
        using var engine = new SignalLabEngine();
        for (var n = 0; n < 10; n++) { Send(engine, "AI0", n, 1); }
        Assert.False(engine.IsCollecting);

        var task = new SpectrumTask(new SignalKey(Serial, "AI0"), new SpectrumSettings(1024));
        engine.Add(task);
        for (var n = 0; n < 1000; n++) { Send(engine, "AI0", n, 100); }
        for (var n = 1500; n < 1900; n++) { Send(engine, "AI0", n, 1); }

        Eventually(() => task.State.Collected == 400);
        Eventually(() => task.State.Frame is { Dc: < 1.0001 and > 0.9999 });
    }

    [Fact]
    public void Log_MakesNoObject()
    {
        using var engine = new SignalLabEngine();
        engine.Add(new SpectrumTask(new SignalKey(Serial, "Other"), new SpectrumSettings(256)));
        var sample = Sample("AI0", 1, 1);
        engine.Log(sample);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var n = 0; n < 10_000; n++) { engine.Log(sample); }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static MathTask Math2(string text)
    {
        Assert.True(MathExpression.TryRead(text, ["AI0", "AI1"], out var expression, out var error), error);
        return new MathTask(new SignalKey(Serial, "M1"), expression!,
            [new SignalKey(Serial, "AI0"), new SignalKey(Serial, "AI1")], "#FFFFFFFF");
    }

    private static long TimeOf(int frame) => 1_000_000 + frame * Period;

    private static DataSample Sample(string channel, int frame, double value) =>
        new() { DeviceSerialNo = Serial, ChannelName = channel, TimestampTicks = TimeOf(frame), Value = value };

    private static void Send(SignalLabEngine engine, string channel, int frame, double value) =>
        engine.Log(Sample(channel, frame, value));

    private static void Eventually(Func<bool> condition) =>
        Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(10)), "The lab did not get there in 10 s.");
}
