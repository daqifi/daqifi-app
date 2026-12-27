using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop;
using Daqifi.Desktop.View;
using Daqifi.Desktop.ViewModels;

internal static partial class HeadlessBench
{
    // #1277. The Export and Connect buttons run async commands, so each button is disabled while
    // its dialog is open and lost the focus. This drives the real buttons, commands and dialogs.
    //
    // A real window can activate inside the dialog's close, while the button is still disabled: that
    // order gives the result measured on Windows in #1277. The headless window activates later, when
    // the button is enabled again, and Avalonia then focuses it. That hides the bug, so the check
    // runs in both orders.
    private static void RunDialogFocusCheck(Window main, DaqifiViewModel shell, TextBox search)
    {
        var ok = true;
        var evidence = new List<string>();
        string? shot = null;
        // Avalonia keeps this member out of its public reference assembly.
        var activatedCallback = main.PlatformImpl!.GetType().GetProperty("Activated")
            ?? throw new MissingMemberException(main.PlatformImpl.GetType().Name, "Activated");
        foreach (var activateInClose in new[] { true, false })
        {
            var export = (Button)ByAutomationId(main, "ExportSessionButton")!;
            var exportCommand = shell.LoggedData.ExportLoggingSessionCommand;
            Check("Export with keys", export, exportCommand, false, () => export.IsFocused && Ring(export));
            if (shot is null) { Capture(main, "t1-dialog-focus-keys"); }
            Check("Export with the mouse", export, exportCommand, true, () => export.IsFocused && !Ring(export));
            shot ??= Capture(main, "t1-dialog-focus-mouse");

            // The focus stays on a control that got it while the dialog was open, and does not go to
            // a button on a page that the app left.
            Check("Focus moved to the search box", export, exportCommand, false, () => search.IsFocused, () => search.Focus());
            Window? second = null;
            // Only the app's own focus step gives the rectangle; Avalonia focuses on activation without it.
            Check("Second dialog open", export, exportCommand, false, () => !Ring(export), () => (second = new Window()).Show(main));
            second?.Close();
            PumpFor(TimeSpan.FromMilliseconds(200));
            Check("Page changed", export, exportCommand, false, () => !export.IsFocused, () => shell.SelectedIndex = LiveGraphTabIndex);

            // A firmware update pauses discovery, so this real dialog scans no port and no network.
            ConnectionManager.Instance.DeviceBeingUpdated = new ScriptedDevice(ScriptedSerial);
            try
            {
                var connect = (Button)ByAutomationId(main, "ConnectDeviceButtonLiveGraph")!;
                Check("Connect on Live Graph with keys", connect, shell.ShowConnectionDialogCommand, false,
                    () => connect.IsFocused && Ring(connect));

                // This button has its own command, so it stays enabled and Avalonia focuses it.
                shell.SelectedIndex = DevicesTabIndex;
                PumpFor(TimeSpan.FromMilliseconds(300));
                var add = (Button)ByAutomationId(main, "AddDeviceButtonEmpty")!;
                Check("Connect on Devices with keys", add, shell.ShowConnectionDialogCommand, false, () => add.IsFocused && Ring(add));
            }
            finally
            {
                ConnectionManager.Instance.DeviceBeingUpdated = null;
            }
            shell.SelectedIndex = LoggedDataTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(300));

            // A dialog can open while the user types. The text must not become selected, because the
            // next key would replace it.
            search.Focus(NavigationMethod.Tab);
            main.KeyTextInput("Kiln");
            var running = exportCommand.ExecuteAsync(shell.LoggedData.LoggingSessions[0]);
            PumpUntil(() => main.OwnedWindows.Count == 1, KeysStepTimeout);
            main.OwnedWindows.Single().Close();
            PumpUntil(() => running.IsCompleted, KeysStepTimeout);
            PumpFor(TimeSpan.FromMilliseconds(200));
            var typing = search.IsFocused && search.SelectionStart == search.SelectionEnd;
            ok &= typing;
            evidence.Add($"Dialog opened while the user typed in the search box: {(typing ? "ok" : "WRONG")} " +
                         $"(focused={search.IsFocused}, selection {search.SelectionStart}..{search.SelectionEnd})");
            shell.LoggedData.ClearSessionSearchCommand.Execute(null);
            Pump();

            // Opens the dialog with the button, runs whileOpen, closes the dialog and waits for the command.
            void Check(string name, Button opener, IAsyncRelayCommand command, bool withMouse, Func<bool> expected, Action? whileOpen = null)
            {
                var activated = (Action?)activatedCallback.GetValue(main.PlatformImpl);
                var runningAtActivation = true;
                // A handler that is there before the dialog shows runs before the one that completes
                // ShowDialog, and that is where Avalonia activates the owner.
                using var hook = Visual.IsVisibleProperty.Changed.AddClassHandler<Window>((window, e) =>
                {
                    if (!activateInClose || e.NewValue is not true || window is not (ExportDialog or ConnectionDialog)) { return; }
                    window.Closed += (_, _) =>
                    {
                        runningAtActivation = command.IsRunning;
                        activatedCallback.SetValue(main.PlatformImpl, null);
                        activated?.Invoke();
                    };
                });

                search.Focus();
                if (withMouse)
                {
                    Click(main, opener);
                }
                else
                {
                    opener.Focus(NavigationMethod.Tab);
                    PressKey(main, Key.Enter, PhysicalKey.Enter);
                }
                PumpUntil(() => main.OwnedWindows.Count == 1, KeysStepTimeout);
                var dialog = main.OwnedWindows.SingleOrDefault();
                PumpFor(TimeSpan.FromMilliseconds(100));
                // The premise: a button of the running command is disabled and has lost the focus.
                var disabled = !opener.IsEffectivelyEnabled && !opener.IsFocused;
                var premise = command.IsRunning && disabled == ReferenceEquals(opener.Command, command);
                whileOpen?.Invoke();
                Pump();

                if (whileOpen is null)
                {
                    // The press closes the window, so there is no window left to send a release to.
                    dialog?.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                }
                else
                {
                    // The focus can be in the main window, and a key goes to the focus.
                    dialog?.Close();
                }
                var closed = PumpUntil(() => !main.OwnedWindows.Contains(dialog) && !command.IsRunning, KeysStepTimeout);
                PumpFor(TimeSpan.FromMilliseconds(200));
                activatedCallback.SetValue(main.PlatformImpl, activated);

                var pass = dialog is not null && premise && runningAtActivation && closed && expected();
                ok &= pass;
                evidence.Add($"{name}, owner activated {(activateInClose ? "in" : "after")} the close: {(pass ? "ok" : "WRONG")} " +
                             $"(opened={dialog is not null}, button disabled while open={disabled}, closed={closed}, " +
                             $"command running at the activation={runningAtActivation}, button focused={opener.IsFocused} rectangle={Ring(opener)}, focus on {main.FocusManager?.GetFocusedElement()?.GetType().Name ?? "nothing"})");
            }
        }
        Step(1, "LOGGED-KEYS", "dialog-focus", ok, string.Join("; ", evidence), shot);

        static bool Ring(Control control) => control.Classes.Contains(":focus-visible");
    }
}
