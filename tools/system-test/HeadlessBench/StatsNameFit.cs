using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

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
        SeedSamples(Enumerable.Range(0, LegendSeedSamples)
            .SelectMany(i => StatsNames
                .Select((name, ch) => NewSample(StatsNameSessionId, start.AddSeconds(i), -(ch + i * 0.01), name))));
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
            StatsNameWidthWithVolts[(width, height)] = LeastLongNameWidth(main);
            pass &= ok;
            evidence.Add($"{width}x{height}: {text}");
        }
        main.Width = 1440; main.Height = 900;
        Pump();

        Step(1, "LOGGED-LEGEND", "stats-names", pass, string.Join(" | ", evidence), firstShot);
    }

    private const int StatsCountsSessionId = 6;

    /// <summary>
    /// The width of the narrowest long name at each size with volts, from
    /// <see cref="RunStatsNameFitCheck"/>. It depends on the fonts of the machine, so it is measured.
    /// </summary>
    private static readonly Dictionary<(int Width, int Height), double> StatsNameWidthWithVolts = [];

    /// <summary>The least space between two numbers. Less reads as one number.</summary>
    private const double StatsNumberSpace = 6;

    private static long SeedStatsCounts(LoggingContext db, DateTime start)
    {
        start = start.AddMinutes(15);
        var session = NewSession(StatsCountsSessionId, start, "Raw counts", LegendSeedSamples * StatsNames.Length);
        session.AnalogValuesAreRawCounts = true;
        db.Sessions.Add(session);
        db.SessionDeviceMetadata.Add(NewMetadata(StatsCountsSessionId));
        db.SaveChanges();
        SeedSamples(Enumerable.Range(0, LegendSeedSamples)
            .SelectMany(i => StatsNames.Select(name => NewSample(StatsCountsSessionId, start.AddSeconds(i), i == 0 ? -4095 : -2487, name))));
        return (long)LegendSeedSamples * StatsNames.Length;
    }

    /// <summary>
    /// LOGGED-LEGEND/stats-counts: for a session of ADC counts, the four numbers of each row have a space
    /// between them at each size in <see cref="StatsNameSizes"/>, the row says "counts", and a long name
    /// keeps the width that it has with volts (#1437).
    /// </summary>
    private static void RunStatsCountsCheck(Window main, DaqifiViewModel shell)
    {
        var session = shell.LoggedData.LoggingSessions.FirstOrDefault(s => s.ID == StatsCountsSessionId);
        if (session is null)
        {
            Step(1, "LOGGED-LEGEND", "stats-counts", false, "the session of counts did not survive startup", null);
            return;
        }

        // The app draws the numbers in Menlo, Consolas or this font of its own, each about 0.6 em wide.
        // This harness has none of them, and its default font is narrower.
        main.Resources["MonoFontFamily"] = new FontFamily("avares://Daqifi.Avalonia/Assets/Fonts#DejaVu Sans Mono");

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
            var shot = Capture(main, $"t1-logged-stats-counts-{width}x{height}");
            firstShot ??= shot;
            var scroll = main.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Name == "StatsScroll");
            var rows = scroll.GetVisualDescendants().OfType<Grid>().Where(g => g.DataContext is LoggedSeriesLegendItem && g.ColumnDefinitions.Count == 5 && g.IsVisible).ToList();
            var numbers = rows.Select(r => r.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("statValue")).ToList()).ToList();
            // The numbers end at the right of their columns, so the space is before each of them.
            var space = numbers.Min(row => row.Skip(1).Min(t => t.Bounds.Width - t.TextLayout.WidthIncludingTrailingWhitespace));
            var leastName = LeastLongNameWidth(main);
            var leastNameWithVolts = StatsNameWidthWithVolts.GetValueOrDefault((width, height), double.NaN);
            // A text that is cut has no room for its last letters.
            var units = rows.Count(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.IsEffectivelyVisible && t.Text?.Contains("counts", StringComparison.Ordinal) == true
                && t.TextLayout.WidthIncludingTrailingWhitespace <= t.Bounds.Width + 0.5));
            pass &= rows.Count == StatsNames.Length && numbers.All(row => row.Count == 4) && space >= StatsNumberSpace && leastName >= leastNameWithVolts - 1 && units == rows.Count;
            evidence.Add($"{width}x{height}: [{string.Join(" | ", numbers[0].Select(t => t.Text))}], least space {space:F0} px, {units} of {rows.Count} rows say counts, a long name has {leastName:F0} px, with volts {leastNameWithVolts:F0} px");
        }
        main.Resources.Remove("MonoFontFamily");
        main.Width = 1440; main.Height = 900;
        Pump();

        Step(1, "LOGGED-LEGEND", "stats-counts", pass, string.Join(" || ", evidence), firstShot);
    }

    private static double LeastLongNameWidth(Window main) =>
        main.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Name == "StatsScroll")
            .GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.DataContext is LoggedSeriesLegendItem item && t.Text == item.ChannelName && t.Text.Length > 3)
            .Min(t => t.Bounds.Width);

    private static (bool Pass, string Evidence) ReadStatsNames(Window main)
    {
        var card = main.GetVisualDescendants().OfType<Border>().First(b => b.Name == "RangeCard");
        var scroll = card.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "StatsScroll");
        double Right(Control c, Visual of) => c.TranslatePoint(new Point(c.Bounds.Width, 0), of)!.Value.X;

        var titles = card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("statCaption")).ToList();
        var titlesRight = titles.Max(t => Right(t, card));
        // The scroll bar is on the right of the rows, so the numbers must end before it.
        var numbers = scroll.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("statValue") && t.IsEffectivelyVisible).ToList();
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
