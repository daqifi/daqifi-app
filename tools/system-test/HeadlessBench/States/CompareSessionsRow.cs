using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Channel;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

// --scripted compare-sessions: no board. Two seeded recordings of one start-up, the older one pale under the newer one.

internal static partial class HeadlessBench
{
    private const int CompareRateHz = 100;
    private const int CompareSamples = 10 * CompareRateHz;

    /// <summary>Both runs switch on after some time and then settle. In the second one it is 0.4 s later, and 0.3 V higher.</summary>
    private static (int Sessions, long Samples) SeedCompareSessions(LoggingContext db, DateTime start)
    {
        var runs = new[] { (Id: 1, Name: "Before", OnAt: 1.6, Top: 2.5), (Id: 2, Name: "After", OnAt: 2.0, Top: 2.8) };
        foreach (var run in runs)
        {
            db.Sessions.Add(NewSession(run.Id, start.AddHours(run.Id), run.Name, CompareSamples * 3));
            db.SessionDeviceMetadata.Add(NewMetadata(run.Id, CompareRateHz));
        }

        db.SaveChanges();
        SeedSamples(runs.SelectMany(run => Enumerable.Range(0, CompareSamples).SelectMany(i =>
        {
            var t = i / (double)CompareRateHz;
            var on = t - run.OnAt;
            var at = start.AddHours(run.Id).AddSeconds(t);
            return new[]
            {
                NewSample(run.Id, at, on < 0 ? 0.2 : run.Top - (run.Top - 0.2) * Math.Exp(-on) * Math.Cos(4 * on), "AI0"),
                NewSample(run.Id, at, 1.2 + 0.2 * Math.Sin(t), "AI1", color: "#FFFFB300"),
                NewSample(run.Id, at, on < 0 ? 0 : 1, "DIO0", ChannelType.Digital, "#FF43A047"),
            };
        })));
        return (runs.Length, runs.Length * CompareSamples * 3L);
    }

    private static void RunCompareSessionsRow(Window main, DaqifiViewModel shell)
    {
        shell.SelectedIndex = LoggedDataTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        var before = shell.LoggedData.LoggingSessions.First(s => s.ID == 1);
        var after = shell.LoggedData.LoggingSessions.First(s => s.ID == 2);
        var offeredWithNoneOpen = CompareButtons(main).Any();
        shell.LoggedData.DisplayLoggingSessionCommand.Execute(after);
        PumpUntil(() => shell.DbLogger.HasSessionData, TimeSpan.FromSeconds(10));
        PumpFor(TimeSpan.FromSeconds(1));

        var buttons = CompareButtons(main).ToList();
        Step(1, "COMPARE", "offered", !offeredWithNoneOpen && buttons.Count == 1 && ReferenceEquals(buttons[0].CommandParameter, before),
            $"{buttons.Count} row has the button, and none did before a session was open", null);
        if (buttons.Count == 0) { return; }

        Click(main, buttons[0]);
        var item = shell.DbLogger.LegendItems.First(i => i.ChannelName == "AI0");
        var shown = PumpUntil(() => item.Change is not null, TimeSpan.FromSeconds(10));
        PumpFor(TimeSpan.FromMilliseconds(500));
        Step(1, "COMPARE", "shown", shown && shell.DbLogger.PlotModel.Series.Count == 6,
            $"{shell.DbLogger.Comparison.ComparedSession?.Name} is under {after.Name}; AI0 changed: mean {item.Change?.MeanText}", Capture(main, "compare-1-shown"));

        // One notch of the wheel stops between the two rows of a channel.
        var rows = main.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "StatsScroll");
        main.MouseWheel(rows.TranslatePoint(new Point(40, 9), main)!.Value, new Vector(0, -1));
        PumpFor(TimeSpan.FromMilliseconds(300));
        var first = rows.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.IsEffectivelyVisible && t.TranslatePoint(new Point(0, t.Bounds.Height / 2), rows) is { Y: > 0 and < 18 })?.Text;
        Step(1, "COMPARE", "wheel", rows.Offset.Y == 18 && first == "Change of AI0",
            $"the statistics are at {rows.Offset.Y} px after one notch, and the first row is \"{first}\"", null);

        var box = (TextBox)ByAutomationId(main, "ComparisonShiftBox")!;
        box.Focus();
        box.SelectAll();
        main.KeyTextInput("0.4");
        main.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        var meanBefore = item.Change?.MeanText;
        var moved = PumpUntil(() => item.Change?.MeanText != meanBefore, TimeSpan.FromSeconds(5));
        PumpFor(TimeSpan.FromMilliseconds(500));
        Step(1, "COMPARE", "shift", moved, $"after a shift of 0.4 s: mean {item.Change?.MeanText}", Capture(main, "compare-2-shift"));

        // No number: the box goes back to the shift that the plot still has.
        box.SelectAll();
        main.KeyTextInput("abc");
        main.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        PumpFor(TimeSpan.FromMilliseconds(200));
        Step(1, "COMPARE", "no-number", box.Text == "0.4", $"after \"abc\" the box says \"{box.Text}\"", null);

        shell.DbLogger.Comparison.ComparisonShiftText = "0";
        Click(main, (Button)ByAutomationId(main, "LineUpButton")!);
        var linedUp = PumpUntil(() => !shell.DbLogger.Comparison.IsReadingComparison && shell.DbLogger.Comparison.ComparisonShiftText != "0", TimeSpan.FromSeconds(10));
        PumpFor(TimeSpan.FromMilliseconds(500));
        Step(1, "COMPARE", "line-up", linedUp && double.Parse(shell.DbLogger.Comparison.ComparisonShiftText) is > 0.39 and < 0.41,
            $"it finds a shift of {shell.DbLogger.Comparison.ComparisonShiftText} s", Capture(main, "compare-2b-line-up"));

        // The smallest window keeps the close button in reach.
        (main.Width, main.Height) = (720, 480);
        PumpFor(TimeSpan.FromMilliseconds(700));
        var close = (Button)ByAutomationId(main, "StopComparingButton")!;
        var right = close.TranslatePoint(new Point(close.Bounds.Width, 0), main)?.X ?? double.NaN;
        Step(1, "COMPARE", "narrow", close.IsEffectivelyVisible && right <= 720, $"the close button ends at {right:F0} of 720 px", Capture(main, "compare-3-narrow"));
        (main.Width, main.Height) = (1440, 900);
        PumpFor(TimeSpan.FromMilliseconds(500));

        Click(main, (Button)ByAutomationId(main, "StopComparingButton")!);
        PumpFor(TimeSpan.FromMilliseconds(500));
        Step(1, "COMPARE", "ended", shell.DbLogger.PlotModel.Series.Count == 3 && !shell.DbLogger.Comparison.IsComparing && item.Change is null,
            "the close button takes it away", Capture(main, "compare-4-ended"));
        CompareOnPhone(after, before);
    }

    /// <summary>The same in the session viewer of the phone, by touch.</summary>
    private static void CompareOnPhone(LoggingSession after, LoggingSession before)
    {
        var viewer = new LoggedSessionsMobileViewModel();
        var host = new Window { Width = 384, Height = 700, Content = new LoggedSessionsMobileView { DataContext = viewer } };
        host.Show();
        PumpUntil(() => viewer.Sessions.Count == 2, TimeSpan.FromSeconds(10));
        var opening = viewer.ViewSessionCommand.ExecuteAsync(after);
        PumpUntil(() => opening.IsCompleted, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(500));
        var inViewer = ReadNames();
        var focusInViewer = NameOfFocus();
        Tap("ViewerCompareButton");
        var choices = host.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && ReferenceEquals(b.Command, viewer.CompareWithCommand)).ToList();
        Step(1, "COMPARE", "phone-pick", choices.Count == 1 && ((LoggingSession)choices[0].CommandParameter!).ID == before.ID,
            $"it offers {choices.Count} session", Capture(host, "compare-5-phone-pick"));
        if (choices.Count == 0) { host.Close(); return; }

        var focusInPicker = NameOfFocus();
        // Only the page on top, not the one behind it.
        var inPicker = ReadNames();
        Step(1, "COMPARE", "phone-screen-reader",
            inViewer.Contains("Compare with another session") && !inViewer.Contains("Delete all") && inPicker.Contains("Compare with") && !inPicker.Contains("Compare with another session"),
            $"it reads {inViewer.Count} names in the viewer and {inPicker.Count} in the choice", null);

        TapOn(choices[0]);
        Step(1, "COMPARE", "phone-focus", (focusInViewer, focusInPicker, NameOfFocus()) == ("Close", "Cancel", "Compare with another session"),
            $"it goes to {focusInViewer}, then to {focusInPicker}, and back to {NameOfFocus()}", null);
        var item = viewer.ViewerChannels.First(i => i.ChannelName == "AI0");
        var shown = PumpUntil(() => item.Change is not null, TimeSpan.FromSeconds(10));
        PumpFor(TimeSpan.FromMilliseconds(500));
        Step(1, "COMPARE", "phone-shown", shown && viewer.SessionPlotModel!.Series.Count == 6 && !viewer.IsPickingComparison,
            $"AI0 changed: mean {item.Change?.MeanText}", Capture(host, "compare-6-phone-shown"));

        Tap("ViewerLineUpButton");
        var linedUp = PumpUntil(() => !viewer.Comparison.IsReadingComparison && viewer.Comparison.ComparisonShiftText != "0", TimeSpan.FromSeconds(10));
        PumpFor(TimeSpan.FromMilliseconds(500));
        Step(1, "COMPARE", "phone-line-up", linedUp && double.Parse(viewer.Comparison.ComparisonShiftText) is > 0.39 and < 0.41,
            $"it finds a shift of {viewer.Comparison.ComparisonShiftText} s; AI0 changed: mean {item.Change?.MeanText}", Capture(host, "compare-7-phone-line-up"));

        // A small phone, a phone on its side, and that with the keyboard open for the shift.
        var problems = new List<string>();
        foreach (var (width, height, hasKeyboard) in new[] { (320, 568, false), (731, 307, false), (384, 390, true), (731, 125, true) })
        {
            KeyboardState.SetIsOpen((LoggedSessionsMobileView)host.Content!, hasKeyboard);
            (host.Width, host.Height) = (width, height);
            PumpFor(TimeSpan.FromMilliseconds(500));
            foreach (var id in new[] { "ViewerShiftBox", "ViewerLineUpButton", "ViewerStopComparingButton" })
            {
                var control = (Control)ByAutomationId(host, id)!;
                var place = new Rect(control.Bounds.Size).TransformToAABB(control.TransformToVisual(host)!.Value);
                if (!control.IsEffectivelyVisible || !new Rect(host.Bounds.Size).Contains(place)) { problems.Add($"{width}x{height}: {id} is at {place}"); }
            }

            var name = host.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("comparedName"));
            if (name.TextLayout.TextLines[0].HasCollapsed) { problems.Add($"{width}x{height}: the name of the compared session is cut"); }

            Capture(host, $"compare-8-phone-{width}x{height}{(hasKeyboard ? "-keyboard" : "")}");
        }

        Step(1, "COMPARE", "phone-landscape", problems.Count == 0, problems.Count == 0 ? "the name, the shift and both buttons are whole in 4 sizes" : string.Join("; ", problems), null);
        KeyboardState.SetIsOpen((LoggedSessionsMobileView)host.Content!, false);
        (host.Width, host.Height) = (384, 700);
        PumpFor(TimeSpan.FromMilliseconds(300));

        Tap("ViewerStopComparingButton");
        PumpFor(TimeSpan.FromMilliseconds(300));
        Step(1, "COMPARE", "phone-ended", viewer.SessionPlotModel!.Series.Count == 3 && item.Change is null, "the close button takes it away", null);
        host.Close();

        string? NameOfFocus() => host.FocusManager?.GetFocusedElement() is Control focused
            ? ControlAutomationPeer.CreatePeerForElement(focused).GetName() : null;

        List<string> ReadNames()
        {
            var names = new List<string>();
            Read(ControlAutomationPeer.CreatePeerForElement(host));
            return names;

            void Read(AutomationPeer peer)
            {
                if (peer.GetName() is { Length: > 0 } name) { names.Add(name); }
                foreach (var child in peer.GetChildren()) { Read(child); }
            }
        }

        void Tap(string id) => TapOn((Button)ByAutomationId(host, id)!);

        void TapOn(Button button)
        {
            var centre = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), host)!.Value;
            host.TouchEnd(host.TouchBegin(centre), centre);
            PumpFor(TimeSpan.FromMilliseconds(400));
        }
    }

    private static IEnumerable<Button> CompareButtons(Window main) => main.GetVisualDescendants().OfType<Button>()
        .Where(b => b.IsEffectivelyVisible && AutomationProperties.GetAutomationId(b) == "CompareSessionButton");
}
