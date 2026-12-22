using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using EFCore.BulkExtensions;

// Long channel names in the Logged Data VISIBLE RANGE table (issue #1279). It runs in the
// legend-chip-trim state, which seeds this third session for it.
//
// Before #1279 was fixed, the name column had no maximum width, so one long name pushed the
// number columns out of the card, for every channel. At 720x480 the last number was out of the card
// with short names too.

internal static partial class HeadlessBench
{
    private const int StatsNameSessionId = 5;

    /// <summary>The longest device label the app lets a user type.</summary>
    private static readonly string StatsNameDevice = "Kiln room controller, north wall"[..Daqifi.Desktop.Device.FriendlyNameRule.MaxLength];

    /// <summary>A default name, the 81 characters of the issue, and 260 characters.</summary>
    private static readonly string[] StatsNames =
    [
        "AI0",
        "Exhaust gas temperature thermocouple type K cylinder 3 bank B after turbo housing",
        string.Concat(Enumerable.Repeat("Exhaust gas temperature ", 11))[..260],
    ];

    /// <summary>MainWindow's minimum, the narrowest window with the full-width legend names (the
    /// plot area is just above 800 px), the issue's 1100 px, and the rig's 1440x900.</summary>
    private static readonly (int Width, int Height)[] StatsNameSizes = [(720, 480), (884, 640), (1100, 800), (1440, 900)];

    private static long SeedStatsNameFit(LoggingContext db, DateTime start)
    {
        start = start.AddMinutes(10);
        db.Sessions.Add(NewSession(StatsNameSessionId, start, "Long channel names", LegendSeedSamples * StatsNames.Length));
        var metadata = NewMetadata(StatsNameSessionId);
        metadata.DeviceLabel = StatsNameDevice;
        db.SessionDeviceMetadata.Add(metadata);
        db.SaveChanges();
        db.BulkInsert(Enumerable.Range(0, LegendSeedSamples)
            .SelectMany(i => StatsNames.Select((name, ch) =>
            {
                var sample = NewSample(StatsNameSessionId, start.AddSeconds(i), -(ch + i * 0.01));
                return new DataSample
                {
                    LoggingSessionID = sample.LoggingSessionID,
                    DeviceName = sample.DeviceName,
                    DeviceSerialNo = sample.DeviceSerialNo,
                    ChannelName = name,
                    Type = sample.Type,
                    Color = sample.Color,
                    Value = sample.Value,
                    TimestampTicks = sample.TimestampTicks,
                };
            }))
            .ToList());
        return (long)LegendSeedSamples * StatsNames.Length;
    }

    /// <summary>
    /// LOGGED-LEGEND/stats-names: with an 81-character and a 260-character channel name, and the
    /// longest device label, the four titles and the four numbers of every row are inside the card at
    /// each size in <see cref="StatsNameSizes"/>, a long name ends in "…", and the row's tooltip
    /// starts with the full name.
    /// </summary>
    private static void RunStatsNameFitCheck(Window main, DaqifiViewModel shell)
    {
        var session = shell.LoggedData.LoggingSessions.FirstOrDefault(s => s.ID == StatsNameSessionId);
        if (session is null)
        {
            Step(1, "LOGGED-LEGEND", "stats-names", false, "the long-name session did not survive startup", null);
            return;
        }

        var plotting = shell.LoggedData.DisplayLoggingSessionCommand.ExecuteAsync(session);
        // Never block: headless, Dispatcher.UIThread is this thread, and the load marshals onto it.
        PumpUntil(() => plotting.IsCompleted, TimeSpan.FromMinutes(1));
        PumpUntil(() => !shell.DbLogger.IsRefiningData, TimeSpan.FromSeconds(30));

        var pass = true;
        var evidence = new List<string>();
        string? firstShot = null;
        foreach (var (width, height) in StatsNameSizes)
        {
            main.Width = width;
            main.Height = height;
            PumpFor(TimeSpan.FromMilliseconds(400));
            shell.DbLogger.IsStatsPanelVisible = true;
            PumpFor(TimeSpan.FromMilliseconds(400));
            // The long names are the last rows, so the capture shows them.
            main.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Name == "StatsScroll").ScrollToEnd();
            PumpFor(TimeSpan.FromMilliseconds(200));
            var shot = Capture(main, $"t1-logged-stats-names-{width}x{height}");
            firstShot ??= shot;
            var (ok, text) = ReadStatsNames(main);
            pass &= ok;
            evidence.Add($"{width}x{height}: {text}");
        }
        main.Width = 1440; main.Height = 900;
        Pump();

        Step(1, "LOGGED-LEGEND", "stats-names", pass, string.Join(" | ", evidence), firstShot);
    }

    private static (bool Pass, string Evidence) ReadStatsNames(Window main)
    {
        var card = main.GetVisualDescendants().OfType<Border>().First(b => b.Name == "RangeCard");
        var scroll = card.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "StatsScroll");
        double Right(Control c, Visual of) => c.TranslatePoint(new Point(c.Bounds.Width, 0), of)!.Value.X;

        var titles = card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("statCaption")).ToList();
        var titlesRight = titles.Max(t => Right(t, card));
        // The scroll bar is on the right of the rows, so the numbers must end before it.
        var numbers = scroll.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("statValue")).ToList();
        var numbersRight = numbers.Max(t => Right(t, scroll));
        var bar = scroll.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>()
            .FirstOrDefault(b => b.Orientation == Avalonia.Layout.Orientation.Vertical && b.IsEffectivelyVisible);
        var numbersEdge = scroll.Bounds.Width - (bar?.Bounds.Width ?? 0);

        var names = scroll.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.DataContext is LoggedSeriesLegendItem item && t.Text == item.ChannelName).ToList();
        var namesOk = names.All(t =>
            t.TextLayout.TextLines.Any(line => line.HasCollapsed) == (t.Text!.Length > 3)
            && t.GetVisualAncestors().OfType<Grid>().Select(ToolTip.GetTip).OfType<string>()
                .Any(tip => tip.StartsWith(t.Text + "\n", StringComparison.Ordinal)));

        var pass = titles.Count == 4 && numbers.Count == 4 * StatsNames.Length && names.Count == StatsNames.Length
                   && titlesRight <= card.Bounds.Width && numbersRight <= numbersEdge && namesOk;
        return (pass, $"card {card.Bounds.Width:F0} px, {titles.Count} title(s) end at {titlesRight:F0}; {numbers.Count} number(s) " +
                      $"end at {numbersRight:F0} of {numbersEdge:F0} px; names [{string.Join(", ", names.Select(t => $"{t.Text!.Length} chars {t.Bounds.Width:F0} px"))}], " +
                      $"trimmed with the full name in the tooltip={namesOk}");
    }
}
