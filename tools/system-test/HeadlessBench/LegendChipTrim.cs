using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using EFCore.BulkExtensions;

// The Logged Data legend chip (issue #824), kept out of Program.cs like SessionNameBox.cs so the
// rows other PRs edit there do not collide with this one.
//
//   * --scripted legend-chip-trim: no board. Seeds one session whose first channel has a
//     31-character name, opens it, and reads the legend chip the real pane renders for it. It also
//     seeds the sessions of LaneNames.cs, StatsCardFit.cs and StatsNameFit.cs and runs those checks last.
//
// Before #824 was fixed, the chip's name sat in a horizontal StackPanel with no width limit, so
// the name was never trimmed: the chip either grew the legend or was cut at an edge with no "…".

internal static partial class HeadlessBench
{
    private const string StateLegendChipTrim = "legend-chip-trim";

    /// <summary>31 characters, the example in issue #824: longer than a legend chip shows.</summary>
    private const string LegendLongName = "Garage door light sensor, north";

    private const int LegendSeedSamples = 20;

    private static (int Sessions, long Samples) SeedLegendChipTrim(LoggingContext db, DateTime start)
    {
        db.Sessions.Add(NewSession(1, start, "Legend trim", LegendSeedSamples * 2));
        db.SessionDeviceMetadata.Add(NewMetadata(1));
        db.SaveChanges();
        // Two channels, so the chip grid has a short name beside the long one.
        db.BulkInsert(Enumerable.Range(0, LegendSeedSamples)
            .SelectMany(i => new[]
            {
                LongNameSample(start.AddSeconds(i), i * 0.01),
                NewSample(1, start.AddSeconds(i), i * 0.02),
            })
            .ToList());
        return (3 + LaneNameSessions.Length, LegendSeedSamples * 2 + SeedStatsCardFit(db, start)
            + SeedLaneNames(db, start) + SeedStatsNameFit(db, start));
    }

    /// <summary>As <see cref="NewSample"/>, on the long-named channel (ChannelName is init-only).</summary>
    private static DataSample LongNameSample(DateTime at, double value)
    {
        var sample = NewSample(1, at, value);
        return new DataSample
        {
            LoggingSessionID = sample.LoggingSessionID,
            DeviceName = sample.DeviceName,
            DeviceSerialNo = sample.DeviceSerialNo,
            ChannelName = LegendLongName,
            Type = sample.Type,
            Color = "#FFE53935",
            Value = value,
            TimestampTicks = sample.TimestampTicks,
        };
    }

    /// <summary>
    /// LOGGED-LEGEND/trim: the legend chip of a 31-character channel name ends in "…" inside its
    /// chip, and the chip's tooltip holds the full name (#824).
    /// </summary>
    private static void RunLegendChipTrimRow(Window main, DaqifiViewModel shell)
    {
        var session = shell.LoggedData.LoggingSessions.FirstOrDefault(s => s.ID == 1);
        if (session is null)
        {
            Step(1, "LOGGED-LEGEND", "trim", false, "the seeded session did not survive startup", null);
            return;
        }

        shell.SelectedIndex = LoggedDataTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        var plotting = shell.LoggedData.DisplayLoggingSessionCommand.ExecuteAsync(session);
        // Never block: headless, Dispatcher.UIThread is this thread, and the load marshals onto it.
        PumpUntil(() => plotting.IsCompleted, TimeSpan.FromMinutes(1));
        PumpUntil(() => !shell.DbLogger.IsRefiningData, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromSeconds(1));

        // At the rig's 1440 x 900 and at MainWindow's minimum size, where the legend column has the
        // least room: before #824 that is where a long name was cut at the edge with no "…".
        var wide = ReadLegendChip(main, "t1-logged-legend-trim");
        main.Width = 720; main.Height = 480;
        PumpFor(TimeSpan.FromSeconds(1));
        var narrow = ReadLegendChip(main, "t1-logged-legend-trim-min");
        main.Width = 1440; main.Height = 900;
        Pump();

        Step(1, "LOGGED-LEGEND", "trim", wide.Pass && narrow.Pass,
             $"'{LegendLongName}' ({LegendLongName.Length} chars) at 1440x900: {wide.Evidence}; " +
             $"at 720x480: {narrow.Evidence}; {shell.DbLogger.LegendItems.Count} legend item(s)",
             wide.Shot);

        var logger = shell.DbLogger;
        var channels = logger.LegendItems.ToArray();
        if (channels.Length != 2)
        {
            Step(1, "LOGGED-LEGEND", "visibility", false, $"expected two channels, found {channels.Length}", null);
            return;
        }
        var two = logger.SaveGraphCommand.CanExecute(null);
        CheckGraphExport(logger.PlotModel, session.Name, "logged");
        channels[0].IsVisible = false;
        var one = logger.HasVisibleChannels && logger.SaveGraphCommand.CanExecute(null);
        CheckGraphExport(logger.PlotModel, session.Name, "filtered");
        channels[1].IsVisible = false;
        PumpFor(TimeSpan.FromMilliseconds(300));
        var restore = main.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Command == logger.ShowAllChannelsCommand && b.IsEffectivelyVisible);
        var hidden = logger.HasSessionData && !logger.HasVisibleChannels
                     && !logger.SaveGraphCommand.CanExecute(null) && restore != null;
        var shot = Capture(main, "t1-logged-legend-hidden");
        restore?.Command?.Execute(null);
        Pump();
        var restored = channels.All(c => c.IsVisible) && logger.SaveGraphCommand.CanExecute(null);
        channels[0].IsVisible = channels[1].IsVisible = false;
        logger.ClearPlot();
        var cleared = !logger.AllChannelsHidden && !logger.SaveGraphCommand.CanExecute(null);
        Step(1, "LOGGED-LEGEND", "visibility", two && one && hidden && restored && cleared,
             $"two visible={two}, one visible={one}, hidden with restore and no export={hidden}, " +
             $"restored={restored}, cleared={cleared}", shot);

        RunLaneNamesCheck(main, shell);
        RunStatsCardFitCheck(main, shell);
        RunStatsNameFitCheck(main, shell);
    }

    private static (bool Pass, string Evidence, string? Shot) ReadLegendChip(Window main, string shotName)
    {
        // The chip is the Button whose DataContext is the legend item; the stats table below the
        // plot shows the same name in a TextBlock of its own, which this must not pick up.
        var chip = main.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.DataContext is LoggedSeriesLegendItem item && item.ChannelName == LegendLongName);
        var name = chip?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text == LegendLongName);
        var shot = Capture(main, shotName);
        if (chip is null || name is null)
        {
            return (false, "no legend chip shows the name", shot);
        }

        // A trimmed line is a collapsed one: TextTrimming replaced its tail with the ellipsis. The
        // name must also lie inside the chip and the chip inside the window, or the name is cut
        // with no ellipsis, which is the bug.
        var trimmed = name.TextLayout.TextLines.Any(line => line.HasCollapsed);
        var nameBox = name.TranslatePoint(new Point(name.Bounds.Width, 0), chip);
        var chipBox = chip.TranslatePoint(new Point(chip.Bounds.Width, 0), main);
        var inChip = nameBox is { } n && n.X <= chip.Bounds.Width + 0.5;
        var inWindow = chipBox is { } c && c.X <= main.Bounds.Width + 0.5;
        var tip = ToolTip.GetTip(chip) as string;
        var tipHasFullName = tip?.StartsWith(LegendLongName + "\n", StringComparison.Ordinal) == true;

        return (trimmed && inChip && inWindow && tipHasFullName,
                $"trimmed={trimmed} (TextTrimming={name.TextTrimming}), name {name.Bounds.Width:F0} px, " +
                $"right edge {nameBox?.X:F0} of a {chip.Bounds.Width:F0} px chip, chip right edge " +
                $"{chipBox?.X:F0} of a {main.Bounds.Width:F0} px window, tooltip starts with the full name={tipHasFullName}",
                shot);
    }
}
