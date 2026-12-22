using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Both heads: a tooltip is never on the pointer and never takes it (#1460) ----
    //
    // Near the lower edge, Avalonia opened the tooltip on top of the pointer, and IMPORT FILE, EXPORT
    // ALL and DELETE ALL did nothing. This check goes through each tooltip that shows on each pane, and
    // through buttons at all edges of an empty window. It moves the pointer onto the control, opens the
    // tooltip and asks where it is, what the window gives for a click on the pointer, and what it gives
    // for a click on the tooltip. The headless platform has no popup windows, so the edge here is the
    // edge of the window, but the framework code that places the tooltip is the same one. It saves no
    // screen.
    private static void CheckDesktopToolTips(Window main)
    {
        if (main.DataContext is not DaqifiViewModel vm) { _failed = true; Console.WriteLine("[FAIL] tooltips-clear-of-pointer: no view model"); return; }

        var before = vm.SelectedIndex;
        var session = new LoggingSession { ID = -1, Name = "Session 1" };
        vm.LoggedData.LoggingSessions.Add(session);
        for (var pane = 0; pane < 5; pane++)
        {
            vm.SelectedIndex = pane;
            Pump();
            CheckToolTips($"desktop pane {pane}", main);
        }

        vm.LoggedData.LoggingSessions.Remove(session);
        vm.SelectedIndex = before;
        Pump();

        var edges = new Grid { RowDefinitions = new("Auto,*,Auto"), ColumnDefinitions = new("Auto,*,Auto") };
        foreach (var (row, column) in from r in Enumerable.Range(0, 3) from c in Enumerable.Range(0, 3) select (r, c))
        {
            var button = new Button { Content = "A BUTTON" };
            ToolTip.SetTip(button, row == 1 ? "A long tooltip that goes over more than one line, because it is wider than the largest width." : "One line");
            Grid.SetRow(button, row);
            Grid.SetColumn(button, column);
            edges.Children.Add(button);
        }

        var window = new Window { Width = 700, Height = 300, Content = edges };
        window.Show();
        Pump();
        CheckToolTips("edges", window);
        window.Close();
        Pump();
    }

    private static void CheckToolTips(string label, Window window)
    {
        var name = $"tooltips-clear-of-pointer {label}";
        var problems = new List<string>();
        var checkedCount = 0;
        var onPointer = 0;
        var tookClick = 0;
        var clicked = false;
        void OnClick(object? sender, RoutedEventArgs e) { clicked = true; e.Handled = true; } // the command does not run

        // The check opens and closes each tooltip itself. Avalonia's hover service would do the same at
        // times of its own, and it closed one in about 1 of 5 runs while a new window drew its first frame.
        ToolTip.SetServiceEnabled(window, false);
        var owners = window.GetVisualDescendants().OfType<Control>()
            .Where(c => ToolTip.GetTip(c) is not null && c.IsEffectivelyVisible && c.IsEffectivelyEnabled)
            .ToList();
        foreach (var owner in owners)
        {
            foreach (var (x, y) in new[] { (0.5, 0.5), (0.15, 0.2), (0.85, 0.2), (0.15, 0.85), (0.85, 0.85) })
            {
                if (owner.TranslatePoint(new Point(owner.Bounds.Width * x, owner.Bounds.Height * y), window) is not { } at
                    || !Owns(owner, window.InputHitTest(at))) { continue; } // scrolled away, or a gap in the control

                window.MouseMove(at, RawInputModifiers.None);
                ToolTip.SetIsOpen(owner, true); // the call that the hover service makes after 0.4 s
                Pump();
                var tip = window.GetVisualDescendants().OfType<ToolTip>().FirstOrDefault();
                if (tip?.TranslatePoint(default, window) is not { } corner)
                {
                    problems.Add($"{Describe(owner)} opens no tooltip");
                    break;
                }

                checkedCount++;
                var box = new Rect(corner, tip.Bounds.Size);
                if (box.Contains(at))
                {
                    onPointer++;
                    problems.Add($"{Describe(owner)}: the tooltip {box} is on the pointer {at}");
                }

                if ((window.InputHitTest(box.Center) as Visual)?.FindAncestorOfType<ToolTip>(includeSelf: true) is not null)
                {
                    problems.Add($"{Describe(owner)}: the tooltip takes the pointer");
                }

                if (owner is Button button)
                {
                    clicked = false;
                    button.AddHandler(Button.ClickEvent, OnClick, RoutingStrategies.Tunnel | RoutingStrategies.Bubble | RoutingStrategies.Direct);
                    window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
                    window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
                    Pump();
                    button.RemoveHandler(Button.ClickEvent, OnClick);
                    if (!clicked) { tookClick++; problems.Add($"{Describe(owner)}: the click at {at} does nothing"); }
                }

                ToolTip.SetIsOpen(owner, false);
                Pump();
            }
        }

        window.MouseMove(new Point(1, 1), RawInputModifiers.None);
        window.ClearValue(ToolTip.ServiceEnabledProperty);
        Pump();
        if (checkedCount == 0) { problems.Add("no tooltip was examined"); }
        if (problems.Count > 0) { _failed = true; }
        Console.WriteLine($"[{(problems.Count == 0 ? "OK" : "FAIL")}]{(problems.Count == 0 ? "  " : "")} {name}: " +
                          $"{checkedCount} positions, {onPointer} tooltips on the pointer, {tookClick} clicks lost" +
                          (problems.Count == 0 ? "" : "; " + string.Join("; ", problems.Take(6))));
    }

    private static bool Owns(Control owner, IInputElement? hit) =>
        hit is Visual visual && (visual == owner || owner.IsVisualAncestorOf(visual));
}
