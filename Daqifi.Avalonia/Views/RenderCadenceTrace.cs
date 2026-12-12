using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// An opt-in, once-a-second summary of the phone live graph's redraw cadence (#1016): how many
/// render-timer ticks fired, how many the redraw budget skipped, how many redraws the view asked
/// for, how many <see cref="LivePlot"/> renders ran, and the p50/p95 of the tick spacing and of
/// <see cref="LivePlot.LastRenderMs"/>. Off unless the environment variable
/// <c>DAQIFI_RENDER_TRACE</c> is <c>1</c> (on Android: <c>adb shell setprop debug.mono.env
/// DAQIFI_RENDER_TRACE=1</c>, then restart the app). It writes to standard output, which Android
/// sends to logcat.
/// </summary>
internal sealed class RenderCadenceTrace
{
    private readonly Action<string> _write;
    private readonly List<double> _tickGapsMs = [];
    private readonly List<double> _renderMs = [];
    private long _windowStart;
    private long _lastTick;
    private int _ticks;
    private int _skipped;
    private int _requested;
    private int _rendersSeen;
    private int _renders;

    internal RenderCadenceTrace(Action<string> write) => _write = write;

    /// <summary>A trace that writes to standard output when <c>DAQIFI_RENDER_TRACE=1</c>; otherwise null.</summary>
    internal static RenderCadenceTrace? FromEnvironment() =>
        Environment.GetEnvironmentVariable("DAQIFI_RENDER_TRACE") == "1" ? new RenderCadenceTrace(Console.WriteLine) : null;

    /// <summary>
    /// Records one streaming tick. <paramref name="renderCount"/> and <paramref name="lastRenderMs"/>
    /// are the plot's, read at the start of the tick, so they cover the renders since the last tick.
    /// </summary>
    internal void Tick(long timestamp, int renderCount, double lastRenderMs)
    {
        if (_windowStart == 0) { _windowStart = timestamp; _rendersSeen = renderCount; }
        else { _tickGapsMs.Add(Stopwatch.GetElapsedTime(_lastTick, timestamp).TotalMilliseconds); }
        _lastTick = timestamp;
        _ticks++;
        if (renderCount != _rendersSeen)
        {
            _renders += renderCount - _rendersSeen;
            _rendersSeen = renderCount;
            _renderMs.Add(lastRenderMs);
        }
        if (Stopwatch.GetElapsedTime(_windowStart, timestamp).TotalSeconds >= 1) { Flush(timestamp); }
    }

    /// <summary>The redraw budget skipped this tick.</summary>
    internal void Skipped() => _skipped++;

    /// <summary>This tick asked the plot to redraw.</summary>
    internal void Requested() => _requested++;

    private void Flush(long timestamp)
    {
        var seconds = Stopwatch.GetElapsedTime(_windowStart, timestamp).TotalSeconds;
        _write(string.Create(CultureInfo.InvariantCulture,
            $"DAQIFI_RENDER_TRACE s={seconds:F2} ticks={_ticks} skipped={_skipped} requested={_requested} rendered={_renders} " +
            $"tick_p50={Percentile(_tickGapsMs, 0.5):F1} tick_p95={Percentile(_tickGapsMs, 0.95):F1} " +
            $"render_p50={Percentile(_renderMs, 0.5):F1} render_p95={Percentile(_renderMs, 0.95):F1}"));
        _windowStart = timestamp;
        _ticks = _skipped = _requested = _renders = 0;
        _tickGapsMs.Clear();
        _renderMs.Clear();
    }

    /// <summary>The nearest-rank percentile of <paramref name="values"/>; NaN when there are none.</summary>
    internal static double Percentile(List<double> values, double fraction)
    {
        if (values.Count == 0) { return double.NaN; }
        values.Sort();
        var rank = (int)Math.Ceiling(fraction * values.Count) - 1;
        return values[Math.Clamp(rank, 0, values.Count - 1)];
    }
}
