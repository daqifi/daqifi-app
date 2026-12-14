using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Desktop.ViewModels;

internal static partial class HeadlessBench
{
    // #1086. With a populated session list, Shift+Tab from Settings reached the covered
    // Delete All and Export All buttons. Drive the real SplitView and keyboard routing.
    private static void RunDrawerFocusCheck(Window main, DaqifiViewModel shell, TextBox search)
    {
        var settings = main.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Settings");
        var host = main.GetVisualDescendants().OfType<SplitView>().Single(v => v.Name == "DrawerHost");
        var pane = (Control)host.Pane!;
        bool Inside() => shell.IsAnyDrawerOpen && pane.IsKeyboardFocusWithin &&
            main.FocusManager?.GetFocusedElement() is Control { IsEffectivelyVisible: true };

        bool Cycle(bool requireOptions = false)
        {
            PumpFor(TimeSpan.FromMilliseconds(250));
            if (!Inside()) return false;
            foreach (var modifier in new[] { RawInputModifiers.Shift, RawInputModifiers.None })
            {
                var reachedOption = false;
                for (var i = 0; i < 12; i++)
                {
                    main.KeyPress(Key.Tab, modifier, PhysicalKey.Tab, null);
                    main.KeyRelease(Key.Tab, modifier, PhysicalKey.Tab, null);
                    Pump();
                    if (!Inside()) return false;
                    reachedOption |= main.FocusManager?.GetFocusedElement() is RadioButton;
                }
                if (requireOptions && !reachedOption) return false;
            }
            return true;
        }

        Click(main, settings);
        var cycled = Cycle(requireOptions: true);

        // Debug mode is in the top bar, outside the scrim. Simulate it taking focus
        // without enabling debug or invoking any associated device probes.
        var debug = main.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Debug mode");
        var reachedDebug = debug.Focus();
        PressKey(main, Key.Tab, PhysicalKey.Tab);
        var returned = reachedDebug && Inside();
        var close = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Close");
        if (close.Focus()) PressKey(main, Key.Enter, PhysicalKey.Enter);
        PumpFor(TimeSpan.FromMilliseconds(180));
        var restored = !shell.IsAnyDrawerOpen && settings.IsFocused;
        shell.CloseDrawers();

        // Switch panels with the pane already open, then return to the original shortcut source.
        search.Focus();
        shell.OpenNotificationsCommand.Execute(null);
        var notifications = Cycle();
        shell.OpenLiveGraphSettingsCommand.Execute(null);
        var plot = Cycle();
        shell.OpenLogSummaryCommand.Execute(null);
        var summary = Cycle();
        PressKey(main, Key.Escape, PhysicalKey.Escape);
        PumpFor(TimeSpan.FromMilliseconds(180));
        var escaped = !shell.IsAnyDrawerOpen && search.IsFocused;
        shell.CloseDrawers();
        Step(1, "LOGGED-KEYS", "drawer-focus", cycled && returned && restored && notifications && plot && summary && escaped,
            $"Settings cycle={cycled}, Tab from Debug={returned}, Enter restores opener={restored}, Notifications={notifications}, " +
            $"Plot Settings={plot}, Log Summary={summary}, Escape restores search={escaped}", null);
    }
}
