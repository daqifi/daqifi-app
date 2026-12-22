using System.Diagnostics;
using Avalonia.Controls;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using ChannelType = Daqifi.Core.Channel.ChannelType;

// --scripted plot-ingest: no board. A producer thread feeds 16 channels at 3518 Hz straight
// into the live plot's logger while the UI thread pumps, then holds the plot lock for 2 s on
// purpose. It measures how long the producer — standing in for the device transport thread —
// was blocked. Before #595 that was the whole 2 s: the reader waited on the redraw.

internal static partial class HeadlessBench
{
    private const string StatePlotIngest = "plot-ingest";

    /// <summary>Channels and rate <see cref="StatePlotIngest"/> feeds: the bench Nq1's 16 analog
    /// inputs at the 3518 Hz cap it publishes for that channel set — the load #595 was found at.</summary>
    private const int IngestChannels = 16;
    private const int IngestRateHz = 3518;

    /// <summary>How long <see cref="StatePlotIngest"/> holds the plot lock on the UI thread.</summary>
    private static readonly TimeSpan IngestLockHold = TimeSpan.FromSeconds(2);

    /// <summary>The longest a single <c>PlotLogger.Log</c> call may take before the row fails. The
    /// device firmware drops samples once its buffer fills, so a transport thread that waits on the
    /// UI is data loss; 50 ms leaves room for a GC pause on a loaded machine.</summary>
    private const double MaxIngestBlockMs = 50;

    /// <summary>
    /// GRAPH-INGEST/limits (no board): the live plot's ingest must never wait for the UI. A producer
    /// thread stands in for the device transport thread and calls <c>PlotLogger.Log</c> for 16
    /// channels at 3518 Hz, on a schedule, as a board pushes frames. The UI thread pumps as it does in
    /// use, and then holds <c>PlotModel.SyncRoot</c> for <see cref="IngestLockHold"/> — a long redraw.
    /// The row measures the longest single <c>Log</c> call and how far the producer fell behind its
    /// schedule; on a board, that lag is what overflows the device's buffer.
    /// </summary>
    private static void RunPlotIngestRow(Window main, DaqifiViewModel shell)
    {
        shell.SelectedIndex = LiveGraphTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));

        var plotter = shell.Plotter;
        var names = Enumerable.Range(0, IngestChannels).Select(i => $"AI{i}").ToArray();
        var stop = 0;
        long produced = 0, maxLogTicks = 0, logsOver10Ms = 0, maxLagFrames = 0;
        // 0 before the deliberate hold, 1 during it, 2 after: a Log() call that starts or ends in a
        // different phase than it began in overlapped the hold.
        var holdPhase = 0;
        long maxLogTicksWhileHeld = 0;
        Exception? producerFault = null;

        var producer = new Thread(() =>
        {
            try
            {
                var clock = Stopwatch.StartNew();
                var baseTicks = DateTime.UtcNow.Ticks;
                long frame = 0;
                while (Volatile.Read(ref stop) == 0)
                {
                    var due = (long)(clock.Elapsed.TotalSeconds * IngestRateHz);
                    if (frame >= due) { Thread.Sleep(1); continue; }
                    if (due - frame > maxLagFrames) { maxLagFrames = due - frame; }
                    for (; frame < due && Volatile.Read(ref stop) == 0; frame++)
                    {
                        var ticks = baseTicks + frame * TimeSpan.TicksPerSecond / IngestRateHz;
                        for (var c = 0; c < IngestChannels; c++)
                        {
                            var sample = new DataSample
                            {
                                ChannelName = names[c],
                                DeviceName = "Scripted Nyquist",
                                DeviceSerialNo = ScriptedSerial,
                                Type = ChannelType.Analog,
                                Color = "#FF4A9EFF",
                                Value = Math.Sin((frame + c * 37) / 200.0),
                                TimestampTicks = ticks,
                            };
                            var phaseBefore = Volatile.Read(ref holdPhase);
                            var t0 = Stopwatch.GetTimestamp();
                            plotter.Log(sample);
                            var dt = Stopwatch.GetTimestamp() - t0;
                            var overlapped = phaseBefore == 1 || Volatile.Read(ref holdPhase) != phaseBefore;
                            if (overlapped) { if (dt > maxLogTicksWhileHeld) { maxLogTicksWhileHeld = dt; } }
                            else if (dt > maxLogTicks) { maxLogTicks = dt; }
                            if (dt * 1000.0 / Stopwatch.Frequency > 10) { logsOver10Ms++; }
                            produced++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                producerFault = ex;
            }
        })
        { IsBackground = true, Name = "plot-ingest producer" };

        // How many model updates (one per redraw) the UI thread managed while the producer ran: a
        // plot that stops redrawing under load would otherwise read as a fast UI.
        var updates = 0;
        EventHandler countUpdate = (_, _) => updates++;
        var statsTicks = 0;
        System.ComponentModel.PropertyChangedEventHandler countStats = (_, e) =>
        {
            if (e.PropertyName == nameof(PlotLogger.PlotStatsSummary)) { statsTicks++; }
        };
        plotter.PropertyChanged += countStats;
#pragma warning disable CS0618 // Updated is obsolete in OxyPlot 2.2 but still raised once per update.
        plotter.PlotModel.Updated += countUpdate;
#pragma warning restore CS0618

        var pumpsFrom = FrameLatenciesMs.Count;
        var wall = Stopwatch.StartNew();
        producer.Start();
        PumpFor(TimeSpan.FromSeconds(Math.Max(3, _seconds)));
        var pumpsTo = FrameLatenciesMs.Count;
        var streamSeconds = wall.Elapsed.TotalSeconds;
        plotter.PropertyChanged -= countStats;
#pragma warning disable CS0618
        plotter.PlotModel.Updated -= countUpdate;
#pragma warning restore CS0618
        var redraw = MeasureLiveRedraw(main);

        // The long UI job, on purpose: the redraw's lock, held on the UI thread.
        lock (plotter.PlotModel.SyncRoot)
        {
            Volatile.Write(ref holdPhase, 1);
            Thread.Sleep(IngestLockHold);
            Volatile.Write(ref holdPhase, 2);
        }
        PumpFor(TimeSpan.FromSeconds(1));

        Volatile.Write(ref stop, 1);
        producer.Join(TimeSpan.FromSeconds(10));
        wall.Stop();
        PumpFor(TimeSpan.FromMilliseconds(300));

        var shot = Capture(main, "t1-plot-ingest");
        var series = plotter.LoggedChannels.Count;
        var points = plotter.LoggedPoints.Values.Sum(l => l.Count);
        var (pumpMax, pumpP99, pumpsOver100, pumpCount) = FrameStats(pumpsFrom, pumpsTo);
        var jobsMax = FrameStats(pumpsFrom, pumpsTo, PumpLatenciesMs).Max;
        var maxLogMs = maxLogTicks * 1000.0 / Stopwatch.Frequency;
        var maxLogHeldMs = maxLogTicksWhileHeld * 1000.0 / Stopwatch.Frequency;
        var maxLagMs = maxLagFrames * 1000.0 / IngestRateHz;
        var expected = wall.Elapsed.TotalSeconds * IngestRateHz * IngestChannels;

        Step(1, "GRAPH-INGEST", "limits",
             producerFault is null && maxLogHeldMs < MaxIngestBlockMs && series == IngestChannels && points > 0,
             (
                 $"{produced} samples fed ({produced / expected:P1} of {IngestChannels} ch x {IngestRateHz} Hz over {wall.Elapsed.TotalSeconds:F1} s); " +
                 $"longest Log() outside the hold {maxLogMs:F1} ms, {logsOver10Ms} calls over 10 ms in all; longest Log() while the UI held the plot lock " +
                 $"for {IngestLockHold.TotalSeconds:F0} s: {maxLogHeldMs:F1} ms; producer fell up to {maxLagMs:F0} ms behind schedule; " +
                 $"{updates / streamSeconds:F1} plot updates and {statsTicks / streamSeconds:F1} stats refreshes a second while streaming; " +
                 $"UI frame while streaming: max {pumpMax:F0} ms, p99 {pumpP99:F1} ms, {pumpsOver100} of {pumpCount} over 100 ms " +
                 $"(dispatcher jobs alone: max {jobsMax:F0} ms; slowest {SlowestFrames(pumpsFrom, pumpsTo, streamSeconds)}); " +
                 $"live redraw: median {redraw.MedianMs:F1} ms, max {redraw.MaxMs:F1} ms for {redraw.Points} buffered points; " +
                 $"plot shows {series} series, {points} points" +
                 (producerFault is null ? "" : $"; producer threw {producerFault.GetType().Name}: {producerFault.Message}")),
             shot, wall.Elapsed.TotalSeconds);
    }
}
