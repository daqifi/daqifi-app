using System.Diagnostics;
using Avalonia.Headless;
using Avalonia.Threading;

// Run the UI thread of the headless app, and measure how long it was busy.

internal static partial class HeadlessBench
{
    /// <summary>Which row the end-of-run UI-stall probe belongs to. GRAPH-LIVE is the live plot,
    /// which is what a hardware run stalls on; a --scripted run never opens it, so each state
    /// re-points this at the row it actually exercised rather than filing its latency under a row
    /// the run did not run.</summary>
    private static (int Tier, string Row) UiProbe = (2, "GRAPH-LIVE");
    private static readonly List<double> PumpLatenciesMs = [];

    /// <summary>Per pump iteration, the dispatcher drain plus the render tick that follows it — so,
    /// unlike <see cref="PumpLatenciesMs"/>, it includes layout and the plot's draw. Index-aligned
    /// with <see cref="PumpLatenciesMs"/>.</summary>
    private static readonly List<double> FrameLatenciesMs = [];

    /// <summary>Drain the dispatcher and tick the headless render timer. Also the UI-stall probe:
    /// a single RunJobs that takes long is exactly what a user experiences as a freeze.</summary>
    private static void Pump()
    {
        for (var i = 0; i < 4; i++)
        {
            var sw = Stopwatch.StartNew();
            // Fire the DispatcherTimers that are due, as the app's real dispatcher loop does. RunJobs
            // only runs queued jobs, and a timer becomes a job only after some other job has run, so
            // on an idle UI the live plot's 16 ms render timer almost never ticked here: the plot did
            // not redraw during a stream, and since #595 it would not even take in its samples. One
            // empty job per pump lets the dispatcher promote whatever timers are due.
            Dispatcher.UIThread.Post(static () => { }, DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
            PumpLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            FrameLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
        }
    }

    private static void PumpFor(TimeSpan duration)
    {
        var deadline = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < deadline) { Pump(); Thread.Sleep(10); }
    }

    private static bool PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            Pump();
            if (condition()) { return true; }
            Thread.Sleep(20);
        }
        return condition();
    }

    private static void ReportPumpLatency()
    {
        if (PumpLatenciesMs.Count == 0) { return; }
        var max = PumpLatenciesMs.Max();
        var over100 = PumpLatenciesMs.Count(l => l > 100);
        Emit(UiProbe.Tier, UiProbe.Row, "unexpected", max > 250 ? "finding" : "pass",
             $"UI pump max {max:F0} ms; {over100} of {PumpLatenciesMs.Count} pumps over 100 ms");
    }

    /// <summary>
    /// Max, p99 and count over 100 ms of the UI frames recorded between two
    /// <see cref="FrameLatenciesMs"/> positions. A frame is one dispatcher drain plus one render
    /// tick: Avalonia lays out — and OxyPlot redraws — on the render tick, so the dispatcher drain
    /// alone (<see cref="PumpLatenciesMs"/>) never sees the plot's draw.
    /// </summary>
    private static (double Max, double P99, int Over100, int Count) FrameStats(int from, int to, List<double>? source = null)
    {
        var frames = (source ?? FrameLatenciesMs).Skip(from).Take(to - from).OrderBy(l => l).ToList();
        if (frames.Count == 0) { return (double.NaN, double.NaN, 0, 0); }
        var p99 = frames[(int)Math.Min(frames.Count - 1, Math.Floor(frames.Count * 0.99))];
        return (frames[^1], p99, frames.Count(l => l > 100), frames.Count);
    }

    /// <summary>The three slowest frames between two positions, each with its approximate offset into
    /// the window (frames are evenly spread over <paramref name="seconds"/>), so a one-off first-draw
    /// cost can be told from a stall that recurs.</summary>
    private static string SlowestFrames(int from, int to, double seconds)
    {
        var count = to - from;
        if (count <= 0) { return "none"; }
        return string.Join(", ", Enumerable.Range(from, count)
            .OrderByDescending(i => FrameLatenciesMs[i]).Take(3)
            .Select(i => $"{FrameLatenciesMs[i]:F0} ms at {(i - from) * seconds / count:F1} s"));
    }
}
