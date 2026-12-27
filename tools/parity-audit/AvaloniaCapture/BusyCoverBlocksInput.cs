using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.View;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Both heads: nothing behind a busy cover takes a click or a key (#1404) ----
    //
    // During an SD import, a click on the cover and Tab + Enter behind it started IMPORT ALL and CSV.
    // This check raises each busy cover over the real pane in its real window and sends real pointer
    // and key events. It clicks the place of each button that worked before the cover came, and goes
    // through all Tab stops. Cancel must have the focus and answer Enter, Escape and the mouse, and
    // when the cover goes, the focus must come back. It records each click and stops it before the
    // command, so nothing starts. It saves no screen.
    private static void CheckBusyCover(
        string label, Window window, Control pane, Func<Control> opener, Action<bool> show, string? cancelId,
        bool isSafeToCancel = true)
    {
        var name = $"busy-cover-blocks-input {label}";
        var problems = new List<string>();
        var clicks = new List<Button>();
        Action? onClick = null;
        void Record(object? sender, RoutedEventArgs e)
        {
            if (e.Source is not Button button) { return; }
            clicks.Add(button);
            e.Handled = true; // the command does not run
            onClick?.Invoke();
        }

        void Press(Key key, PhysicalKey physical)
        {
            window.KeyPress(key, RawInputModifiers.None, physical, null);
            window.KeyRelease(key, RawInputModifiers.None, physical, null);
            Pump();
        }

        void Click(Point at)
        {
            window.MouseMove(at, RawInputModifiers.None);
            window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
            Pump();
        }

        Control? Focused() => window.FocusManager?.GetFocusedElement() as Control;
        bool IsCancel(Control? control) => cancelId is not null && control is not null
            && AutomationProperties.GetAutomationId(control) == cancelId;
        void ExpectCancel(string how)
        {
            Pump();
            if (clicks is not [var only] || !IsCancel(only))
            {
                problems.Add($"{how} pushes {(clicks.Count == 0 ? "nothing" : string.Join(", ", clicks.Select(Describe)))}, not Cancel");
            }

            clicks.Clear();
        }

        window.AddHandler(Button.ClickEvent, Record, RoutingStrategies.Bubble, handledEventsToo: true);
        try
        {
            var behind = pane.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Bounds.Width > 0)
                .Select(b => (Button: b, At: b.TranslatePoint(new Point(b.Bounds.Width / 2, b.Bounds.Height / 2), window) ?? default))
                .ToList();
            var start = opener();
            if (!start.Focus(NavigationMethod.Tab) || Focused() != start) { problems.Add($"{Describe(start)} did not take the focus"); }

            if (start is Button)
            {
                // The key that starts the work repeats while it is down. The repeat must not push Cancel,
                // also when a different key goes down and up in between.
                onClick = () => { onClick = null; show(true); };
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Pump();
                Press(Key.LeftShift, PhysicalKey.ShiftLeft);
                clicks.Clear();
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Pump();
                if (clicks.Count > 0) { problems.Add($"a held Enter pushes {string.Join(", ", clicks.Select(Describe))}"); }
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                clicks.Clear();
            }
            else
            {
                show(true); // Enter on a row runs its command, and not through a click
                Pump();
            }

            if (cancelId is not null)
            {
                if (!isSafeToCancel)
                {
                    Press(Key.Escape, PhysicalKey.Escape);
                    if (clicks.Count > 0 || Focused() is { } early && pane.IsVisualAncestorOf(early)) { problems.Add("one key can stop the work"); }
                    clicks.Clear();
                    Press(Key.Tab, PhysicalKey.Tab);
                }

                if (!IsCancel(Focused())) { problems.Add($"the focus is on {Describe(Focused())}, not on Cancel"); }
                Press(Key.Enter, PhysicalKey.Enter);
                ExpectCancel("Enter");
                if (isSafeToCancel)
                {
                    Press(Key.Escape, PhysicalKey.Escape);
                    ExpectCancel("Escape");
                }

                var cancel = pane.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => IsCancel(b) && b.IsEffectivelyVisible);
                Click(cancel?.TranslatePoint(new Point(cancel.Bounds.Width / 2, cancel.Bounds.Height / 2), window) ?? default);
                ExpectCancel("a click on Cancel");
            }

            foreach (var (button, at) in behind)
            {
                Click(at);
                if (clicks.Any(c => !IsCancel(c))) { problems.Add($"a click goes through to {Describe(button)}"); }
                clicks.Clear();
                if (button.IsEffectivelyEnabled) { problems.Add($"{Describe(button)} is on for a screen reader"); }
            }

            var reached = new List<string>();
            for (var i = 0; i < 60; i++)
            {
                Press(Key.Tab, PhysicalKey.Tab);
                if (Focused() is { } focused && pane.IsVisualAncestorOf(focused) && !IsCancel(focused)) { reached.Add(Describe(focused)); }
            }

            if (reached.Count > 0) { problems.Add($"Tab goes to {string.Join(", ", reached.Distinct())}"); }

            window.FocusManager?.Focus(null);
            show(false);
            Pump();
            foreach (var (button, _) in behind.Where(b => b.Button.IsAttachedToVisualTree() && !b.Button.IsEffectivelyEnabled))
            {
                problems.Add($"{Describe(button)} stays off after the cover");
            }

            // The focus comes back to the control that had it, when the user did not move it.
            start = opener();
            start.Focus(NavigationMethod.Tab);
            show(true);
            Pump();
            show(false);
            Pump();
            if (Focused() != start) { problems.Add($"after the cover, the focus is on {Describe(Focused())}, not on {Describe(start)}"); }
        }
        catch (Exception ex)
        {
            problems.Add(ex.ToString());
        }
        finally
        {
            window.RemoveHandler(Button.ClickEvent, Record);
            show(false);
            window.MouseMove(new Point(1, 1), RawInputModifiers.None);
            Pump();
        }

        if (problems.Count > 0) { _failed = true; }
        var cancelKeys = cancelId is null ? ""
            : isSafeToCancel ? ", and Cancel answers Enter, Escape and the mouse"
            : ", and Cancel answers Tab with Enter, and the mouse";
        Console.WriteLine(problems.Count == 0
            ? $"[OK]   {name}: no click, Tab or Enter goes behind the cover{cancelKeys}"
            : $"[FAIL] {name}: {string.Join("; ", problems.Distinct())}");
    }

    private static string Describe(Control? control) => control is null
        ? "nothing"
        : AutomationProperties.GetAutomationId(control) ?? AutomationProperties.GetName(control)
            ?? (control as ContentControl)?.Content as string ?? control.Name ?? control.GetType().Name;

    private static Button ButtonIn(Control pane, string automationId) => pane.GetVisualDescendants().OfType<Button>()
        .First(b => b.IsEffectivelyVisible && AutomationProperties.GetAutomationId(b) == automationId);

    private static List<SdCardFile> PosedLogs() => [.. Enumerable.Range(1, 8).Select(i => new SdCardFile
    {
        FileName = $"log_20261212_{i:000000}.bin", SizeInBytes = 10_752, CreatedDate = new DateTime(2026, 12, 12, 10, 24, 26),
    })];

    private static void ShowSdCardBusy(DeviceLogsViewModel logs, bool on, bool canCancel)
    {
        if (on)
        {
            logs.BusyMessage = canCancel ? "Importing log_20261212_000001.bin...\n2.1 of 2.4 MB" : "Refreshing files...";
            logs.BusyPercent = canCancel ? 88 : null;
        }

        logs.IsBusy = on; // before the percentage goes, as in EndBusy
        logs.CanCancelBusyOperation = on && canCancel;
        if (!on)
        {
            logs.BusyMessage = string.Empty;
            logs.BusyPercent = null;
        }
    }

    /// <summary>The covers of the desktop Logged Data pane. The SD card tab shows, with a device.</summary>
    private static void CheckDesktopBusyCovers(Window main, DaqifiViewModel vm, DeviceLogsViewModel logs)
    {
        logs.SdCardState = SdCardState.Ok;
        logs.DeviceFiles = [.. PosedLogs()];
        Pump();
        var sdCard = main.GetVisualDescendants().OfType<DeviceLogsView>().Single();
        CheckBusyCover("desktop SD card, import", main, sdCard, () => ButtonIn(sdCard, "ExportSdCardFileToCsvButton"),
            on => ShowSdCardBusy(logs, on, canCancel: true), "CancelSdCardOperationButton");
        CheckBusyCover("desktop SD card, refresh", main, sdCard, () => ButtonIn(sdCard, "ImportAllSdCardFilesButton"),
            on => ShowSdCardBusy(logs, on, canCancel: false), null);

        void SelectTab(bool deviceLogs)
        {
            vm.IsDeviceLogsTabSelected = deviceLogs;
            main.GetVisualDescendants().OfType<RadioButton>()
                .First(r => AutomationProperties.GetAutomationId(r) == (deviceLogs ? DeviceLogsTabId : "AppLogsTab")).IsChecked = true;
            Pump();
        }

        var sessions = Enumerable.Range(1, 6).Select(i => new LoggingSession { ID = -i, Name = $"Session {i}" }).ToList();
        foreach (var session in sessions) { vm.LoggedData.LoggingSessions.Add(session); }
        // Escape stops the import only while its cover shows.
        ShowSdCardBusy(logs, on: true, canCancel: true);
        SelectTab(deviceLogs: false);
        main.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Pump();
        if (!logs.CanCancelBusyOperation)
        {
            _failed = true;
            Console.WriteLine("[FAIL] busy-cover-blocks-input: Escape on ON THIS COMPUTER stops the import of the hidden tab");
        }

        ShowSdCardBusy(logs, on: false, canCancel: false);
        var pane = main.GetVisualDescendants().OfType<Daqifi.Desktop.View.Prototype.LoggedDataPanePrototype>().Single();
        CheckBusyCover("desktop Logged Data, load", main, pane,
            () => pane.GetVisualDescendants().OfType<ListBoxItem>().First(i => i.DataContext is LoggingSession),
            on => { vm.LoggedData.LoggedDataBusyReason = on ? "Loading Session 1" : ""; vm.LoggedData.IsLoggedDataBusy = on; }, null);
        SelectTab(deviceLogs: true);
        foreach (var session in sessions) { vm.LoggedData.LoggingSessions.Remove(session); }
        logs.DeviceFiles = [];
        Pump();
    }

    /// <summary>The covers of the two halves of the phone Logged Data page.</summary>
    private static void CheckPhoneBusyCovers(MobileMainView mobile, Window host)
    {
        Resize(host, 384, 800);
        if (!NavClick(mobile, "NavStorage")
            || mobile.FindControl<ContentControl>("SecondaryHost")?.Content is not StorageMobileView storage)
        {
            _failed = true;
            Console.WriteLine("[FAIL] busy-cover-blocks-input: no Logged Data page");
            return;
        }

        void SelectTab(string id)
        {
            var tab = storage.FindControl<RadioButton>(id)!;
            tab.IsChecked = true;
            tab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }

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
        CheckBusyCover("phone SD card, import", host, sdCard, () => ButtonIn(sdCard, "ExportSdCardFileButton"),
            on => ShowSdCardBusy(logs, on, canCancel: true), "DeviceLogsCancelButton");
        logs.DeviceFiles = [];
        device.SetConnected(false);
        logs.SelectedDevice = null!;
        logs.ConnectedDevices.Remove(device);

        SelectTab("AppLogsTab");
        var appLogs = storage.FindControl<LoggedSessionsMobileView>("AppLogsHost")!;
        var vm = (LoggedSessionsMobileViewModel)appLogs.DataContext!;
        PumpUntil(() => !vm.IsBusy);
        var before = vm.Sessions.ToList();
        ShowSessions(vm, Enumerable.Range(1, 6).Select(id => new LoggingSession { ID = id, Name = $"Session {id}", SessionStart = DateTime.UtcNow }));
        Pump();
        CheckBusyCover("phone Logged Data, export", host, appLogs,
            () => appLogs.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Focusable),
            on =>
            {
                vm.BusyMessage = on ? "Exporting Session 1… 72%" : "";
                vm.BusyPercent = on ? 72 : 0;
                vm.IsBusy = on;
                vm.CanCancelBusy = on;
            }, "LoggedSessionsCancelButton");
        ShowSessions(vm, before);
        SelectTab("DeviceLogsTab");
    }

    /// <summary>The cover of the bootloader's firmware dialog, posed over a dialog of its own.</summary>
    private static void CheckFirmwareBusyCover()
    {
        // The stub: see the "dialog-firmware-uploading" screen.
        var vm = new FirmwareDialogViewModel(
            hidDeviceName: "DAQiFi Bootloader", firmwareDownloadService: new OfflineFirmwareDownloadService());
        var dialog = new FirmwareDialog { DataContext = vm };
        Resize(dialog, FirmwareDialogSize.Width, FirmwareDialogSize.Height);
        CheckBusyCover("firmware dialog, upload", dialog, dialog,
            () => dialog.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Browse"),
            on => vm.IsFirmwareUploading = on, "FirmwareCancelUpload", isSafeToCancel: false);
        dialog.Close();
        Pump();
    }
}
