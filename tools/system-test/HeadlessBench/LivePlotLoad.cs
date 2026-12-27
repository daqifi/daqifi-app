using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;

// The live-plot load checks of a run on a real board (issue #595). With --all-ai, every analog
// input is on and the rate is at the device's cap. A STREAM-LOAD/limits row reports sample loss
// from the device's own timestamps, the UI-pump maximum during the stream, and what one live-plot
// redraw costs. The same load without a board is --scripted plot-ingest (States/PlotIngest.cs).

internal static partial class HeadlessBench
{
    /// <summary>Set by <c>--all-ai</c>: turn on every analog input, not only the first one.</summary>
    private static bool _allAi;

    /// <summary>Device-timestamp deltas between consecutive samples of one channel. Filled under
    /// the STREAM-AI counter's own lock, read after that counter is unsubscribed.</summary>
    private sealed class DeviceGapTally
    {
        public readonly List<long> Deltas = [];
        public void Note(long deltaTicks) => Deltas.Add(deltaTicks);
    }

    private readonly record struct RedrawCost(int Count, double MedianMs, double MaxMs, int Points);

    /// <summary>Set by <c>--hold-ui N</c>: halfway through the stream, the UI thread holds the live
    /// plot's lock for N seconds, the long UI job of #595. The firmware gives up on a host that has
    /// not read for 10 s, so N over 10 is the case that lost samples before the fix.</summary>
    private static int _holdUiSeconds;

    /// <summary>Set by <c>--hold-reader N</c>: halfway through the stream, the device reader thread
    /// is held for N seconds, once. That thread is Core's consumer, which also reads the port, so
    /// the firmware drops what its buffer cannot keep and the stream has a real gap. Since #600 the
    /// UI hold above can no longer cause one. STREAM-GAP then checks that the user is told (#595).</summary>
    private static int _holdReaderSeconds;

    /// <summary>STREAM-AI's window: <c>--seconds</c> of pumping, with the <c>--hold-ui</c> or
    /// <c>--hold-reader</c> hold in the middle of it when one was asked for.</summary>
    private static void PumpStreamWindow(DaqifiViewModel shell, IChannel ai)
    {
        var holdUi = _holdUiSeconds > 0 && shell.Plotter is not null;
        if (!holdUi && _holdReaderSeconds <= 0)
        {
            PumpFor(TimeSpan.FromSeconds(_seconds));
            return;
        }

        PumpFor(TimeSpan.FromSeconds(_seconds / 2.0));
        if (holdUi)
        {
            Console.WriteLine($"[INFO] holding the live plot's lock on the UI thread for {_holdUiSeconds} s");
            lock (shell.Plotter!.PlotModel.SyncRoot)
            {
                Thread.Sleep(TimeSpan.FromSeconds(_holdUiSeconds));
            }
        }
        if (_holdReaderSeconds > 0) { HoldReader(ai); }
        PumpFor(TimeSpan.FromSeconds(_seconds / 2.0));
    }

    /// <summary>Holds the device reader thread for <see cref="_holdReaderSeconds"/> inside one
    /// sample callback of <paramref name="ai"/>, which Core raises on that thread. The UI goes on
    /// pumping, so the hold is the reader's alone. Returns when the reader is free again.</summary>
    private static void HoldReader(IChannel ai)
    {
        var state = 0; // 0 armed, 1 holding, 2 released
        OnChannelUpdatedHandler hold = (_, _) =>
        {
            if (Interlocked.CompareExchange(ref state, 1, 0) != 0) { return; }
            Thread.Sleep(TimeSpan.FromSeconds(_holdReaderSeconds));
            Volatile.Write(ref state, 2);
        };
        ai.OnChannelUpdated += hold;
        Console.WriteLine($"[INFO] holding the device reader thread for {_holdReaderSeconds} s");
        PumpUntil(() => Volatile.Read(ref state) == 2, TimeSpan.FromSeconds(_holdReaderSeconds + 10));
        ai.OnChannelUpdated -= hold;
    }

    /// <summary>
    /// STREAM-GAP/works: the user is told about a gap in the stream, once, and only when there is
    /// one (#595). Core finds the gap; the bell must hold exactly one notice for this device when
    /// Core counted any gap, and none when it counted none. With <c>--hold-reader</c>, the run must
    /// also have a gap. The rig's own device-timestamp tally is reported beside Core's count.
    /// </summary>
    private static void ReportStreamGap(Window main, DaqifiViewModel shell, IStreamingDevice device,
        DeviceGapTally gaps, int commandedRate, string? shot)
    {
        var coreGaps = (device as AbstractStreamingDevice)?.StreamGapCount ?? -1;
        var coreGapSeconds = (device as AbstractStreamingDevice)?.StreamGapTime.TotalSeconds ?? double.NaN;
        var notices = shell.NotificationList
            .Where(n => n.DeviceSerialNo == device.DeviceSerialNo && n.Message.Contains(": samples are missing. "))
            .Select(n => n.Message)
            .ToList();
        double periodTicks = commandedRate > 0 ? TimeSpan.TicksPerSecond / (double)commandedRate : double.NaN;
        var rigGapDeltas = gaps.Deltas.Where(d => d > 2 * periodTicks).ToList();
        var rigGaps = rigGapDeltas.Count;
        var rigGapSeconds = rigGapDeltas.Sum(d => (double)d) / TimeSpan.TicksPerSecond;
        var pass = coreGaps >= 0
                   && notices.Count == (coreGaps > 0 ? 1 : 0)
                   && (_holdReaderSeconds <= 0 || coreGaps > 0);

        // What the user sees: the bell's panel, open, with the notice in it.
        if (notices.Count > 0)
        {
            shell.IsNotificationsOpen = true;
            PumpFor(TimeSpan.FromMilliseconds(600));
            shot = Capture(main, "t2-07b-gap-notice");
            shell.IsNotificationsOpen = false;
            Pump();
        }

        Step(2, "STREAM-GAP", "works", pass,
             $"{(_holdReaderSeconds > 0 ? $"reader held for {_holdReaderSeconds} s; " : "no hold; ")}" +
             $"Core found {coreGaps} gaps, {coreGapSeconds:F3} s in all (the rig's own device-timestamp tally: " +
             $"{rigGaps} over 2 periods, {rigGapSeconds:F3} s); " +
             $"{notices.Count} gap notices in the bell for this device" +
             (notices.Count > 0 ? $": \"{notices[0]}\"" : ""),
             shot);
    }

    /// <summary>The rest of the analog inputs, through the tile command a user clicks.</summary>
    private static void EnableEveryOtherAnalogInput(ChannelsPaneViewModel pane, IChannel first)
    {
        foreach (var tile in pane.AnalogInputs.ToList())
        {
            if (ReferenceEquals(tile.Channel, first) || tile.IsActive) { continue; }
            pane.ToggleChannelCommand.Execute(tile);
            Pump();
        }
    }

    /// <summary>Turns every analog input off again, so the shared bench board is left with no
    /// channel enabled.</summary>
    private static void DisableEveryAnalogInput(ChannelsPaneViewModel pane)
    {
        foreach (var tile in pane.AnalogInputs.ToList())
        {
            if (!tile.IsActive) { continue; }
            pane.ToggleChannelCommand.Execute(tile);
            Pump();
        }
    }

    /// <summary>
    /// What one full live-plot redraw costs on the UI thread: the model update plus OxyPlot's render
    /// into its canvas, forced through the view's own <c>InvalidatePlot</c> and a layout pass. Taken
    /// while the device is still streaming, so the ingest contends with it exactly as in use.
    /// </summary>
    private static RedrawCost MeasureLiveRedraw(Window main, int count = 15)
    {
        var view = main.GetVisualDescendants().OfType<OxyPlot.Avalonia.PlotView>()
            .FirstOrDefault(v => v.Name == "DataLog");
        if (view is null || !view.IsEffectivelyVisible || view.ActualModel is null)
        {
            return default;
        }

        var times = new List<double>(count);
        for (var i = 0; i < count; i++)
        {
            var sw = Stopwatch.StartNew();
            view.InvalidatePlot(true);
            view.UpdateLayout();
            times.Add(sw.Elapsed.TotalMilliseconds);
            Pump();
        }

        times.Sort();
        var points = view.ActualModel.Series.OfType<OxyPlot.Series.DataPointSeries>()
            .Sum(s => s.ItemsSource is System.Collections.ICollection c ? c.Count : 0);
        return new RedrawCost(count, times[count / 2], times[^1], points);
    }

    /// <summary>
    /// STREAM-LOAD/limits, for <c>--all-ai</c> runs: was every sample delivered while all analog
    /// inputs streamed at the cap, and did the UI stay responsive? Loss is judged by the device's
    /// own timestamps on the counted channel, so it measures samples the board took and the app
    /// never saw — the firmware drops them when the host stops reading.
    /// </summary>
    private static void ReportStreamLoad(IStreamingDevice device, IChannel ai, bool started, int counted,
        double window, int commandedRate, double deviceSpan, DeviceGapTally gaps, int pumpsFrom, int pumpsTo,
        RedrawCost redraw, LoggingSession? session, string? shot)
    {
        if (!_allAi) { return; }

        var activeAi = device.DataChannels.Count(c => c.IsAnalog && c.IsActive && c.Direction == ChannelDirection.Input);
        // Both spans run from the first to the last counted sample (STREAM-AI measures them that
        // way), so a span of S seconds at R Hz should hold S * R intervals: S * R + 1 samples.
        var expectedByDevice = double.IsNaN(deviceSpan) ? double.NaN : deviceSpan * commandedRate + 1;
        var lossByDevice = expectedByDevice > 0 ? 1 - counted / expectedByDevice : double.NaN;
        var lossByWall = window > 0 && commandedRate > 0 ? 1 - counted / (window * commandedRate + 1) : double.NaN;

        double periodTicks = commandedRate > 0 ? TimeSpan.TicksPerSecond / (double)commandedRate : double.NaN;
        long gapCount = 0, maxGapTicks = 0;
        double missingTicks = 0;
        // No lock: the counter that fills this was unsubscribed when the stream stopped.
        foreach (var d in gaps.Deltas)
        {
            if (d > maxGapTicks) { maxGapTicks = d; }
            if (d > 2 * periodTicks)
            {
                gapCount++;
                missingTicks += d - periodTicks;
            }
        }

        var (pumpMax, pumpP99, pumpsOver100, pumpCount) = FrameStats(pumpsFrom, pumpsTo);
        var jobsMax = FrameStats(pumpsFrom, pumpsTo, PumpLatenciesMs).Max;

        var perChannelInSession = session?.SampleCount is { } n && activeAi > 0 ? n / activeAi : (long?)null;
        var missingSeconds = missingTicks / TimeSpan.TicksPerSecond;
        var pass = started && activeAi > 1 && lossByDevice <= 0.001 && missingSeconds <= deviceSpan * 0.001;

        Step(2, "STREAM-LOAD", "limits", pass,
             (
                 $"{activeAi} analog inputs at {commandedRate} Hz for {window:F1} s; '{ai.Name}' got {counted} samples " +
                 $"against {expectedByDevice:F0} by the device clock -> loss {lossByDevice:P3} " +
                 $"(by wall clock {lossByWall:P3}); {gapCount} device-timestamp gaps over 2 periods, " +
                 $"{missingSeconds:F3} s missing, largest {maxGapTicks / 10_000.0:F2} ms; " +
                 $"session holds {perChannelInSession?.ToString(CultureInfo.InvariantCulture) ?? "?"} per channel; " +
                 $"UI frame during the stream: max {pumpMax:F0} ms, p99 {pumpP99:F1} ms, {pumpsOver100} of {pumpCount} over 100 ms " +
                 $"(dispatcher jobs alone: max {jobsMax:F0} ms; slowest {SlowestFrames(pumpsFrom, pumpsTo, window)}); " +
                 $"live redraw: median {redraw.MedianMs:F1} ms, max {redraw.MaxMs:F1} ms over {redraw.Count} " +
                 $"for {redraw.Points} buffered points"),
             shot, window);
    }
}
