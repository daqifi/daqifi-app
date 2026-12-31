using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Globalization;
using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;

// The Logged Data session list's keys and search box.
//
//   * --scripted session-list-keys: no board. Seeds four named sessions on fixed dates and boots the
//     app in the de-DE culture. Types in the list's search box and presses real keys on the headless
//     window, so the real ListBox, TextBox and the pane's own key handlers run.
//
// Before, the list had no search, the arrow keys highlighted a row that no key could open, there
// was no Delete or F2 key, and every date was written "M/d/yyyy h:mm tt" whatever the locale.

internal static partial class HeadlessBench
{
    /// <summary>The names <c>session-list-keys</c> seeds, for session IDs 1 to 4, one day
    /// apart from <see cref="KeysSeedStart"/>.</summary>
    private static readonly string[] KeysSeedNames = ["Pump test", "Kiln ramp", "Tank 4 overnight", "Oven soak"];

    /// <summary>Fixed, so the date the row searches for is known: session N starts N days later.</summary>
    private static readonly DateTime KeysSeedStart = new(2026, 3, 14, 9, 5, 0, DateTimeKind.Local);

    /// <summary>The culture the state boots in: one whose dates the old fixed "M/d/yyyy h:mm tt" got
    /// wrong in every part (day first, dots, 24-hour time).</summary>
    private static readonly CultureInfo KeysCulture = CultureInfo.GetCultureInfo("de-DE");

    private const int KeysSeedSamples = 20;

    private static readonly TimeSpan KeysStepTimeout = TimeSpan.FromSeconds(30);

    private static (int Sessions, long Samples) SeedSessionListKeys(LoggingContext db, DateTime _)
    {
        // Before the app boots, on the thread that will run it, so every binding formats in it.
        CultureInfo.DefaultThreadCurrentCulture = KeysCulture;
        CultureInfo.CurrentCulture = KeysCulture;

        return SeedNamedSessions(db, KeysSeedNames, 1, KeysSeedSamples, KeysSeedStart.AddDays);
    }

    /// <summary>
    /// LOGGED-KEYS: the session list's search box and keys. The checks:
    /// <list type="bullet">
    /// <item><c>search</c> — typing filters the list by name and by the date the row shows, ignoring
    /// case; text that matches nothing says so; Escape and the × each empty the box and give the
    /// list back its live collection; the × and the message show only when they apply.</item>
    /// <item><c>enter</c> — Down from the search box moves into the list; the arrow keys move the
    /// highlight and open nothing; Enter opens the highlighted session on the plot, and a second Enter
    /// while it loads starts no second load; Enter on a row's focused cog button stays the cog's.</item>
    /// <item><c>row-buttons</c> — Tab, Shift+Tab, the arrows and Escape move between a row and its buttons, and a
    /// comparison can be started and ended by keys without losing the focus.</item>
    /// <item><c>delete</c> — Delete asks before it deletes (cancel keeps the session in the list and
    /// the database); Backspace, the Mac "delete" key, asks too, and accepting deletes only that
    /// session.</item>
    /// <item><c>f2</c> — F2 opens the highlighted session's settings with the whole name selected in
    /// the focused NAME box, so the name typed next replaces it; with a search on, the renamed
    /// session stays listed while the drawer is open and leaves when it closes if it no longer
    /// matches.</item>
    /// <item><c>dates</c> — in de-DE, the rows, the open session's header and the drawer show the
    /// date and time as de-DE writes them.</item>
    /// <item><c>drawer</c> — Tab and Shift+Tab stay in the drawer and Escape returns to the row.</item>
    /// <item><c>focus-ring</c> — after mouse clicks the row gets the focus back without the focus
    /// rectangle; after keys it gets the rectangle too.</item>
    /// <item><c>ui-thread</c> — calls of a worker thread through <see cref="UiThread.App"/>, and the
    /// lists that a session load and the debug data change, all run on the UI thread.</item>
    /// <item><c>layout</c> — long names and the voltage axis remain legible at small sizes.</item>
    /// </list>
    /// </summary>
    private static void RunSessionListKeysRow(Window main, DaqifiViewModel shell)
    {
        shell.SelectedIndex = LoggedDataTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));

        var seeded = Enumerable.Range(1, KeysSeedNames.Length)
            .Select(id => shell.LoggedData.LoggingSessions.FirstOrDefault(s => s.ID == id && s.Name == KeysSeedNames[id - 1]))
            .ToArray();
        var list = SessionList(main);
        var search = main.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "SessionSearchBox");
        if (seeded.Any(s => s is null) || list is null || search is null)
        {
            var lost = $"setup: the four seeded sessions did not all reach the list ({ListedSessions(shell)}), " +
                       $"or the pane has no SessionList ({list is not null}) or SessionSearchBox ({search is not null})";
            foreach (var check in new[] { "search", "enter", "row-buttons", "delete", "f2", "dates", "drawer", "focus-ring", "layout", "ui-thread" })
            {
                Step(1, "LOGGED-KEYS", check, false, lost, null);
            }
            return;
        }
        var (pump, kiln, tank, oven) = (seeded[0]!, seeded[1]!, seeded[2]!, seeded[3]!);

        RunUiThreadCheck(shell, pump);
        RunDrawerFocusCheck(main, shell, search);
        RunDialogFocusCheck(main, shell, search);
        RunSessionSearchCheck(main, shell, list, search, kiln);
        RunSessionEnterCheck(main, shell, list, search);
        RunRowButtonsCheck(main, shell, list);
        RunSessionDeleteCheck(main, shell, list, tank);
        RunSessionDrawerCheck(main, shell, list, search, pump);
        RunSessionFocusRingCheck(main, shell, list, search, pump);
        RunSessionF2Check(main, shell, list, search, pump);
        RunSessionDatesCheck(main, shell, list, oven);
        RunSessionLayoutCheck(main, shell, list, oven);
    }

    /// <summary>
    /// The unit tests have no Avalonia application, where <see cref="UiThread.App"/> runs inline. This
    /// check has one, so there each call from a worker thread must move to the UI thread.
    /// </summary>
    private static void RunUiThreadCheck(DaqifiViewModel shell, LoggingSession session)
    {
        var ranOnUi = new ConcurrentDictionary<string, bool>();
        void Record(string call) => ranOnUi.AddOrUpdate(call, _ => Dispatcher.UIThread.CheckAccess(),
                                                        (_, before) => before && Dispatcher.UIThread.CheckAccess());
        var logger = shell.DbLogger;
        var debugData = new DebugDataCollection();
        void LegendChanged(object? _, NotifyCollectionChangedEventArgs e) => Record("session load");
        logger.LegendItems.CollectionChanged += LegendChanged;
        logger.DeviceLegendGroups.CollectionChanged += LegendChanged;
        debugData.Entries.CollectionChanged += (_, _) => Record("debug data");

        var workerIsCurrent = true;
        var worker = Task.Run(() =>
        {
            workerIsCurrent = UiThread.App.IsCurrent;
            UiThread.App.Post(() => Record("Post"));
            UiThread.App.RunOrPost(() => Record("RunOrPost"));
            UiThread.App.Invoke(() => Record("Invoke"));
            UiThread.App.InvokeAsync(() => Record("InvokeAsync")).Wait();
            debugData.AddEntry(new DebugDataModel());
            logger.DisplayLoggingSession(session);
            logger.ClearPlot();
        });
        var ended = PumpUntil(() => worker.IsCompleted, KeysStepTimeout);
        Pump();
        logger.LegendItems.CollectionChanged -= LegendChanged;
        logger.DeviceLegendGroups.CollectionChanged -= LegendChanged;

        string[] expected = ["Post", "RunOrPost", "Invoke", "InvokeAsync", "debug data", "session load"];
        var ok = ended && worker.IsCompletedSuccessfully && !workerIsCurrent && UiThread.App.IsCurrent &&
                 expected.All(call => ranOnUi.TryGetValue(call, out var onUi) && onUi);
        Step(1, "LOGGED-KEYS", "ui-thread", ok,
             $"worker ended={ended} ({worker.Exception?.GetBaseException().Message ?? "no error"}), " +
             $"worker is the UI thread={workerIsCurrent}, main is the UI thread={UiThread.App.IsCurrent}; on the UI thread: " +
             string.Join(", ", expected.Select(call => $"{call}={(ranOnUi.TryGetValue(call, out var onUi) ? onUi : "did not run")}")),
             null);
    }

    private static void RunSessionSearchCheck(Window main, DaqifiViewModel shell, ListBox list, TextBox search, LoggingSession kiln)
    {
        var ok = true;
        var evidence = new List<string>();
        var clear = main.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => AutomationProperties.GetName(b) == "Clear search");
        bool ClearShown() => clear?.IsEffectivelyVisible == true;
        bool NoMatchShown(out string? text)
        {
            var block = main.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Text?.StartsWith("No sessions match", StringComparison.Ordinal) == true);
            text = block?.Text;
            return block?.IsEffectivelyVisible == true;
        }

        // The controls first, so the checks below cannot pass on a box that does nothing. The list
        // is newest first (#1225): session N starts N days after the seed start.
        var live = shell.LoggedData.VisibleLoggingSessions;
        var newestFirst = Listed(list).Select(s => s.ID).SequenceEqual([4, 3, 2, 1]);
        var allBefore = Listed(list).Count == 4 && newestFirst && ReferenceEquals(list.ItemsSource, live);
        var clearHiddenBefore = !ClearShown();
        ok &= allBefore && clearHiddenBefore && clear is not null;
        evidence.Add($"before: the list shows {Describe(list)} (newest first={newestFirst}) from the live collection={ReferenceEquals(list.ItemsSource, live)}, " +
                     $"× found={clear is not null} and hidden={clearHiddenBefore}");

        // 1. A name, typed in another case than it is stored.
        search.Focus();
        Pump();
        main.KeyTextInput("KILN");
        Pump();
        var byName = Listed(list);
        var nameOk = byName.Count == 1 && ReferenceEquals(byName[0], kiln) && ClearShown() && !NoMatchShown(out _);
        ok &= nameOk;
        evidence.Add($"typed 'KILN': {Describe(list)}, × shown={ClearShown()}, no-match message shown={NoMatchShown(out _)}");
        var shot = Capture(main, "t1-keys-search");

        // 2. Escape empties the box and gives the list back.
        PressKey(main, Key.Escape, PhysicalKey.Escape);
        var escOk = search.Text == string.Empty && shell.LoggedData.SessionSearchText == string.Empty
                    && ReferenceEquals(list.ItemsSource, live) && Listed(list).Count == 4 && !ClearShown();
        ok &= escOk;
        evidence.Add($"Escape: box '{search.Text}', {Describe(list)}, live collection={ReferenceEquals(list.ItemsSource, live)}, " +
                     $"× shown={ClearShown()}");

        // 3. The date the row shows, as de-DE writes it.
        var date = kiln.SessionStart.ToString("d", KeysCulture);
        main.KeyTextInput(date);
        Pump();
        var byDate = Listed(list);
        var dateOk = byDate.Count == 1 && ReferenceEquals(byDate[0], kiln);
        ok &= dateOk;
        evidence.Add($"typed '{date}': {Describe(list)}");

        // 4. Text that matches nothing says so.
        search.SelectAll();
        Pump();
        main.KeyTextInput("furnace");
        Pump();
        var noneShown = NoMatchShown(out var message);
        var noneOk = Listed(list).Count == 0 && noneShown && message == "No sessions match 'furnace'";
        ok &= noneOk;
        evidence.Add($"typed 'furnace': {Describe(list)}, message shown={noneShown} '{message}'");
        Capture(main, "t1-keys-nomatch");

        // 5. The × empties it too.
        clear?.Command?.Execute(clear.CommandParameter);
        Pump();
        var clearOk = search.Text == string.Empty && ReferenceEquals(list.ItemsSource, live)
                      && Listed(list).Count == 4 && !NoMatchShown(out _) && !ClearShown();
        ok &= clearOk;
        evidence.Add($"×: box '{search.Text}', {Describe(list)}, message shown={NoMatchShown(out _)}, × shown={ClearShown()}");

        Step(1, "LOGGED-KEYS", "search", ok, string.Join("; ", evidence), shot);
    }

    private static void RunSessionEnterCheck(Window main, DaqifiViewModel shell, ListBox list, TextBox search)
    {
        var evidence = new List<string>();
        var openBefore = shell.DbLogger.CurrentSession;

        // Down from the search box: into the list, on a row.
        search.Focus();
        Pump();
        PressKey(main, Key.Down, PhysicalKey.ArrowDown);
        var first = list.SelectedItem as LoggingSession;
        var inList = FocusedRow(list) is { } focusedFirst && ReferenceEquals(focusedFirst, first);
        evidence.Add($"Down in the search box: focus on row '{FocusedRow(list)?.Name}', highlighted '{first?.Name}'");

        // Arrow keys move the highlight and open nothing.
        PressKey(main, Key.Down, PhysicalKey.ArrowDown);
        PumpFor(TimeSpan.FromMilliseconds(300));
        var second = list.SelectedItem as LoggingSession;
        var moved = second is not null && !ReferenceEquals(second, first) && ReferenceEquals(FocusedRow(list), second);
        var notOpened = ReferenceEquals(shell.DbLogger.CurrentSession, openBefore) && !shell.LoggedData.IsLoggedDataBusy;
        evidence.Add($"Down: highlighted '{second?.Name}', open session still '{shell.DbLogger.CurrentSession?.Name ?? "none"}' " +
                     $"(unchanged={notOpened})");

        // Enter opens it, once. A second Enter while that load runs (#732 review) must not start a
        // second load: the busy overlay stops a second click, and a key must not get past it.
        // Counted as the load command's runs: each run gets a new ExecutionTask. IsLoggedDataBusy
        // cannot count them, as a second load sets it to the true it already is, which raises nothing.
        var display = shell.LoggedData.DisplayLoggingSessionCommand;
        // Distinct tasks, as the command can report the same task more than once.
        var runs = new HashSet<Task>();
        void CountLoads(object? _, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(display.ExecutionTask) && display.ExecutionTask is { } task) { runs.Add(task); }
        }
        display.PropertyChanged += CountLoads;
        // The load is held open until the second Enter is in (#956). Unheld, a 20-sample session
        // could finish loading between the two key presses, and the check then failed on a correct
        // app. The hold parks the load's worker thread, so the UI thread stays free to take the key.
        var hold = new LoadHold(shell.DbLogger);
        bool heldFirst, busyAtSecond;
        int heldLoads;
        try
        {
            main.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            main.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            heldFirst = PumpUntil(() => hold.Held >= 1, KeysStepTimeout);
            busyAtSecond = shell.LoggedData.IsLoggedDataBusy;
            main.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            main.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            // Time for a second load, if the key started one, to reach the hold too.
            PumpFor(TimeSpan.FromMilliseconds(300));
            heldLoads = hold.Held;
        }
        finally
        {
            hold.Release();
        }
        var opened = PumpUntil(() => ReferenceEquals(shell.DbLogger.CurrentSession, second) && !shell.LoggedData.IsLoggedDataBusy,
                               KeysStepTimeout);
        PumpFor(TimeSpan.FromMilliseconds(300));
        display.PropertyChanged -= CountLoads;
        var loads = runs.Count;
        var once = heldFirst && busyAtSecond && loads == 1 && !shell.LoggedData.IsLoggedDataBusy;
        evidence.Add($"Enter, then Enter again while the load is held (held={heldFirst}, busy at the second={busyAtSecond}, " +
                     $"loads at the hold {heldLoads}): open session '{shell.DbLogger.CurrentSession?.Name ?? "none"}' " +
                     $"(the highlighted one={opened}), loads started {loads}, busy after={shell.LoggedData.IsLoggedDataBusy}");
        var shot = Capture(main, "t1-keys-enter");

        // Enter on a row's focused action button stays that button's: the cog opens the settings of
        // its own row, and the list does not open a session over it.
        var cog = first is null ? null : list.ContainerFromItem(first)?.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => AutomationProperties.GetName(b) == "Session settings");
        cog?.Focus(NavigationMethod.Tab);
        Pump();
        PressKey(main, Key.Enter, PhysicalKey.Enter);
        PumpFor(TimeSpan.FromMilliseconds(400));
        var cogOk = cog is not null && shell.LoggedData.IsLoggingSessionSettingsOpen && ReferenceEquals(shell.LoggedData.SelectedLoggingSession, first)
                    && ReferenceEquals(shell.DbLogger.CurrentSession, second) && !shell.LoggedData.IsLoggedDataBusy;
        evidence.Add($"Enter on the cog of '{first?.Name}' (found={cog is not null}): drawer open={shell.LoggedData.IsLoggingSessionSettingsOpen} " +
                     $"on '{shell.LoggedData.SelectedLoggingSession?.Name}', open session still '{shell.DbLogger.CurrentSession?.Name ?? "none"}'");
        shell.LoggedData.CloseLoggedSessionSettingsCommand.Execute(null);
        Pump();

        Step(1, "LOGGED-KEYS", "enter", inList && moved && notOpened && opened && once && cogOk, string.Join("; ", evidence), shot);
    }

    private static void RunRowButtonsCheck(Window main, DaqifiViewModel shell, ListBox list)
    {
        var other = Listed(list).First(session => !ReferenceEquals(session, shell.DbLogger.CurrentSession));
        FocusRow(list, other);

        var ok = true;
        var evidence = new List<string>();
        void Expect(string step, string name)
        {
            var focused = main.FocusManager?.GetFocusedElement() as Control;
            var at = focused is ListBoxItem { DataContext: LoggingSession session }
                ? $"row '{session.Name}'"
                : focused is null ? "nothing" : AutomationProperties.GetName(focused) ?? focused.GetType().Name;
            ok &= at == name;
            evidence.Add(at == name ? $"{step}: {at}" : $"{step}: {at}, expected {name}");
        }

        void Press(Key key, PhysicalKey physical, string name)
        {
            PressKey(main, key, physical);
            Expect(key.ToString(), name);
        }

        var row = $"row '{other.Name}'";
        Press(Key.Tab, PhysicalKey.Tab, "Compare with the open session");
        Press(Key.Right, PhysicalKey.ArrowRight, "Session settings");
        Press(Key.Tab, PhysicalKey.Tab, "Open in spreadsheet");
        Press(Key.Right, PhysicalKey.ArrowRight, "Export session");
        Press(Key.Right, PhysicalKey.ArrowRight, "Delete session");
        Press(Key.Right, PhysicalKey.ArrowRight, "Delete session");
        Press(Key.Left, PhysicalKey.ArrowLeft, "Export session");
        Press(Key.Escape, PhysicalKey.Escape, row);
        Press(Key.Right, PhysicalKey.ArrowRight, "Compare with the open session");
        main.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
        main.KeyRelease(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
        Pump();
        Expect("Shift+Tab", row);

        // A button that is off while the other session is read would lose the focus.
        Press(Key.Tab, PhysicalKey.Tab, "Compare with the open session");
        var compare = shell.LoggedData.CompareLoggingSessionCommand;
        PressKey(main, Key.Enter, PhysicalKey.Enter);
        PumpUntil(() => !compare.IsRunning && shell.DbLogger.Comparison.IsComparing, KeysStepTimeout);
        PumpFor(TimeSpan.FromMilliseconds(100));
        ok &= shell.DbLogger.Comparison.IsComparing;
        Expect($"Enter (comparing={shell.DbLogger.Comparison.IsComparing})", "Compare with the open session");

        // The button that ends the comparison goes away with it.
        main.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => AutomationProperties.GetName(button) == "End the comparison")?.Focus(NavigationMethod.Tab);
        Pump();
        PressKey(main, Key.Enter, PhysicalKey.Enter);
        PumpFor(TimeSpan.FromMilliseconds(100));
        ok &= !shell.DbLogger.Comparison.IsComparing;
        Expect($"end (comparing={shell.DbLogger.Comparison.IsComparing})", row);

        Step(1, "LOGGED-KEYS", "row-buttons", ok, string.Join("; ", evidence), null);
    }

    private static void RunSessionDeleteCheck(Window main, DaqifiViewModel shell, ListBox list, LoggingSession tank)
    {
        var evidence = new List<string>();

        // Delete, then cancel: nothing is deleted.
        FocusRow(list, tank);
        PressKey(main, Key.Delete, PhysicalKey.Delete);
        var asked = PumpUntil(() => shell.ConfirmOverlay.IsOpen, KeysStepTimeout);
        var question = shell.ConfirmOverlay.Message;
        var storedWhileAsking = StoredSessionIds().Contains(tank.ID);
        shell.ConfirmOverlay.NegativeCommand.Execute(null);
        PumpUntil(() => !shell.ConfirmOverlay.IsOpen && !shell.LoggedData.IsLoggedDataBusy, KeysStepTimeout);
        PumpFor(TimeSpan.FromMilliseconds(200));
        var kept = shell.LoggedData.LoggingSessions.Contains(tank) && StoredSessionIds().Contains(tank.ID);
        var rowFocused = ReferenceEquals(FocusedRow(list), tank);
        var cancelOk = rowFocused && asked && question == $"Are you sure you want to delete {tank.Name}?" && storedWhileAsking && kept;
        evidence.Add($"Delete on '{tank.Name}': asked={asked} '{question}', still stored while asking={storedWhileAsking}; " +
                     $"cancel: row focused={rowFocused}, in the list and the database={kept}");

        // Accept by keyboard, but the database fails (#1425): after the message, the row has the focus again.
        ExecuteSql("CREATE TRIGGER bench_no_delete BEFORE DELETE ON Sessions BEGIN SELECT RAISE(ABORT, 'bench'); END");
        FocusRow(list, tank);
        PressKey(main, Key.Delete, PhysicalKey.Delete);
        PumpUntil(() => shell.ConfirmOverlay.IsOpen, KeysStepTimeout);
        PumpFor(TimeSpan.FromMilliseconds(100));
        PressKey(main, Key.Tab, PhysicalKey.Tab);
        PressKey(main, Key.Enter, PhysicalKey.Enter);
        var told = PumpUntil(() => main.OwnedWindows.Count == 1, KeysStepTimeout);
        if (main.OwnedWindows.SingleOrDefault() is { } message)
        {
            message.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); // closes it, so no release
        }
        PumpUntil(() => main.OwnedWindows.Count == 0 && !shell.LoggedData.IsLoggedDataBusy, KeysStepTimeout);
        PumpFor(TimeSpan.FromMilliseconds(200));
        ExecuteSql("DROP TRIGGER bench_no_delete");
        var keptFocus = ReferenceEquals(FocusedRow(list), tank);
        var failedOk = told && keptFocus && StoredSessionIds().Contains(tank.ID);
        evidence.Add($"accept, the delete fails: told={told}, row focused={keptFocus}");

        // Backspace (the Mac "delete" key), then accept: only that session goes.
        var othersBefore = StoredSessionIds().Where(id => id != tank.ID).ToList();
        FocusRow(list, tank);
        PressKey(main, Key.Back, PhysicalKey.Backspace);
        var askedAgain = PumpUntil(() => shell.ConfirmOverlay.IsOpen, KeysStepTimeout);
        var questionAgain = shell.ConfirmOverlay.Message;
        shell.ConfirmOverlay.AffirmativeCommand.Execute(null);
        var gone = PumpUntil(() => !shell.LoggedData.IsLoggedDataBusy && !shell.LoggedData.LoggingSessions.Contains(tank)
                                   && !StoredSessionIds().Contains(tank.ID), KeysStepTimeout);
        var othersKept = StoredSessionIds().SequenceEqual(othersBefore);
        var acceptOk = askedAgain && questionAgain == $"Are you sure you want to delete {tank.Name}?" && gone && othersKept;
        evidence.Add($"Backspace on '{tank.Name}': asked={askedAgain} '{questionAgain}'; accept: deleted={gone}, " +
                     $"database IDs now [{string.Join(", ", StoredSessionIds())}] (the others kept={othersKept}), list {ListedSessions(shell)}");

        Step(1, "LOGGED-KEYS", "delete", cancelOk && failedOk && acceptOk, string.Join("; ", evidence), null);
    }

    private static void RunSessionDrawerCheck(Window main, DaqifiViewModel shell, ListBox list, TextBox search, LoggingSession pump)
    {
        search.Focus();
        main.KeyTextInput("Pump");
        Pump();
        PressKey(main, Key.Down, PhysicalKey.ArrowDown);
        PressKey(main, Key.F2, PhysicalKey.F2);
        PumpFor(TimeSpan.FromMilliseconds(300));

        var drawer = main.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "SessionDrawer");
        var inside = drawer.IsKeyboardFocusWithin;
        foreach (var modifier in new[] { RawInputModifiers.None, RawInputModifiers.Shift })
        {
            for (var i = 0; i < 8; i++)
            {
                main.KeyPress(Key.Tab, modifier, PhysicalKey.Tab, null);
                main.KeyRelease(Key.Tab, modifier, PhysicalKey.Tab, null);
                Pump();
                inside &= drawer.IsKeyboardFocusWithin;
            }
        }
        // A nested confirmation must return focus to the drawer on cancel.
        var delete = drawer.GetVisualDescendants().OfType<Button>().Single(b => b.Command == shell.LoggedData.DeleteLoggingSessionCommand);
        for (var i = 0; i < 8 && !delete.IsFocused; i++)
        {
            PressKey(main, Key.Tab, PhysicalKey.Tab);
        }
        var cancel = main.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ConfirmCancelButton");
        if (delete.IsFocused)
        {
            PressKey(main, Key.Enter, PhysicalKey.Enter);
        }
        var asked = PumpUntil(() => shell.ConfirmOverlay.IsOpen && cancel.IsFocused, KeysStepTimeout);
        if (asked)
        {
            PressKey(main, Key.Enter, PhysicalKey.Enter);
        }
        var returned = PumpUntil(() => !shell.ConfirmOverlay.IsOpen && delete.IsFocused, KeysStepTimeout);
        PressKey(main, Key.Tab, PhysicalKey.Tab);
        var cancelOk = asked && returned && drawer.IsKeyboardFocusWithin;
        PressKey(main, Key.Escape, PhysicalKey.Escape);
        PumpFor(TimeSpan.FromMilliseconds(200));
        var restored = !drawer.IsVisible && ReferenceEquals(FocusedRow(list), pump) && search.Text == "Pump";

        // A real filter change from outside the drawer must not leave actions without a target.
        shell.LoggedData.OpenLoggingSessionSettingsCommand.Execute(pump);
        Pump();
        shell.LoggedData.SessionSearchText = "missing";
        PumpFor(TimeSpan.FromMilliseconds(200));
        var cleared = !drawer.IsVisible && shell.LoggedData.SelectedLoggingSession is null;
        shell.LoggedData.ClearSessionSearchCommand.Execute(null);
        Pump();
        Step(1, "LOGGED-KEYS", "drawer", inside && cancelOk && restored && cleared,
            $"Tab always inside={inside}, cancel stays inside={cancelOk}, Escape restores row and keeps search={restored}, lost selection closes drawer={cleared}", null);
    }

    // #1267. The mouse part must not draw the focus rectangle; the keyboard part must keep it.
    private static void RunSessionFocusRingCheck(Window main, DaqifiViewModel shell, ListBox list, TextBox search, LoggingSession pump)
    {
        var row = (Control)list.ContainerFromItem(pump)!;
        Button RowButton(string name) => row.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == name);
        var drawer = main.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "SessionDrawer");

        search.Focus();
        Click(main, RowButton("Session settings"));
        var opened = shell.LoggedData.IsLoggingSessionSettingsOpen;
        var delete = drawer.GetVisualDescendants().OfType<Button>().Single(b => b.Command == shell.LoggedData.DeleteLoggingSessionCommand);
        Click(main, delete);
        var asked = shell.ConfirmOverlay.IsOpen;
        Click(main, main.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ConfirmCancelButton"));
        var deleteOk = asked && delete.IsFocused && !HasFocusRing(delete);
        Click(main, drawer.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Close"));
        var mouseOk = opened && !shell.LoggedData.IsLoggingSessionSettingsOpen && row.IsFocused && !HasFocusRing(row);
        var shot = Capture(main, "t1-keys-focus-ring");

        search.Focus();
        FocusRow(list, pump);
        PressKey(main, Key.Delete, PhysicalKey.Delete);
        PumpUntil(() => shell.ConfirmOverlay.IsOpen, KeysStepTimeout);
        PressKey(main, Key.Enter, PhysicalKey.Enter);
        PumpUntil(() => !shell.ConfirmOverlay.IsOpen && !shell.LoggedData.IsLoggedDataBusy, KeysStepTimeout);
        PumpFor(TimeSpan.FromMilliseconds(200));
        var cancelOk = row.IsFocused && HasFocusRing(row);
        PressKey(main, Key.F2, PhysicalKey.F2);
        PumpFor(TimeSpan.FromMilliseconds(250));
        var reopened = shell.LoggedData.IsLoggingSessionSettingsOpen;
        PressKey(main, Key.Escape, PhysicalKey.Escape);
        PumpFor(TimeSpan.FromMilliseconds(250));
        var keyboardOk = reopened && !shell.LoggedData.IsLoggingSessionSettingsOpen && row.IsFocused && HasFocusRing(row);

        Step(1, "LOGGED-KEYS", "focus-ring", deleteOk && mouseOk && cancelOk && keyboardOk,
            $"Mouse: focus returns without a rectangle to DELETE={deleteOk}, the row={mouseOk}; " +
            $"keyboard: the row keeps the rectangle after a cancelled delete={cancelOk}, after F2 and Escape={keyboardOk}", shot);
    }

    private static void RunSessionF2Check(Window main, DaqifiViewModel shell, ListBox list, TextBox search, LoggingSession pump)
    {
        // With a search on that only this session matches, so the rename below must take it out.
        search.Focus();
        Pump();
        main.KeyTextInput("Pump");
        Pump();
        var searched = Listed(list) is [var only] && ReferenceEquals(only, pump);
        FocusRow(list, pump);
        var closedBefore = !shell.LoggedData.IsLoggingSessionSettingsOpen;
        PressKey(main, Key.F2, PhysicalKey.F2);
        PumpFor(TimeSpan.FromMilliseconds(400));
        var box = main.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.Name == "SessionNameTextBox" && t.IsEffectivelyVisible);
        var open = shell.LoggedData.IsLoggingSessionSettingsOpen && ReferenceEquals(shell.LoggedData.SelectedLoggingSession, pump);
        var text = box?.Text;
        var focused = box?.IsKeyboardFocusWithin == true;
        var selection = box is null ? "none" : $"{Math.Min(box.SelectionStart, box.SelectionEnd)}..{Math.Max(box.SelectionStart, box.SelectionEnd)}";
        var allSelected = box is not null && text == pump.Name
                          && Math.Min(box.SelectionStart, box.SelectionEnd) == 0
                          && Math.Max(box.SelectionStart, box.SelectionEnd) == pump.Name.Length;
        var shot = Capture(main, "t1-keys-f2");

        // The name typed next replaces the old one.
        main.KeyTextInput("Bench burner");
        Pump();
        var stored = WaitForStoredSessionName(pump.ID, "Bench burner");
        var typedBox = box?.Text;
        var replaced = typedBox == "Bench burner" && pump.Name == "Bench burner" && stored == "Bench burner";

        // While the drawer is open the session being renamed stays listed and selected, though it
        // no longer matches; when the drawer closes, the search runs again and it goes (#732 review).
        var keptWhileEditing = Listed(list).Contains(pump) && ReferenceEquals(shell.LoggedData.SelectedLoggingSession, pump);
        shell.LoggedData.CloseLoggedSessionSettingsCommand.Execute(null);
        PumpFor(TimeSpan.FromMilliseconds(200));
        var afterClose = Describe(list);
        var noMatch = shell.LoggedData.HasNoSessionSearchMatches ? shell.LoggedData.SessionSearchNoMatchText : "(none shown)";
        var refiltered = Listed(list).Count == 0 && noMatch == "No sessions match 'Pump'";
        shell.LoggedData.ClearSessionSearchCommand.Execute(null);
        Pump();

        Step(1, "LOGGED-KEYS", "f2", searched && closedBefore && open && focused && allSelected && replaced
                                      && keptWhileEditing && refiltered,
             $"searched 'Pump' (only '{KeysSeedNames[0]}' listed={searched}); F2 on it (drawer closed before={closedBefore}): " +
             $"drawer open on it={open}, NAME box '{text}' focused={focused}, selection {selection} of {text?.Length}; " +
             $"typed 'Bench burner': box '{typedBox}', session '{pump.Name}', database '{stored}'; still listed and " +
             $"selected while the drawer is open={keptWhileEditing}; drawer closed: {afterClose}, " +
             $"message '{noMatch}' (refiltered={refiltered})",
             shot);
    }

    private static void RunSessionDatesCheck(Window main, DaqifiViewModel shell, ListBox list, LoggingSession oven)
    {
        var shown = oven.SessionStart.ToString("g", KeysCulture);
        var date = oven.SessionStart.ToString("d", KeysCulture);
        var time = oven.SessionStart.ToString("t", KeysCulture);
        // The control: de-DE really is a format the old one was not.
        var differs = shown != oven.SessionStart.ToString("M/d/yyyy h:mm tt", CultureInfo.InvariantCulture);

        var row = list.ContainerFromItem(oven)?.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList() ?? [];
        var rowOk = row.Contains(shown);

        // The open session's header, and the drawer's STARTED and TIME.
        shell.LoggedData.DisplayLoggingSessionCommand.Execute(oven);
        PumpUntil(() => ReferenceEquals(shell.DbLogger.CurrentSession, oven) && !shell.LoggedData.IsLoggedDataBusy, KeysStepTimeout);
        shell.LoggedData.OpenLoggingSessionSettingsCommand.Execute(oven);
        PumpFor(TimeSpan.FromMilliseconds(400));
        var visible = main.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        var headerOk = visible.Count(t => t == shown) >= 2;   // the row and the header
        var drawerOk = visible.Contains(date) && visible.Contains(time);
        var shot = Capture(main, "t1-keys-dates");
        shell.LoggedData.CloseLoggedSessionSettingsCommand.Execute(null);
        Pump();

        Step(1, "LOGGED-KEYS", "dates", differs && rowOk && headerOk && drawerOk,
             $"culture {CultureInfo.CurrentCulture.Name}: '{oven.Name}' started {oven.SessionStart:O}; expected '{shown}' " +
             $"(not the old fixed format={differs}); row shows [{string.Join(" | ", row)}] (has it={rowOk}); " +
             $"row + header show it={headerOk}; drawer shows '{date}' and '{time}'={drawerOk}",
             shot);
    }

    private static void RunSessionLayoutCheck(Window main, DaqifiViewModel shell, ListBox list, LoggingSession session)
    {
        const string longName = "Bench capture 01 - Nyquist input ripple test with grounded 1V reference at 100 Hz - second capture from the afternoon";
        session.Name = longName;
        main.Width = 800;
        main.Height = 600;
        shell.LoggedData.OpenLoggingSessionSettingsCommand.Execute(session);
        PumpFor(TimeSpan.FromMilliseconds(400));
        var drawer = main.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "SessionDrawer");
        var row = list.ContainerFromItem(session);
        bool Trimmed(Control? scope) => scope?.GetVisualDescendants().OfType<TextBlock>().Any(t =>
            t.Text == longName && t.TextLayout.TextLines.Any(line => line.HasCollapsed)
            && ToolTip.GetTip(t) as string == longName && AutomationProperties.GetName(t) == longName) == true;
        var names = Trimmed(row) && Trimmed(drawer);
        shell.LoggedData.CloseLoggedSessionSettingsCommand.Execute(null);
        Pump();

        var heights = new List<double>();
        foreach (var (width, height) in new[] { (800, 600), (720, 480) })
        {
            main.Width = width;
            main.Height = height;
            foreach (var stats in new[] { false, true })
            {
                shell.DbLogger.IsStatsPanelVisible = stats;
                PumpFor(TimeSpan.FromMilliseconds(400));
                Capture(main, $"t1-keys-plot-{width}-{stats}");
                heights.Add(shell.DbLogger.PlotModel.PlotArea.Height);
            }
        }
        // The vertical "Analog (V)" title needs about 60 logical pixels.
        Step(1, "LOGGED-KEYS", "layout", names && heights.All(h => h >= 65),
             $"Both labels ellipsized with full tooltip and accessible name={names}, trace heights " +
             $"at 800x600 and 720x480, stats closed then open: {string.Join(", ", heights)}", null);
    }

    /// <summary>The sessions the list is showing now, in its order.</summary>
    private static List<LoggingSession> Listed(ListBox list) => list.Items.OfType<LoggingSession>().ToList();

    private static string Describe(ListBox list) =>
        $"{Listed(list).Count} row(s) [{string.Join(", ", Listed(list).Select(s => $"'{s.Name}'"))}]";

    /// <summary>The session of the row that has keyboard focus, if a row has it.</summary>
    private static LoggingSession? FocusedRow(ListBox list) =>
        list.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault(item => item.IsFocused)?.DataContext as LoggingSession;

    /// <summary>Puts keyboard focus on <paramref name="session"/>'s row, as an arrow key or a Tab
    /// does. The confirmation takes the focus, so each key below starts from here.</summary>
    private static void FocusRow(ListBox list, LoggingSession session)
    {
        list.ScrollIntoView(session);
        Pump();
        list.SelectedItem = session;
        list.ContainerFromItem(session)?.Focus(NavigationMethod.Directional);
        Pump();
    }

    /// <summary>
    /// Holds each session load that starts while it is in place, until <see cref="Release"/> (#956).
    /// It takes the place of the logger's <see cref="UiThread"/>. A load calls <c>Invoke</c> first from
    /// its worker thread (the <c>ClearPlot</c> at its start), so the worker waits there and the load
    /// stays busy. A call from the UI thread is not held: the UI thread must stay free to take keys.
    /// <see cref="Release"/> puts the original back.
    /// </summary>
    private sealed class LoadHold : UiThread
    {
        private static readonly PropertyInfo LoggerUiThread = typeof(DatabaseLogger)
            .GetProperty(nameof(UiThread), BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMemberException(nameof(DatabaseLogger), nameof(UiThread));

        private readonly DatabaseLogger _logger;
        private readonly UiThread _original;
        // Not disposed: a held worker can still be inside Wait when Release returns.
        private readonly ManualResetEventSlim _released = new(false);
        private int _held;

        public LoadHold(DatabaseLogger logger)
        {
            _logger = logger;
            _original = (UiThread)LoggerUiThread.GetValue(logger)!;
            LoggerUiThread.SetValue(logger, this);
        }

        /// <summary>How many worker-thread calls reached the hold: one for each load that started.</summary>
        public int Held => Volatile.Read(ref _held);

        public void Release()
        {
            LoggerUiThread.SetValue(_logger, _original);
            _released.Set();
        }

        public override bool IsCurrent => _original.IsCurrent;

        public override void Post(Action action, DispatcherPriority priority = default) =>
            _original.Post(action, priority);

        public override Task InvokeAsync(Action action, DispatcherPriority priority = default) =>
            _original.InvokeAsync(action, priority);

        public override void Invoke(Action action)
        {
            if (!IsCurrent)
            {
                Interlocked.Increment(ref _held);
                // Bounded, so a check that never releases cannot hang the run.
                _released.Wait(KeysStepTimeout);
            }
            _original.Invoke(action);
        }
    }
}
