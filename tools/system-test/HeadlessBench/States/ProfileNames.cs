using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;

internal static partial class HeadlessBench
{
    private const string StateProfileNames = "profile-names";

    // #1074: selecting a tile applies its settings. Check the name before any activation,
    // and exercise the gear via keyboard so this path also works without a mouse.
    private static void RunProfileNames(Window main, DaqifiViewModel shell)
    {
        bool CanHover(TextBlock label)
        {
            if (label.TranslatePoint(new Point(5, 5), main) is not { } tipPoint) { return false; }
            main.MouseMove(tipPoint, RawInputModifiers.None);
            var visible = PumpUntil(() => ToolTip.GetIsOpen(label), TimeSpan.FromSeconds(3));
            main.MouseMove(new Point(5, 5), RawInputModifiers.None);
            Pump();
            return visible;
        }

        shell.SelectedIndex = 4;
        PumpFor(TimeSpan.FromMilliseconds(500));
        var vm = main.GetVisualDescendants().OfType<Control>().Select(c => c.DataContext)
            .OfType<ProfilesPaneViewModel>().First();
        const string prefix = "Nyquist USB bench • 500 Hz • pressure, temperature and motion, afternoon calibration run — sensor bank ";
        var names = new[] { prefix + "1", prefix + "2", "Bench", new string('W', 400) };
        foreach (var name in names)
        {
            vm.Profiles.Add(new Profile { Name = name, ProfileId = Guid.NewGuid(), CreatedOn = DateTime.Today, Devices = [] });
        }
        var settings = vm.Profiles.Single(profile => profile.Name == names[1]);
        foreach (var (width, height) in new[] { (1260, 710), (860, 540), (720, 480) })
        {
            main.Width = width;
            main.Height = height;
            PumpFor(TimeSpan.FromMilliseconds(350));
            var shot = Capture(main, $"profile-names-{width}");
            var ok = true;
            foreach (var name in names)
            {
                var text = main.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible && t.Text == name);
                var tile = text.GetVisualAncestors().OfType<Button>().First();
                var gear = tile.GetVisualDescendants().OfType<Button>().Single();
                var edge = text.TranslatePoint(new Point(text.Bounds.Width, 0), gear);
                var trimmed = text.TextLayout.TextLines.Any(line => line.HasCollapsed);
                var bounded = edge is { X: <= 0.5 } && gear.IsEffectivelyVisible;
                var readable = ToolTip.GetTip(text) as string == name && AutomationProperties.GetName(tile) == name;
                if (width == 860 && name == settings.Name) { readable &= CanHover(text); }
                // On a minimum-size window the fallback monospace font varies by platform.
                var fits = name == names[^1] ? trimmed : !trimmed || (width == 720 && name.StartsWith(prefix, StringComparison.Ordinal));
                ok &= bounded && readable && fits && AutomationProperties.GetName(gear)?.Contains(name, StringComparison.Ordinal) == true;
            }
            Step(1, "PROFILE-NAMES", $"rows-{width}", ok, "Full tooltips, accessible names and text ending before the gear", shot);
        }

        var button = main.GetVisualDescendants().OfType<Button>().Single(b =>
            ReferenceEquals(b.DataContext, settings) && AutomationProperties.GetAutomationId(b) == "ProfileSettingsButton");
        button.GetVisualAncestors().OfType<Button>().First().Focus(NavigationMethod.Tab);
        PressKey(main, Key.Tab, PhysicalKey.Tab);
        var gearReached = button.IsFocused;
        PressKey(main, Key.Enter, PhysicalKey.Enter);
        PumpFor(TimeSpan.FromMilliseconds(300));
        var heading = main.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.IsEffectivelyVisible
            && t.Text == settings.Name && !t.GetVisualAncestors().OfType<Button>().Any());
        var editable = main.GetVisualDescendants().OfType<TextBox>().Any(t => t.IsFocused && t.Text == settings.Name);
        var opened = gearReached && vm.IsDrawerOpen && ReferenceEquals(vm.SelectedProfile, settings) && !settings.IsProfileActive
            && heading is not null && ToolTip.GetTip(heading) as string == settings.Name
            && heading.TextLayout.TextLines.Any(line => line.HasCollapsed) && editable && CanHover(heading);
        Step(1, "PROFILE-NAMES", "drawer", opened, "Enter on settings opened the second profile with its full editable name", Capture(main, "profile-drawer"));

        // Check the nested dialog without confirming the delete. A hidden Cancel must
        // not strand focus outside the drawer.
        var delete = (Button)ByAutomationId(main, "DeleteProfileButton")!;
        delete.Focus(NavigationMethod.Tab);
        PressKey(main, Key.Enter, PhysicalKey.Enter);
        PumpFor(TimeSpan.FromMilliseconds(250));
        var cancel = main.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ProfileCancel");
        var safe = vm.ConfirmOverlay.IsOpen && cancel.IsFocused;
        if (safe) { PressKey(main, Key.Escape, PhysicalKey.Escape); }
        PumpFor(TimeSpan.FromMilliseconds(250));
        var returned = !vm.ConfirmOverlay.IsOpen && delete.IsFocused && vm.Profiles.Contains(settings);
        PressKey(main, Key.Tab, PhysicalKey.Tab);
        var inside = main.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "ProfileDrawer").IsKeyboardFocusWithin;
        PressKey(main, Key.Escape, PhysicalKey.Escape);
        PumpFor(TimeSpan.FromMilliseconds(250));
        var gearRestored = !vm.IsDrawerOpen && button.IsFocused;

        vm.OpenEditDrawerCommand.Execute(settings);
        var mobile = new ProfilesMobileView { DataContext = vm };
        var host = new Window { Width = 360, Height = 760, Content = mobile };
        host.Show();
        PumpFor(TimeSpan.FromMilliseconds(400));
        var title = mobile.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t =>
            t.Text == settings.Name && t.TextWrapping == Avalonia.Media.TextWrapping.Wrap);
        var wrapped = title is not null && title.TextLayout.TextLines.Count > 1
            && title.TextLayout.TextLines.All(line => !line.HasCollapsed);
        Step(1, "PROFILE-NAMES", "mobile", wrapped, "The scrollable phone editor shows the full profile name",
            Capture(host, "profile-mobile"));
        host.Close();
        RunMobileProfileRows(shell);

        // Confirm deletion of the synthetic profile. Its gear no longer exists.
        main.Activate();
        Pump();
        delete.Focus(NavigationMethod.Tab);
        PressKey(main, Key.Enter, PhysicalKey.Enter);
        PumpFor(TimeSpan.FromMilliseconds(250));
        if (vm.ConfirmOverlay.IsOpen && ReferenceEquals(vm.SelectedProfile, settings))
        {
            vm.ConfirmOverlay.AffirmativeCommand.Execute(null);
        }
        var fallback = PumpUntil(() => !vm.IsDrawerOpen && !vm.Profiles.Contains(settings)
            && ByAutomationId(main, "AddProfileButton")?.IsFocused == true, TimeSpan.FromSeconds(5));
        Step(1, "PROFILE-NAMES", "focus", safe && returned && inside && gearRestored && fallback,
            $"Cancel focused={safe}, Escape returns to drawer={returned}, Tab inside={inside}, " +
            $"Escape restores gear={gearRestored}, delete focuses Add={fallback}", null);

        RunProfileFocusRing(main, shell, vm);
    }

    /// <summary>Whether the focus rectangle shows on <paramref name="control"/>.</summary>
    private static bool HasFocusRing(Control control) => control.Classes.Contains(":focus-visible");

    // #1267: a mouse click must not leave the focus rectangle on the control that opened the
    // drawer; a keyboard user must keep it (#1076). The new-profile form selects the only board.
    private static void RunProfileFocusRing(Window main, DaqifiViewModel shell, ProfilesPaneViewModel vm)
    {
        var device = new ScriptedDevice(ScriptedSerial);
        var ai0 = device.AddAnalogInput(0);
        device.AddAnalogInput(1);
        ConnectScripted(shell, device);
        device.AddChannel(ai0);
        var add = (Button)ByAutomationId(main, "AddProfileButton")!;
        var gear = (Button)ByAutomationId(main, "ProfileSettingsButton")!;
        var drawer = main.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "ProfileDrawer");

        // Mouse only: the gear, a cancelled delete and the close button.
        Click(main, gear);
        var delete = (Button)ByAutomationId(main, "DeleteProfileButton")!;
        Click(main, delete);
        var asked = vm.ConfirmOverlay.IsOpen;
        Click(main, main.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ProfileCancel"));
        var deleteOk = asked && delete.IsFocused && !HasFocusRing(delete);
        Click(main, drawer.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Close"));
        var gearOk = !vm.IsDrawerOpen && gear.IsFocused && !HasFocusRing(gear);

        // Mouse only: + ADD PROFILE, then SAVE CURRENT SETTINGS.
        Click(main, add);
        var item = vm.NewDeviceItems.Count == 1 ? vm.NewDeviceItems[0] : null;
        Step(1, "PROFILE-NAMES", "new-profile", item is { IsSelected: true, ChannelItems.Count: > 0 },
            $"The only connected device is selected={item?.IsSelected}, channels listed={item?.ChannelItems.Count}",
            Capture(main, "profile-new"));
        var before = vm.Profiles.Count;
        Click(main, (Button)ByAutomationId(main, "SaveCurrentSettingsButton")!);
        var saved = !vm.IsDrawerOpen && vm.Profiles.Count == before + 1;
        var addOk = saved && add.IsFocused && !HasFocusRing(add);
        var shot = Capture(main, "profile-saved");

        // Keyboard only: the same drawer.
        gear.Focus();
        add.Focus(NavigationMethod.Tab);
        PressKey(main, Key.Enter, PhysicalKey.Enter);
        PumpFor(TimeSpan.FromMilliseconds(250));
        var opened = vm.IsDrawerOpen && drawer.IsKeyboardFocusWithin;
        PressKey(main, Key.Escape, PhysicalKey.Escape);
        PumpFor(TimeSpan.FromMilliseconds(250));
        var keyboardOk = opened && !vm.IsDrawerOpen && add.IsFocused && HasFocusRing(add);

        Step(1, "PROFILE-NAMES", "focus-ring", gearOk && deleteOk && addOk && keyboardOk,
            $"Mouse: focus returns without a rectangle to the gear={gearOk}, DELETE PROFILE={deleteOk}, " +
            $"Add after a save={addOk}; keyboard: Add keeps the rectangle={keyboardOk}", shot);
    }
}
