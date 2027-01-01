using System.Net;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.View.Dialogs;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Both heads: a yes/no question holds the keyboard and the mouse, and its safe answer is first (#1425) ----
    //
    // This check focuses the button that asks each question, opens the question with a real Enter and sends
    // real keys and clicks. The held Enter must not answer. Cancel must have the focus, and Enter and
    // Escape must answer no. No click and no Tab stop goes behind the question. After the answer, the
    // focus must be on the button that asked. The yes answer must work with Tab and Enter, but it is
    // stopped before its command, so nothing is deleted. It saves no screen.
    private static void CheckQuestion(
        string label, Window window, Control pane, Func<Button> opener, Func<bool> isOpen, Action cancel,
        Action? pose = null, bool coversPane = true)
    {
        var name = $"question-holds-input {label}";
        var problems = new List<string>();
        var clicks = new List<Button>();
        Button? start = null, no = null, yes = null;

        void OnClick(object? sender, RoutedEventArgs e)
        {
            if (e.Source is not Button button) { return; }
            clicks.Add(button);
            if (button == start && !isOpen())
            {
                if (pose is null) { return; } // its command asks the question
                pose();
                e.Handled = true;
            }
            else if (button != no && (button.Focusable || !isOpen())) { e.Handled = true; } // no command runs
        }

        void Down(Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            window.KeyPress(key, modifiers, physical, null);
            Pump();
        }

        void Press(Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            Down(key, physical, modifiers);
            window.KeyRelease(key, modifiers, physical, null);
            Pump();
        }

        void Click(Point at) => ClickAt(window, at);

        Control? Focused() => window.FocusManager?.GetFocusedElement() as Control;
        List<Button> Usable() => [.. pane.GetVisualDescendants().OfType<Button>()
            .Where(b => b is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, Focusable: true, Bounds.Width: > 0 })];
        Point Middle(Button b) => MiddleOf(window, b);
        void Ask()
        {
            cancel();
            Pump();
            start = opener();
            start.Focus(NavigationMethod.Tab);
            Pump();
            if (Focused() != start) { problems.Add($"{Describe(start)} did not take the focus"); }
            Press(Key.Enter, PhysicalKey.Enter);
            if (!isOpen()) { throw new InvalidOperationException($"Enter on {Describe(start)} asked nothing"); }
            clicks.Clear();
        }

        void ExpectNo(string how)
        {
            if (isOpen() || clicks.Any(c => c == yes)) { problems.Add($"{how} does not answer no"); }
            clicks.Clear();
            PumpUntilShort(() => Focused() == start);
            if (Focused() != start) { problems.Add($"after {how}, the focus is on {Describe(Focused())}, not on {Describe(start)}"); }
        }

        window.AddHandler(Button.ClickEvent, OnClick, RoutingStrategies.Bubble, handledEventsToo: true);
        try
        {
            cancel();
            Pump();
            start = opener();
            start.BringIntoView();
            Pump();
            var behind = Usable().Select(b => (Button: b, At: Middle(b))).ToList();
            start.Focus(NavigationMethod.Tab);
            Down(Key.Enter, PhysicalKey.Enter);
            if (!isOpen()) { throw new InvalidOperationException($"Enter on {Describe(start)} asked nothing"); }
            var answers = Usable().Where(b => behind.All(x => x.Button != b)).ToList();
            no = answers.Single(b => string.Equals(b.Content as string, "cancel", StringComparison.OrdinalIgnoreCase));
            yes = answers.Single(b => b != no);
            clicks.Clear();
            for (var i = 0; i < 3 && isOpen(); i++) { Down(Key.Enter, PhysicalKey.Enter); }
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Pump();
            if (clicks.Contains(yes)) { problems.Add("a held Enter answers yes"); }
            if (!isOpen()) { problems.Add("a held Enter answers no before the user can read the question"); }

            Ask();
            if (Focused() != no) { problems.Add($"the focus is on {Describe(Focused())}, not on Cancel"); }
            Press(Key.Enter, PhysicalKey.Enter);
            ExpectNo("Enter");

            Ask();
            for (var i = 0; i < 4; i++) { Down(Key.Enter, PhysicalKey.Enter); }
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            if (isOpen()) { problems.Add("a held Enter on Cancel asks again"); }

            Ask();
            Press(Key.Escape, PhysicalKey.Escape);
            ExpectNo("Escape");

            Ask();
            Click(Middle(no));
            ExpectNo("a click on Cancel");

            Ask();
            for (var i = 0; i < 5 && Focused() != yes; i++) { Press(Key.Tab, PhysicalKey.Tab); }
            Press(Key.Enter, PhysicalKey.Enter);
            if (clicks is not [var only] || only != yes) { problems.Add("Tab and Enter do not reach the yes answer"); }

            Ask();
            if (coversPane)
            {
                foreach (var (button, _) in behind.Where(b => b.Button.IsEffectivelyEnabled))
                {
                    problems.Add($"{Describe(button)} is on for a screen reader");
                }
            }

            foreach (var from in coversPane ? new[] { no, yes } : [])
            {
                foreach (var modifiers in new[] { RawInputModifiers.None, RawInputModifiers.Shift })
                {
                    from.Focus(NavigationMethod.Tab);
                    Press(Key.Tab, PhysicalKey.Tab, modifiers);
                    if (Focused() != (from == no ? yes : no))
                    {
                        problems.Add($"{(modifiers == RawInputModifiers.Shift ? "Shift+Tab" : "Tab")} from {Describe(from)} goes to {Describe(Focused())}");
                    }
                }
            }

            foreach (var (button, at) in coversPane ? behind : [])
            {
                if (!isOpen()) { Ask(); }
                clicks.Clear();
                Click(at);
                foreach (var click in clicks.Where(c => c != no && c != yes && c.Focusable)) { problems.Add($"a click goes through to {Describe(click)}"); }
            }
        }
        catch (Exception ex)
        {
            problems.Add(ex.ToString());
        }
        finally
        {
            window.RemoveHandler(Button.ClickEvent, OnClick);
            cancel();
            window.MouseMove(new Point(1, 1), RawInputModifiers.None);
            Pump();
        }

        if (problems.Count > 0) { _failed = true; }
        Console.WriteLine(problems.Count == 0
            ? $"[OK]   {name}: Cancel is first, and no key or click goes behind the question"
            : $"[FAIL] {name}: {string.Join("; ", problems.Distinct())}");
    }

    private static Point MiddleOf(Window window, Control control) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window) ?? default;

    private static void ClickAt(Window window, Point at)
    {
        window.MouseMove(at, RawInputModifiers.None);
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
        Pump();
    }

    /// <summary>
    /// The bottom bar of the phone, and the strip above Logged Data, stay on while a pane asks. A tap on
    /// another tab must answer no: the user cannot see the question there, and must not find it later.
    /// </summary>
    private static void CheckTabAnswersNo(string label, Window window, Action ask, Func<bool> isOpen, Action goBack, params Control[] tabs)
    {
        var problems = new List<string>();
        foreach (var tab in tabs)
        {
            goBack();
            ask();
            Pump();
            if (!isOpen()) { throw new InvalidOperationException($"{label}: nothing asked"); }
            ClickAt(window, MiddleOf(window, tab));
            if (isOpen()) { problems.Add($"still open after a tap on {tab.Name}"); }
            goBack();
            if (isOpen()) { problems.Add($"open again after a tap on {tab.Name} and the way back"); }
        }

        if (problems.Count > 0) { _failed = true; }
        Console.WriteLine($"{(problems.Count == 0 ? "[OK]  " : "[FAIL]")} question-holds-input {label}, other tab: "
            + (problems.Count == 0 ? "a tap answers no" : string.Join("; ", problems)));
    }

    /// <summary>The answer of a question goes on in a later turn, so a control can come on a bit later.</summary>
    private static void PumpUntilShort(Func<bool> condition)
    {
        for (var i = 0; i < 20 && !condition(); i++)
        {
            Pump();
            Thread.Sleep(5);
        }
    }

    private static Button ButtonFor(Control pane, ICommand command) => pane.GetVisualDescendants().OfType<Button>()
        .First(b => b.IsEffectivelyVisible && b.Command == command);

    private static void CheckOverlayQuestion(
        string label, Window window, Control pane, Func<Button> opener, ConfirmOverlayViewModel overlay, Action? pose = null) =>
        CheckQuestion(label, window, pane, opener, () => overlay.IsOpen, overlay.Cancel, pose);

    private static void CheckDesktopQuestions(Window? main)
    {
        if (main?.DataContext is not DaqifiViewModel vm) { throw new InvalidOperationException("no DaqifiViewModel"); }

        T PaneOn<T>(int tab) where T : Control
        {
            vm.SelectedIndex = tab;
            Pump();
            return main.GetVisualDescendants().OfType<T>().Single();
        }

        Resize(main, DesktopSize.Width, DesktopSize.Height);
        var logged = PaneOn<Daqifi.Desktop.View.Prototype.LoggedDataPanePrototype>(1);
        void SelectTab(string id)
        {
            vm.IsDeviceLogsTabSelected = id == DeviceLogsTabId;
            main.GetVisualDescendants().OfType<RadioButton>().First(r => AutomationProperties.GetAutomationId(r) == id).IsChecked = true;
            Pump();
        }

        SelectTab("AppLogsTab");
        var sessions = Enumerable.Range(1, 6).Select(i => new LoggingSession { ID = -i, Name = $"Session {i}" }).ToList();
        foreach (var session in sessions) { vm.LoggedData.LoggingSessions.Add(session); }
        Pump();
        CheckOverlayQuestion("desktop Logged Data, delete a session", main, logged,
            () => ButtonIn(logged, "DeleteSessionButton"), vm.ConfirmOverlay);
        CheckOverlayQuestion("desktop Logged Data, delete all", main, logged,
            () => ButtonFor(logged, vm.LoggedData.DeleteAllLoggingSessionCommand), vm.ConfirmOverlay);
        foreach (var session in sessions) { vm.LoggedData.LoggingSessions.Remove(session); }

        SelectTab(DeviceLogsTabId);
        var logs = vm.DeviceLogsViewModel;
        var device = new PosedSerialDevice();
        logs.ConnectedDevices.Add(device);
        logs.SelectedDevice = device;
        device.SetConnected(true);
        logs.SdCardState = SdCardState.Ok;
        logs.DeviceFiles = [.. PosedLogs()];
        Pump();
        CheckOverlayQuestion("desktop SD card, delete a log", main, logged,
            () => ButtonIn(logged, "DeleteSdCardFileButton"), vm.ConfirmOverlay);
        logs.DeviceFiles = [];
        device.SetConnected(false);
        logs.SelectedDevice = null!;
        logs.ConnectedDevices.Remove(device);
        SelectTab("AppLogsTab");

        for (var tab = 0; tab < 5; tab++)
        {
            vm.SelectedIndex = tab;
            Pump();
            if (main.GetVisualDescendants().OfType<Daqifi.Desktop.View.ProfilesPane>().SingleOrDefault() is { } profiles)
            {
                var profilesVm = (ProfilesPaneViewModel)profiles.DataContext!;
                WithProfile(profilesVm, profile =>
                {
                    CheckOverlayQuestion("desktop Profiles, switch", main, profiles,
                        () => ButtonIn(profiles, "ProfileSettingsButton"), profilesVm.ConfirmOverlay,
                        () => _ = profilesVm.ConfirmOverlay.ShowAsync("Switch profile?", "'A' is currently active. Switch to 'B'?", "SWITCH"));
                    profilesVm.SelectedProfile = profile;
                    profilesVm.IsDrawerOpen = true;
                    Pump();
                    CheckOverlayQuestion("desktop Profiles, delete", main, profiles,
                        () => ButtonIn(profiles, "DeleteProfileButton"), profilesVm.ConfirmOverlay);
                });
            }

            if (main.GetVisualDescendants().OfType<Daqifi.Desktop.View.Prototype.DevicesPanePrototype>().SingleOrDefault() is { } devices)
            {
                CheckOverlayQuestion("desktop Devices, firmware update", main, devices,
                    () => ButtonFor(devices, ((DevicesPaneViewModel)devices.DataContext!).AddDeviceCommand), vm.Firmware.FirmwareUpdateConfirm,
                    () => _ = vm.Firmware.FirmwareUpdateConfirm.ShowAsync("Update the firmware?", "Do not remove the power.", "UPDATE", true));
            }
        }

        CheckDialogQuestion("desktop, quit during a recording", "Quit DAQiFi?", MessageBoxImage.Warning, "Stop and Quit");
        CheckDialogQuestion("desktop, install an update", "Install the update?", MessageBoxImage.Question, null);
        CheckDialogQuestion("desktop, disconnect during a log", DisconnectDuringCardLogQuestion.Title, MessageBoxImage.Warning, null,
            choice: true);
    }

    /// <summary>A question in a window of its own. The main window is off while it shows.</summary>
    private static void CheckDialogQuestion(string label, string title, MessageBoxImage icon, string? okLabel, bool choice = false)
    {
        var problems = new List<string>();
        foreach (var (key, physical) in new[] { (Key.Enter, PhysicalKey.Enter), (Key.Escape, PhysicalKey.Escape) })
        {
            var dialog = choice
                ? new MessageDialog(DisconnectDuringCardLogQuestion.Text("Nyquist 1"), title, MessageBoxButton.YesNoCancel, icon,
                    yesLabel: DisconnectDuringCardLogQuestion.Keep, noLabel: DisconnectDuringCardLogQuestion.Stop)
                : new MessageDialog("A recording is in progress.", title, MessageBoxButton.OKCancel, icon, okLabel);
            Button? clicked = null;
            dialog.AddHandler(Button.ClickEvent, (_, e) => clicked = e.Source as Button);
            dialog.Show();
            Pump();
            problems.AddRange(dialog.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && (b.TranslatePoint(default, dialog)?.X < 0 || b.DesiredSize.Width > b.Bounds.Width + 0.5))
                .Select(b => $"{Describe(b)} is cut"));
            dialog.KeyPress(key, RawInputModifiers.None, physical, null);
            Pump();
            if (clicked?.Name != "CancelButton") { problems.Add($"{key} pushes {Describe(clicked)}, not Cancel"); }
            if (dialog.IsVisible) { dialog.Close(); }
            Pump();
        }

        if (problems.Count > 0) { _failed = true; }
        Console.WriteLine($"{(problems.Count == 0 ? "[OK]  " : "[FAIL]")} question-holds-input {label}: "
            + (problems.Count == 0 ? "Enter and Escape push Cancel" : string.Join("; ", problems)));
    }

    private static void WithProfile(ProfilesPaneViewModel vm, Action<Profile> check)
    {
        var profile = new Profile
        {
            Name = "Bench test", ProfileId = Guid.NewGuid(),
            Devices = [new ProfileDevice { DeviceName = SeedDeviceName, DeviceSerialNo = SeedSerialNumber, Channels = [] }],
        };
        LoggingManager.Instance.SubscribeProfile(profile);
        Pump();
        try
        {
            check(profile);
        }
        finally
        {
            vm.SelectedProfile = null;
            vm.IsDrawerOpen = false;
            LoggingManager.Instance.UnsubscribeProfile(profile);
            Pump();
        }
    }

    // The longest name that a board accepts.
    private static readonly TakeOverQuestion LongTakeOver =
        new(OtherProgramUse.Known, $"{new string('W', FriendlyNameRule.MaxLength)} (192.168.100.200)");

    private static void AskToTakeOver(ConfirmOverlayViewModel overlay) =>
        _ = overlay.ShowAsync(TakeOverQuestion.Title, new TakeOverQuestion(OtherProgramUse.Known, "Kiln rig (192.168.1.30)").Text, "TAKE OVER", true);

    /// <remarks>Before SdCardOutcomeShows.cs: that check leaves a delete that never ends, for its failure
    /// dialog stays open on the desktop window, so DELETE is off after it. A phone has no such dialog.</remarks>
    private static void CheckPhoneQuestions(MobileMainView mobile, Window host)
    {
        var size = host.ClientSize;
        Resize(host, 384, 800);
        if (!NavClick(mobile, "NavStorage")
            || mobile.FindControl<ContentControl>("SecondaryHost")?.Content is not StorageMobileView storage)
        {
            _failed = true;
            Console.WriteLine("[FAIL] question-holds-input: no Logged Data page");
            return;
        }

        void SelectTab(string id)
        {
            var tab = storage.FindControl<RadioButton>(id)!;
            tab.IsChecked = true;
            tab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }

        SelectTab("AppLogsTab");
        var appLogs = storage.FindControl<LoggedSessionsMobileView>("AppLogsHost")!;
        var vm = (LoggedSessionsMobileViewModel)appLogs.DataContext!;
        PumpUntil(() => !vm.IsBusy);
        var before = vm.Sessions.ToList();
        ShowSessions(vm, Enumerable.Range(1, 6).Select(id => new LoggingSession { ID = id, Name = $"Session {id}", SessionStart = DateTime.UtcNow }));
        CheckOverlayQuestion("phone Logged Data, delete a session", host, appLogs,
            () => ButtonFor(appLogs, vm.DeleteSessionCommand), vm.ConfirmOverlay);
        CheckOverlayQuestion("phone Logged Data, delete all", host, appLogs,
            () => ButtonFor(appLogs, vm.DeleteAllCommand), vm.ConfirmOverlay);
        var nav = new[] { "NavStream", "NavStorage", "NavChannels", "NavProfiles" }.Select(n => mobile.FindControl<Button>(n)!).ToList();
        void Pose(ConfirmOverlayViewModel overlay) => _ = overlay.ShowAsync("Delete?", "This cannot be undone.", "DELETE", true);
        CheckTabAnswersNo("phone Logged Data", host, () => Pose(vm.ConfirmOverlay), () => vm.ConfirmOverlay.IsOpen,
            () => { NavClick(mobile, "NavStorage"); SelectTab("AppLogsTab"); },
            [nav[0], nav[2], nav[3], storage.FindControl<RadioButton>("DeviceLogsTab")!]);
        ShowSessions(vm, before);

        SelectTab("DeviceLogsTab");
        var sdCard = (DeviceLogsMobileView)storage.FindControl<ContentControl>("DeviceLogsHost")!.Content!;
        var logs = (DeviceLogsViewModel)sdCard.DataContext!;
        var device = new PosedSerialDevice();
        logs.ConnectedDevices.Add(device);
        logs.SelectedDevice = device;
        device.SetConnected(true);
        logs.SdCardState = SdCardState.Ok;
        logs.DeviceFiles = [.. PosedLogs()];
        Pump();
        CheckOverlayQuestion("phone SD card, delete a log", host, sdCard,
            () => ButtonIn(sdCard, "DeleteSdCardFileButton"), logs.ConfirmOverlay);
        CheckTabAnswersNo("phone SD card", host, () => ButtonIn(sdCard, "DeleteSdCardFileButton").Command!.Execute(logs.DeviceFiles[0]),
            () => logs.ConfirmOverlay.IsOpen, () => { NavClick(mobile, "NavStorage"); SelectTab("DeviceLogsTab"); },
            [nav[0], nav[2], nav[3], storage.FindControl<RadioButton>("AppLogsTab")!]);
        logs.DeviceFiles = [];
        device.SetConnected(false);
        logs.SelectedDevice = null!;
        logs.ConnectedDevices.Remove(device);

        NavClick(mobile, "NavProfiles");
        var profiles = (ProfilesMobileView)mobile.FindControl<ContentControl>("SecondaryHost")!.Content!;
        var profilesVm = (ProfilesPaneViewModel)profiles.DataContext!;
        WithProfile(profilesVm, profile =>
        {
            CheckOverlayQuestion("phone Profiles, switch", host, profiles,
                () => ButtonIn(profiles, "ActivateProfileRowButton"), profilesVm.ConfirmOverlay,
                () => _ = profilesVm.ConfirmOverlay.ShowAsync("Switch profile?", "'A' is currently active. Switch to 'B'?", "SWITCH"));
            profilesVm.SelectedProfile = profile;
            profilesVm.IsDrawerOpen = true;
            Pump();
            CheckOverlayQuestion("phone Profiles, delete", host, profiles,
                () => ButtonIn(profiles, "DeleteProfileButton"), profilesVm.ConfirmOverlay);
            CheckTabAnswersNo("phone Profiles", host, () => Pose(profilesVm.ConfirmOverlay), () => profilesVm.ConfirmOverlay.IsOpen,
                () => NavClick(mobile, "NavProfiles"), [nav[0], nav[1], nav[2]]);
        });

        var shell = (MobileShellViewModel)mobile.FindControl<MobileShellView>("StreamView")!.DataContext!;
        var sheet = new MobileDeviceSheetViewModel(shell, new DaqifiStreamingDevice(IPAddress.Parse("192.168.1.30"), 9760, "Nyquist 1"));
        NavClick(mobile, "NavStream");
        shell.DeviceSheet = sheet;
        Pump();
        var sheetView = mobile.GetVisualDescendants().OfType<DeviceMobileView>().Single();
        CheckQuestion("phone Device sheet, reboot", host, sheetView, () => ButtonFor(sheetView, sheet.RebootCommand),
            () => sheet.IsRebootConfirmationShown, () => sheet.IsRebootConfirmationShown = false, coversPane: false);
        CheckTabAnswersNo("phone Device sheet", host, () => sheet.IsRebootConfirmationShown = true, () => sheet.IsRebootConfirmationShown,
            () => NavClick(mobile, "NavStream"), [nav[1], nav[2], nav[3]]);
        shell.DeviceSheet = null;
        sheet.Dispose();
        Pump();
        // This one covers the bars and each tab too, because a connect goes on after a tap on a tab.
        CheckOverlayQuestion("phone, take over a board", host, mobile, () => ButtonFor(mobile, shell.ScanCommand),
            shell.TakeOverQuestionOverlay, () => AskToTakeOver(shell.TakeOverQuestionOverlay));
        CheckConfirmQuestionFits("take over", mobile, shell.TakeOverQuestionOverlay, host,
            (TakeOverQuestion.Title, LongTakeOver.TextBeside(
                [new Daqifi.Desktop.Device.SerialDevice.SerialStreamingDevice("COM1") { FriendlyName = new string('W', FriendlyNameRule.MaxLength), IsStreaming = true }]),
                "TAKE OVER", true));
        CheckDisconnectChoiceFits(mobile, shell.TakeOverQuestionOverlay, host);
        CheckTakeOverNamesTheBoard(mobile, shell); // TakeOverNamesTheBoard.cs
        NavClick(mobile, "NavStorage"); // the checks after this one start on the SD card page
        SelectTab("DeviceLogsTab");
        Resize(host, (int)size.Width, (int)size.Height);
    }
}
