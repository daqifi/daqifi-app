using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the virtual list of Logged Data shows the correct rows (#1409) ----
    //
    // Only the rows near the screen exist, and a row that leaves the screen is used again for another
    // session. This check opens the real list with 100 sessions of different heights, at text size 1.0
    // and 1.3, in portrait and in landscape. After each step the rows on the screen must be the sessions
    // of the list, in its order, with no space between them and with their own name and chips:
    //
    //   go to another tab in the middle of the list and come back, delete in the middle and at the end,
    //   a new recording at the top, the end of a recording, a new name, and Delete all.
    //
    // It saves no screen.
    private const int ListedSessions = 100;

    private static void CheckLoggedDataListRows()
    {
        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                FontScale.ApplyToApplication(scale);
                foreach (var (width, height) in new[] { (384, 800), (820, 360) })
                {
                    var problems = new List<string>();
                    var rows = CheckLoggedDataListRows(width, height, problems);
                    var at = string.Create(CultureInfo.InvariantCulture, $"logged-data-list-rows {width}x{height} font {scale:0.0}");
                    if (problems.Count > 0) { _failed = true; }
                    Console.WriteLine(problems.Count == 0
                        ? $"[OK]   {at}: {rows} rows exist for {ListedSessions} sessions, and they are correct after each step"
                        : $"[FAIL] {at}: {string.Join("; ", problems.Distinct())}");
                }
            }
        }
        finally
        {
            FontScale.ApplyToApplication(1.0);
        }
    }

    private static int CheckLoggedDataListRows(int width, int height, List<string> problems)
    {
        var stored = Enumerable.Range(1, ListedSessions).Select(StoredSession).ToList();
        stored[^1].IsRecording = true;
        stored[^1].Duration = null;
        stored[^1].SampleCount = null;

        // The list gets new objects at each read, as it does from the database.
        var vm = ListOf(() => stored.Select(CopyOf).ToList());
        var view = new LoggedSessionsMobileView { DataContext = vm };
        var tab = new ContentControl { Content = view };
        var window = new Window { Content = tab };
        try
        {
            Resize(window, width, height);
            WaitForTheList(vm);
            var list = view.FindControl<ScrollViewer>("SessionList")!;

            void Read() { vm.ReloadCommand.Execute(null); WaitForTheList(vm); }
            void Check(string step)
            {
                Pump();
                if (RowProblem(view, vm) is { } problem) { problems.Add($"after {step}: {problem}"); }
            }

            Check("the first visit");
            var top = VisibleRows(view).First();
            if (!HasText(top.Row, "RECORDING") || HasText(top.Row, "DURATION") || HasText(top.Row, "SAMPLES"))
            {
                problems.Add("the session that records now does not say RECORDING, or it has a duration or a count");
            }
            var exist = SessionRows(view).Count();

            // A new recording at the top, after the one that records now ended.
            stored[^1] = StoredSession(ListedSessions);
            Read();
            Check("the end of the recording");
            top = VisibleRows(view).First();
            if (HasText(top.Row, "RECORDING") || !HasText(top.Row, "DURATION") || !HasText(top.Row, "SAMPLES"))
            {
                problems.Add("the session that ended still says RECORDING, or it has no duration or count");
            }
            stored.Add(StoredSession(ListedSessions + 1));
            Read();
            Check("a new recording");
            if (VisibleRows(view).First().Session.ID != ListedSessions + 1) { problems.Add("a new recording is not at the top"); }

            // Slowly down to the middle, so that rows are used again.
            for (var offset = 0.0; offset < 0.5 * list.Extent.Height; offset += 0.7 * list.Viewport.Height)
            {
                list.Offset = new Vector(0, offset);
                Check("a scroll");
            }

            // To another tab and back. The shell reads the list again at each visit.
            var before = VisibleRows(view).First();
            var place = before.Top;
            tab.Content = new Border();
            Pump();
            Read();
            tab.Content = view;
            Read();
            Check("a return to the tab");
            var after = VisibleRows(view).First();
            if (after.Session.ID != before.Session.ID || Math.Abs(after.Top - place) > 1)
            {
                problems.Add(string.Create(CultureInfo.InvariantCulture,
                    $"a return to the tab moves the list from session {before.Session.ID} at {place:0} to session {after.Session.ID} at {after.Top:0}"));
            }

            // A recording that ends while the user looks at the middle of the list.
            stored.Add(StoredSession(ListedSessions + 2));
            Read();
            Check("a new recording above the screen");

            var middle = VisibleRows(view).Skip(1).First().Session;
            stored.Single(s => s.ID == middle.ID).Name = "A new name";
            Read();
            Check("a new name");
            if (VisibleRows(view).All(r => !HasText(r.Row, "A new name"))) { problems.Add("a new name does not show"); }

            stored.RemoveAll(s => s.ID == middle.ID);
            vm.Sessions.Remove(vm.Sessions.Single(s => s.ID == middle.ID));
            Check("a delete in the middle");

            for (var i = 0; i < 4; i++) { list.Offset = new Vector(0, list.Extent.Height); Pump(); }
            Check("a scroll to the end");
            if (VisibleRows(view).Last().Session.ID != 1) { problems.Add("the last session does not show at the end of the list"); }
            stored.RemoveAll(s => s.ID == 1);
            vm.Sessions.Remove(vm.Sessions.Single(s => s.ID == 1));
            Check("a delete at the end");
            if (VisibleRows(view).Last().Session.ID != 2) { problems.Add("the last session does not show after a delete at the end"); }

            stored.Clear();
            Read();
            Pump();
            if (SessionRows(view).Any(r => r.Row.IsEffectivelyVisible)) { problems.Add("a row shows after Delete all"); }
            if (!HasText(view, vm.NoSessionsTitle)) { problems.Add("the empty list does not say so"); }
            stored.Add(StoredSession(0));
            Read();
            Check("a recording after Delete all");

            if (exist > 40) { problems.Add($"{exist} rows exist for {ListedSessions} sessions"); }
            return exist;
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>A list that reads these sessions. The constructor is internal, and only the unit tests see internals.</summary>
    private static LoggedSessionsMobileViewModel ListOf(Func<IReadOnlyList<LoggingSession>> read)
    {
        Func<Action, Task> onUi = action => Dispatcher.UIThread.InvokeAsync(action).GetTask();
        return (LoggedSessionsMobileViewModel)typeof(LoggedSessionsMobileViewModel)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
            .Invoke([read, onUi, null, null]);
    }

    /// <summary>The first difference between the rows on the screen and the sessions, or null.</summary>
    private static string? RowProblem(LoggedSessionsMobileView view, LoggedSessionsMobileViewModel vm)
    {
        var rows = VisibleRows(view).ToList();
        if (rows.Count == 0) { return "no row is on the screen"; }
        var first = vm.Sessions.IndexOf(rows[0].Session);
        for (var i = 0; i < rows.Count; i++)
        {
            var (session, row, top) = rows[i];
            if (first + i >= vm.Sessions.Count || !ReferenceEquals(vm.Sessions[first + i], session)) { return $"session {session.ID} is not in its place"; }
            string?[] chips =
            [
                session.Name, session.SessionStartDisplay,
                session.HasDurationDisplay ? session.DurationDisplay : null,
                session.HasSampleCountDisplay ? session.SampleCountDisplay : null,
                session.HasFrequencyDisplay ? session.FrequencyDisplay : null,
            ];
            if (chips.FirstOrDefault(text => text is not null && !HasText(row, text)) is { } missing) { return $"session {session.ID} does not show '{missing}'"; }
            if (HasText(row, "INCOMPLETE IMPORT") != session.IsIncompleteImport) { return $"session {session.ID} is wrong about INCOMPLETE IMPORT"; }
            if (HasText(row, "PARTIAL IMPORT") != session.IsPartialImport) { return $"session {session.ID} is wrong about PARTIAL IMPORT"; }
            if (HasText(row, "GAPS") != session.HasGaps) { return $"session {session.ID} is wrong about GAPS"; }
            // The tooltip of a chip does not show on a phone, so a screen reader gets the details from the row.
            if (row.GetVisualDescendants().OfType<Button>().All(b => AutomationProperties.GetName(b) != session.AccessibilitySummary))
            {
                return $"session {session.ID} does not tell a screen reader what its chips say";
            }
            if (HasText(row, "RECORDING") != session.IsRecording) { return $"session {session.ID} is wrong about RECORDING"; }
            if (i > 0 && Math.Abs(top - (rows[i - 1].Top + rows[i - 1].Row.Bounds.Height)) > 1.5) // the layout rounds to pixels
            {
                return string.Create(CultureInfo.InvariantCulture,
                    $"session {session.ID} starts at {top:0.0}, but the row above it ends at {rows[i - 1].Top + rows[i - 1].Row.Bounds.Height:0.0}");
            }
        }

        // The rows fill the screen: a virtual list that lost its place shows an empty area.
        var list = view.FindControl<ScrollViewer>("SessionList")!;
        var end = rows[^1].Top + rows[^1].Row.Bounds.Height;
        return end < list.Bounds.Height - 1 && first + rows.Count < vm.Sessions.Count
            ? string.Create(CultureInfo.InvariantCulture, $"the rows end at {end:0} of {list.Bounds.Height:0}")
            : null;
    }

    private static bool HasText(Visual root, string text) =>
        root.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text);

    private static IEnumerable<(LoggingSession Session, Control Row, double Top)> SessionRows(LoggedSessionsMobileView view)
    {
        var list = view.FindControl<ScrollViewer>("SessionList")!;
        return (view.FindControl<ItemsControl>("SessionRows")!.GetRealizedContainers())
            .Where(row => row.DataContext is LoggingSession)
            .Select(row => ((LoggingSession)row.DataContext!, row, row.TranslatePoint(default, list)?.Y ?? double.NaN))
            .OrderBy(row => row.Item3);
    }

    private static IEnumerable<(LoggingSession Session, Control Row, double Top)> VisibleRows(LoggedSessionsMobileView view)
    {
        var height = view.FindControl<ScrollViewer>("SessionList")!.Bounds.Height;
        return SessionRows(view).Where(r => r.Row.IsEffectivelyVisible && r.Top + r.Row.Bounds.Height > 0 && r.Top < height);
    }

    private static void WaitForTheList(LoggedSessionsMobileViewModel vm)
    {
        var end = DateTime.UtcNow.AddSeconds(10);
        do
        {
            Pump();
            if (vm is { Loaded: true, IsBusy: false }) { Pump(); return; }
            Thread.Sleep(5);
        }
        while (DateTime.UtcNow < end);
        throw new TimeoutException("The list of sessions did not load in 10 s.");
    }

    /// <summary>Rows of different heights: some sessions have two devices, a long name or one chip more.</summary>
    private static LoggingSession StoredSession(int id) => new(id, id % 5 == 0 ? $"Session {id} with a long name for the row of a phone" : $"Session {id}")
    {
        RecordingId = new Guid(id, 0, 0, new byte[8]),
        SessionStart = new DateTime(2026, 12, 1, 9, 0, 0).AddHours(id),
        SampleCount = 1_000 + 100 * id,
        Duration = TimeSpan.FromSeconds(10 + id),
        Status = id % 7 == 0 ? SessionStatus.ImportFailed : SessionStatus.Complete,
        PartialSourceLogPath = id % 5 == 1 ? "log.csv" : null,
        GapCount = id % 4 == 0 ? id : null,
        MissingSeconds = id % 4 == 0 ? 0.1 * id : null,
        DeviceMetadata = Enumerable.Range(1, id % 3 == 0 ? 2 : 1).Select(device => new SessionDeviceMetadata
        {
            LoggingSessionID = id,
            DeviceSerialNo = $"SERIAL-{device}",
            DeviceName = "Nq1",
            DeviceLabel = $"Nyquist {device}",
            SamplingFrequencyHz = 100 * device,
        }).ToList(),
    };

    private static LoggingSession CopyOf(LoggingSession session) => new(session.ID, session.Name)
    {
        RecordingId = session.RecordingId,
        SessionStart = session.SessionStart,
        SampleCount = session.SampleCount,
        Duration = session.Duration,
        Status = session.Status,
        PartialSourceLogPath = session.PartialSourceLogPath,
        GapCount = session.GapCount,
        MissingSeconds = session.MissingSeconds,
        IsRecording = session.IsRecording,
        DeviceMetadata = session.DeviceMetadata.ToList(),
    };
}
