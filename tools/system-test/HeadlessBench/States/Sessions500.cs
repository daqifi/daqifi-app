using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

// --scripted sessions-500: the list of logged sessions with 500 sessions.

internal static partial class HeadlessBench
{
    /// <summary>Sessions <c>sessions-500</c> writes — the matrix's stated limit for
    /// LOGGED-LIST.</summary>
    private const int SeededSessionCount = 500;

    private static (int Sessions, long Samples) SeedSessions500(LoggingContext db, DateTime start)
    {
        for (var i = 1; i <= SeededSessionCount; i++)
        {
            db.Sessions.Add(NewSession(i, start.AddMinutes(i), $"Scripted session {i}", sampleCount: null));
            db.SessionDeviceMetadata.Add(NewMetadata(i));
        }
        db.SaveChanges();
        SeedSamples(Enumerable.Range(1, SeededSessionCount)
            .Select(i => NewSample(i, start.AddMinutes(i), i / 100.0)));
        return (SeededSessionCount, SeededSessionCount);
    }

    /// <summary>
    /// LOGGED-LIST at the matrix's stated limit: 500 persisted sessions. The load itself happens
    /// during boot — nothing the rig can click reloads the desktop list — so what this drives is
    /// the navigation that puts those sessions in front of a user, and what it asserts is the
    /// pane's own ListBox as well as the collection behind it.
    /// </summary>
    private static void RunSessionListRow(Window main, DaqifiViewModel shell)
    {
        // Show the Logged Data pane. Without this the row would assert against the view model while
        // the window still shows the Live Graph tab, and the TabControl would never have built the
        // pane at all — so a broken ItemsSource binding or a row template that throws on 500 items
        // would leave every count correct and the check green. Same trap LOGGED-PLOT hits, and it
        // applies here for the same reason.
        shell.SelectedIndex = LoggedDataTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        var shot = Capture(main, "t1-loggedlist-500");
        PumpFor(TimeSpan.FromMilliseconds(500));

        // shell.LoggingSessions is LoggingManager's own list, not a copy of it.
        var listed = shell.LoggingSessions;
        var backfilled = listed.Count(s => s.SampleCount == 1);
        var withFrequency = listed.Count(s => s.HasFrequencyDisplay);
        // Exact names, not a prefix count: "Scripted session 7" repeated 500 times would satisfy a
        // prefix test, and a rename or a truncation past the prefix is exactly the kind of damage
        // this row exists to notice.
        var expectedNames = Enumerable.Range(1, SeededSessionCount).Select(i => $"Scripted session {i}");
        var namesIntact = listed.Select(s => s.Name).ToHashSet(StringComparer.Ordinal)
                                .SetEquals(expectedNames);

        // The pane's own list control (LoggedDataPanePrototype.axaml, x:Name="SessionList"), which
        // is where the binding either resolved or did not. ItemCount is what the ListBox took from
        // the binding; the realised container count is smaller because the list virtualises, so it
        // is asserted as "some rows were built", not as 500.
        var listBox = main.GetVisualDescendants().OfType<ListBox>()
            .FirstOrDefault(l => l.Name == "SessionList");
        var boundToPane = listBox?.ItemCount ?? -1;
        var realised = listBox?.ItemsPanelRoot?.Children.Count ?? -1;
        // Newest first (#1225): session N starts N minutes after the seed start, so the last one
        // seeded is the top row and the first one seeded the bottom row.
        var rows = listBox?.Items.OfType<LoggingSession>().ToList() ?? [];
        var newestFirst = rows.Count > 0 && rows[0].ID == SeededSessionCount && rows[^1].ID == 1;

        Step(1, "LOGGED-LIST", "limits",
             listed.Count == SeededSessionCount && shell.HasLoggingSessions
                 && backfilled == SeededSessionCount && namesIntact
                 && withFrequency == SeededSessionCount
                 && boundToPane == SeededSessionCount && realised > 0 && newestFirst,
             $"{listed.Count} of {SeededSessionCount} seeded sessions reached the bound list in " +
             $"{_boot.TotalSeconds:F1} s of app boot; HasLoggingSessions={shell.HasLoggingSessions}; " +
             $"names intact={namesIntact}; {backfilled} had their NULL SampleCount backfilled to 1; " +
             $"{withFrequency} show a frequency from session metadata; the pane's SessionList holds " +
             $"{boundToPane} item(s) with {realised} row container(s) realised (it virtualises); " +
             $"top row '{rows.FirstOrDefault()?.Name}', bottom row '{rows.LastOrDefault()?.Name}' (newest first={newestFirst}); " +
             $"EXPORT ALL enabled={shell.ExportAllLoggingSessionCommand.CanExecute(null)}",
             shot, _boot.TotalSeconds);
    }
}
