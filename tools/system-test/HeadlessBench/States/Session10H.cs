using System.Diagnostics;
using Avalonia.Controls;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using OxyPlot;
using OxyPlot.Axes;

// --scripted session-10h: the plot of a session of ten hours.

internal static partial class HeadlessBench
{
    /// <summary>Sample rate and span of the <c>session-10h</c> session. 3 Hz over ten
    /// hours is 108 000 rows, deliberately past SessionDataRepository.INITIAL_LOAD_POINTS
    /// (100 000), so the load runs its Phase 2 full-range pass instead of stopping at the fast
    /// first batch. A denser rate would only make the seed slower without reaching new code.
    /// </summary>
    private const int TenHourRateHz = 3;
    private const int TenHourSeconds = 10 * 60 * 60;
    private const int TenHourSampleCount = TenHourRateHz * TenHourSeconds;

    private static (int Sessions, long Samples) SeedSession10H(LoggingContext db, DateTime start)
    {
        db.Sessions.Add(NewSession(1, start, "Ten-hour session", TenHourSampleCount));
        db.SessionDeviceMetadata.Add(NewMetadata(1, TenHourRateHz));
        db.SaveChanges();
        SeedSamples(Enumerable.Range(0, TenHourSampleCount)
            .Select(i => NewSample(1, start.AddSeconds(i / (double)TenHourRateHz),
                                   Math.Sin(i / 500.0))));
        return (1, TenHourSampleCount);
    }

    /// <summary>
    /// LOGGED-PLOT at the matrix's stated limit: a ten-hour session. Driven through
    /// <c>DisplayLoggingSessionCommand</c> — the command each session row's PLOT button binds —
    /// and asserted on the plot the pane actually shows.
    /// </summary>
    private static void RunSessionPlotRow(Window main, DaqifiViewModel shell)
    {
        var session = shell.LoggedData.LoggingSessions.FirstOrDefault();
        if (session is null)
        {
            Step(1, "LOGGED-PLOT", "limits", false, "the seeded session did not survive startup", null);
            return;
        }

        // Show the Logged Data pane first. MainWindow's nav TabControl binds SelectedIndex, and
        // Avalonia only realises the selected tab's content, so until this runs the pane's PlotView
        // does not exist — and an OxyPlot model with no view attached never gets an actual axis
        // range, which is what every viewport-driven redraw below is computed from.
        shell.SelectedIndex = LoggedDataTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        // Issue #616: with sessions in the list but none open, the plot view is hidden and the
        // empty state shows; it must come back once the session loads. Read both sides, because a
        // dead IsVisible binding leaves the view at its default, visible, and "shown after" alone
        // would pass on it.
        var plotShownBefore = PlotShown(main, shell.DbLogger.PlotModel);

        var sw = Stopwatch.StartNew();
        var plotting = shell.LoggedData.DisplayLoggingSessionCommand.ExecuteAsync(session);
        // Never block: headless, Dispatcher.UIThread is this thread, and the load marshals onto it.
        PumpUntil(() => plotting.IsCompleted, TimeSpan.FromMinutes(2));
        PumpUntil(() => !shell.DbLogger.IsRefiningData, TimeSpan.FromSeconds(30));
        sw.Stop();
        // The pane re-downsamples for the visible window on a 60 fps throttle and again 200 ms
        // after the last viewport change (DatabaseLogger's throttle and settle timers), both on
        // dispatcher timers. Pump past both, or this row reads the plot mid-redraw.
        PumpFor(TimeSpan.FromSeconds(2));

        var db = shell.DbLogger;
        // Read what the plot DRAWS, which is the series' ItemsSource, not Points: SetupUiCollections
        // hands each LineSeries a min/max-downsampled list rather than filling Points, so a check
        // on Points reads zero against a plot that is drawing perfectly well.
        var drawn = Drawn(db.PlotModel).ToList();
        var minimap = Drawn(db.MinimapPlotModel).Count();
        // X is milliseconds since the session's first sample (SessionDataRepository builds every
        // DataPoint as (ticks - firstTicks) / 10000.0), so the last point of a ten-hour session
        // sits at ~3.6e7. Asserting the SPAN rather than the point count is what makes this a
        // ten-hour check: a load that stopped at the fast first batch would draw plenty of points
        // and cover only the first minutes of the session.
        var spanHours = drawn.Select(p => p.X).DefaultIfEmpty(0).Max() / 3_600_000.0;
        var expectedHours = TenHourSeconds / 3600.0;
        // Issue #585: the labels the time axis draws. A ten-hour session read 0, 2e+06 ... 3.6e+07
        // under "Time (ms)"; any label with an exponent fails the row.
        var timeLabels = TimeLabels(db.PlotModel);
        var scientific = timeLabels.Any(l => l.Contains('e', StringComparison.OrdinalIgnoreCase));
        var plotShownAfter = PlotShown(main, db.PlotModel);

        Step(1, "LOGGED-PLOT", "limits",
             db.IsSessionOpen && db.HasSessionData && drawn.Count > 0
                 && Math.Abs(spanHours - expectedHours) < 0.1
                 && db.CurrentSessionSampleCount == TenHourSampleCount
                 && timeLabels.Count > 0 && !scientific
                 && plotShownBefore == false && plotShownAfter == true,
             $"{TenHourSampleCount} samples at {TenHourRateHz} Hz loaded in {sw.Elapsed.TotalSeconds:F1} s; " +
             $"IsSessionOpen={db.IsSessionOpen} HasSessionData={db.HasSessionData}; " +
             $"plot view shown before the load={Shown(plotShownBefore)}, after={Shown(plotShownAfter)}; " +
             $"{db.PlotModel.Series.Count} series drawing {drawn.Count} downsampled point(s) " +
             $"(minimap {minimap}) spanning {spanHours:F2} h of the seeded {expectedHours:F2} h; " +
             $"time axis {AxisRange(db.PlotModel)}; " +
             $"titled '{db.PlotModel.Axes.FirstOrDefault(a => a.Position == AxisPosition.Bottom)?.ActualTitle}' " +
             $"with labels [{string.Join(", ", timeLabels)}]{(scientific ? " IN SCIENTIFIC NOTATION" : "")}; " +
             $"header reads '{db.CurrentSessionSampleCountDisplay}' ({db.CurrentSessionSampleCount}); " +
             $"{db.LegendItems.Count} legend item(s)",
             Capture(main, "t1-loggedplot-10h"), sw.Elapsed.TotalSeconds);
    }

    /// <summary>The horizontal window the plot is showing, in hours. Reported alongside the point
    /// count because the two answer different questions: a plot can hold the whole session and be
    /// SHOWING a sliver of it, and only the axis says which.</summary>
    private static string AxisRange(PlotModel model)
    {
        var axis = model.Axes.FirstOrDefault(a => a.Position == AxisPosition.Bottom);
        return axis is null
            ? "absent"
            : $"{axis.ActualMinimum / 3_600_000.0:F2}..{axis.ActualMaximum / 3_600_000.0:F2} h";
    }

    /// <summary>The tick labels the plot's time axis draws for its visible range, as the axis itself
    /// formats them — the text a user reads under the plot. Empty when the axis has not been laid out
    /// by a render yet (no tick step), which fails the row rather than throwing.</summary>
    private static List<string> TimeLabels(PlotModel model)
    {
        var axis = model.Axes.FirstOrDefault(a => a.Position == AxisPosition.Bottom);
        if (axis is null || !(axis.ActualMajorStep > 0))
        {
            return [];
        }

        axis.GetTickValues(out var majorLabelValues, out _, out _);
        return majorLabelValues
            .Where(v => v >= axis.ActualMinimum && v <= axis.ActualMaximum)
            .Select(axis.FormatValue)
            .ToList();
    }
}
