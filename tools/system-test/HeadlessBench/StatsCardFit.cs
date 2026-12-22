using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using EFCore.BulkExtensions;

// The Logged Data VISIBLE RANGE card (issue #1148), kept out of Program.cs like LegendChipTrim.cs.
// It runs in the legend-chip-trim state, which seeds this second, 16-channel session for it.
//
// Before #1148 was fixed, a short plot area gave the statistics a 40 px or 20 px box. Neither is a
// whole number of rows, so the last row showed cut through its text, and the scroll bar hid until
// the pointer was on the card. At 1920x1080 and 150 % (a 1280x690 window) that was the first view.
// The row height came from the fonts, so it differed by platform (13 px in this headless rig, more on
// Windows); it is now a fixed 18 px, and each box is a whole number of rows on every platform.

internal static partial class HeadlessBench
{
    private const int StatsFitSessionId = 2;
    private const int StatsFitChannels = 16;

    /// <summary>Window sizes to check: the macOS first-run window on a laptop (1280x800 capped
    /// at 80 % of the work area is 1210x737, #1213), the common laptop sizes at their scaling (1920x1080 at 150 % is
    /// 1280x690 after the taskbar, 1366x768 at 100 % is 1366x728), two more small ones, the 1280x800
    /// default, the rig's 1440x900, and MainWindow's 720x480 minimum.</summary>
    private static readonly (int Width, int Height)[] StatsFitSizes =
        [(1210, 737), (1280, 690), (1366, 728), (1280, 720), (1024, 640), (1280, 800), (1440, 900), (720, 480)];

    private static long SeedStatsCardFit(LoggingContext db, DateTime start)
    {
        db.Sessions.Add(NewSession(StatsFitSessionId, start.AddMinutes(5), "Sixteen channels", LegendSeedSamples * StatsFitChannels));
        db.SessionDeviceMetadata.Add(NewMetadata(StatsFitSessionId));
        db.SaveChanges();
        db.BulkInsert(Enumerable.Range(0, LegendSeedSamples)
            .SelectMany(i => Enumerable.Range(0, StatsFitChannels).Select(ch =>
            {
                var sample = NewSample(StatsFitSessionId, start.AddMinutes(5).AddSeconds(i), ch + i * 0.01);
                return new DataSample
                {
                    LoggingSessionID = sample.LoggingSessionID,
                    DeviceName = sample.DeviceName,
                    DeviceSerialNo = sample.DeviceSerialNo,
                    ChannelName = $"AI{ch}",
                    Type = sample.Type,
                    Color = sample.Color,
                    Value = sample.Value,
                    TimestampTicks = sample.TimestampTicks,
                };
            }))
            .ToList());
        return (long)LegendSeedSamples * StatsFitChannels;
    }

    /// <summary>
    /// LOGGED-LEGEND/stats-fit: with 16 channels and the card open, at each size in
    /// <see cref="StatsFitSizes"/> no statistics row is cut by the top or bottom of its box, also at
    /// each stop of single mouse-wheel notches, those stops show all 16 rows, and when rows are out of view the scroll bar and its thumb show
    /// without a pointer on them (#1148). LOGGED-LEGEND/plot-share: at the same sizes, the main plot
    /// is the largest item in the plot area (<see cref="ReadPlotShare"/>, #1213).
    /// </summary>
    private static void RunStatsCardFitCheck(Window main, DaqifiViewModel shell)
    {
        var session = shell.LoggedData.LoggingSessions.FirstOrDefault(s => s.ID == StatsFitSessionId);
        if (session is null)
        {
            Step(1, "LOGGED-LEGEND", "stats-fit", false, "the 16-channel session did not survive startup", null);
            return;
        }

        var plotting = shell.LoggedData.DisplayLoggingSessionCommand.ExecuteAsync(session);
        // Never block: headless, Dispatcher.UIThread is this thread, and the load marshals onto it.
        PumpUntil(() => plotting.IsCompleted, TimeSpan.FromMinutes(1));
        PumpUntil(() => !shell.DbLogger.IsRefiningData, TimeSpan.FromSeconds(30));

        var pass = shell.DbLogger.LegendItems.Count == StatsFitChannels;
        var evidence = new List<string> { $"{shell.DbLogger.LegendItems.Count} channel(s)" };
        var plotPass = pass;
        var plotEvidence = new List<string>(evidence);
        string? firstShot = null;
        foreach (var (width, height) in StatsFitSizes)
        {
            main.Width = width;
            main.Height = height;
            PumpFor(TimeSpan.FromMilliseconds(400));
            // A short plot area closes the card when it opens; the check is of the card open.
            shell.DbLogger.IsStatsPanelVisible = true;
            PumpFor(TimeSpan.FromMilliseconds(400));
            var shot = Capture(main, $"t1-logged-stats-{width}x{height}");
            firstShot ??= shot;
            var (plotFits, plotText) = ReadPlotShare(main, shell);
            plotPass &= plotFits;
            plotEvidence.Add($"{width}x{height}: {plotText}");
            var scroll = main.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(s => s.Name == "StatsScroll");
            if (scroll is null || !scroll.IsEffectivelyVisible)
            {
                pass = false;
                evidence.Add($"{width}x{height}: no StatsScroll shows");
                continue;
            }
            var seen = new HashSet<string>();
            var (ok, text) = ReadStatsCard(scroll, seen);
            // Single wheel notches down over the rows, to the end: each stop must show whole rows
            // only, and together the stops must show every row, none skipped.
            if (scroll.TranslatePoint(new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height / 2), main) is { } middle)
            {
                var stops = new List<string>();
                for (var notch = 0; notch < StatsFitChannels + 4; notch++)
                {
                    var before = scroll.Offset.Y;
                    main.MouseWheel(middle, new Vector(0, -1));
                    PumpFor(TimeSpan.FromMilliseconds(150));
                    if (scroll.Offset.Y == before)
                    {
                        break;
                    }
                    var (whole, stopText) = ReadStatsCard(scroll, seen);
                    ok &= whole;
                    stops.Add(whole ? $"{scroll.Offset.Y:F0}" : $"{scroll.Offset.Y:F0} ({stopText})");
                }
                ok &= seen.Count == StatsFitChannels;
                text += $"; wheel stops at offsets [{string.Join(", ", stops)}] px, {seen.Count} of {StatsFitChannels} rows seen whole";
                scroll.Offset = default;
                // Off the card, so no tooltip shows in the next size's capture.
                main.MouseMove(default);
            }
            pass &= ok;
            evidence.Add($"{width}x{height}: {text}");
        }
        main.Width = 1440; main.Height = 900;
        Pump();

        Step(1, "LOGGED-LEGEND", "stats-fit", pass, string.Join(" | ", evidence), firstShot);
        Step(1, "LOGGED-LEGEND", "plot-share", plotPass, string.Join(" | ", plotEvidence), firstShot);
    }

    /// <summary>The main plot's least share of the plot area. 1024x640 measures 49 % (its plot area
    /// is 382 px, already in the shortest tier but one); every laptop size measures more than half.</summary>
    private const double MainPlotMinShare = 0.45;

    /// <summary>The trace height the vertical "Analog (V)" title needs (#1055: about 60 px).</summary>
    private const double MainTraceMinHeight = 65;

    /// <summary>
    /// The main plot is the largest item in the plot area (#1213): taller than the session header,
    /// the overview and the VISIBLE RANGE card, with at least <see cref="MainPlotMinShare"/> of the
    /// plot area and a trace tall enough for the axis title. Before #1213 the 1210x737 first-run
    /// window on macOS gave it a third, less trace than the overview strip had.
    /// </summary>
    private static (bool Pass, string Evidence) ReadPlotShare(Window main, DaqifiViewModel shell)
    {
        var all = main.GetVisualDescendants().OfType<Control>().ToList();
        var area = all.FirstOrDefault(c => c.Name == "PlotArea");
        var header = all.FirstOrDefault(c => c.Name == "SessionHeader");
        var card = all.FirstOrDefault(c => c.Name == "RangeCard");
        var overview = all.FirstOrDefault(c => c.Name == "OverviewPlot");
        var plot = all.OfType<OxyPlot.Avalonia.PlotView>().FirstOrDefault(p => ReferenceEquals(p.Model, shell.DbLogger.PlotModel));
        if (area is null || header is null || card is null || overview is null || plot is null)
        {
            return (false, "no PlotArea, SessionHeader, RangeCard, OverviewPlot or main plot");
        }
        static double Shown(Control c) => c.IsEffectivelyVisible ? c.Bounds.Height : 0;
        var (plotHeight, others) = (plot.Bounds.Height, new[] { Shown(header), Shown(overview), Shown(card) });
        var trace = shell.DbLogger.PlotModel.PlotArea.Height;
        var share = plotHeight / area.Bounds.Height;
        var pass = others.All(h => plotHeight > h) && share >= MainPlotMinShare && trace >= MainTraceMinHeight;
        return (pass, $"plot area {area.Bounds.Height:F0} px: main plot {plotHeight:F0} px ({share:P0}, trace {trace:F0} px), " +
                      $"header {others[0]:F0} px, overview {others[1]:F0} px, card {others[2]:F0} px");
    }

    private static (bool Pass, string Evidence) ReadStatsCard(ScrollViewer scroll, HashSet<string> seen)
    {
        // Each row is the DataTemplate's Grid; a hidden channel's row has no height.
        var rows = scroll.GetVisualDescendants().OfType<Grid>()
            .Where(g => g.DataContext is LoggedSeriesLegendItem && g.Bounds.Height > 0 && g.GetVisualParent() is ContentPresenter)
            .ToList();
        var view = scroll.Viewport.Height;
        var shown = 0;
        var cut = new List<string>();
        foreach (var row in rows)
        {
            if (row.TranslatePoint(default, scroll) is not { } at)
            {
                continue;
            }
            var (top, bottom) = (at.Y, at.Y + row.Bounds.Height);
            if ((top < -0.5 && bottom > 0.5) || (top < view - 0.5 && bottom > view + 0.5))
            {
                cut.Add($"{((LoggedSeriesLegendItem)row.DataContext!).ChannelName} {top:F1}-{bottom:F1}");
            }
            else if (top >= -0.5 && bottom <= view + 0.5)
            {
                shown++;
                seen.Add(((LoggedSeriesLegendItem)row.DataContext!).ChannelName);
            }
        }

        // The cue: the scroll bar shows its thumb without a pointer on it.
        var bar = scroll.GetVisualDescendants().OfType<ScrollBar>().FirstOrDefault(b => b.Orientation == Orientation.Vertical);
        var thumb = bar?.GetVisualDescendants().OfType<Thumb>().FirstOrDefault();
        var more = scroll.Extent.Height > view + 0.5;
        var cue = bar is { IsEffectivelyVisible: true, IsExpanded: true } && thumb is { IsEffectivelyVisible: true, Bounds.Height: > 0 };
        return (cut.Count == 0 && shown > 0 && (!more || cue),
                $"box {view:F1} px, {shown} of {rows.Count} row(s) whole, row {rows.FirstOrDefault()?.Bounds.Height:F1} px, " +
                $"cut [{string.Join(", ", cut)}], more rows={more}, scroll bar and thumb shown={cue}");
    }
}
