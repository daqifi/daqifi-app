using System.Collections.ObjectModel;
using System.Net;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.View;
using Daqifi.Desktop.View.Dialogs;
using Daqifi.Desktop.ViewModels;

internal static partial class HeadlessBench
{
    // #1306, #1317. Return and Escape in the real connect dialog and message boxes, with real key events.
    // Only the connect itself is replaced, through the view model's own test seam, and discovery
    // never starts, so nothing here opens a port or a socket.
    private static void RunDialogKeysCheck(Window main)
    {
        var failures = new List<string>();
        var checks = 0;
        void Expect(bool pass, string what)
        {
            checks++;
            if (!pass) { failures.Add(what); }
        }

        // A firmware update pauses the discovery that a connect stops and starts again.
        ConnectionManager.Instance.DeviceBeingUpdated = new ScriptedDevice(ScriptedSerial);
        string? shot = null;
        try
        {
            string[] tabs = ["WiFi", "Manual WiFi", "USB", "Manual USB", "Firmware"];
            const int firmware = 4;
            for (var tab = 0; tab < tabs.Length; tab++)
            {
                // Where the focus is: nowhere (the dialog just opened), on the tab the user clicked,
                // or in the tab's list or text box.
                foreach (var focus in new[] { "nothing", "tab header", "content" })
                {
                    var name = $"{tabs[tab]}, focus on {focus}";
                    using var rig = new ConnectRig(main, tab, focus);
                    rig.Press(Key.Enter, PhysicalKey.Enter);
                    if (tab == firmware)
                    {
                        Expect(rig.Vm.ConnectHidCommand.CanExecute(rig.Vm.SelectedHidDevices), $"{name}: OPEN FIRMWARE is not enabled, so Return proves nothing");
                        Expect(rig.Connects == 0 && !rig.Vm.IsCommandRunning && rig.Dialog.OwnedWindows.Count == 0, $"{name}: Return started something");
                        rig.Press(Key.Escape, PhysicalKey.Escape);
                        Expect(rig.Closed, $"{name}: Escape did not close");
                        continue;
                    }

                    Expect(PumpUntil(() => rig.Connects == 1, KeysStepTimeout), $"{name}: Return started {rig.Connects} connects");
                    shot ??= Capture(rig.Dialog, "t1-connect-return");
                    rig.Press(Key.Enter, PhysicalKey.Enter);
                    rig.Press(Key.Escape, PhysicalKey.Escape);
                    Expect(!rig.Closed, $"{name}: Escape closed the dialog during a connect");
                    // Each tab has its own command, so the other tabs' buttons stay enabled.
                    for (var other = 0; other < tabs.Length && !rig.Closed; other++)
                    {
                        rig.Vm.SelectedTabIndex = other;
                        Pump();
                        rig.Press(Key.Enter, PhysicalKey.Enter);
                        rig.VisibleButton().Focus();
                        rig.Press(Key.Enter, PhysicalKey.Enter);
                    }
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    Expect(rig.Connects == 1 && !rig.Vm.ConnectHidCommand.IsRunning, $"{name}: Return during a connect started another ({rig.Connects})");
                    rig.Finish();
                    Expect(PumpUntil(() => rig.Closed, KeysStepTimeout) && rig.Connects == 1, $"{name}: the connect did not close the dialog");
                }

                using (var escape = new ConnectRig(main, tab, "content"))
                {
                    escape.Press(Key.Escape, PhysicalKey.Escape);
                    Expect(escape.Closed && escape.Connects == 0, $"{tabs[tab]}: Escape did not close");
                }

                if (tab == firmware) { continue; }
                using (var empty = new ConnectRig(main, tab, "nothing", withDevice: false))
                {
                    empty.Press(Key.Enter, PhysicalKey.Enter);
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    Expect(empty.Connects == 0 && !empty.Closed, $"{tabs[tab]}: Return with nothing to connect did something");
                    if (tabs[tab].StartsWith("Manual", StringComparison.Ordinal))
                    {
                        ExpectEmptyBoxMessage(empty, $"{tabs[tab]}: Return with an empty box");
                    }
                }
                if (tabs[tab].StartsWith("Manual", StringComparison.Ordinal))
                {
                    using var click = new ConnectRig(main, tab, "nothing", withDevice: false);
                    Click(click.Dialog, click.VisibleButton());
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    Expect(click.Connects == 0 && !click.Closed, $"{tabs[tab]}: Connect with an empty box did something");
                    ExpectEmptyBoxMessage(click, $"{tabs[tab]}: Connect with an empty box");
                    Capture(click.Dialog, $"t1-connect-manual-{(tab == 1 ? "wifi" : "usb")}");
                }
                using (var button = new ConnectRig(main, tab, "content"))
                {
                    button.VisibleButton().Focus();
                    button.Press(Key.Enter, PhysicalKey.Enter);
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    Expect(button.Connects == 1, $"{tabs[tab]}: Return on the focused Connect button started {button.Connects} connects");
                    button.Finish();
                    PumpUntil(() => button.Closed, KeysStepTimeout);
                }
            }
        }
        finally
        {
            ConnectionManager.Instance.DeviceBeingUpdated = null;
        }

        foreach (var (key, physical) in new[] { (Key.Enter, PhysicalKey.Enter), (Key.Escape, PhysicalKey.Escape) })
        {
            var choice = new MessageDialog("Text", "Title", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, yesLabel: "Keep", noLabel: "Stop");
            var answer = Answer(choice, key, physical);
            Expect(answer == MessageBoxResult.Cancel, $"message box with named choices: {key} gave {answer?.ToString() ?? "nothing"}");
        }
        // Null: the box stays open.
        foreach (var (button, action, enter, escape) in new (MessageBoxButton, string?, MessageBoxResult?, MessageBoxResult?)[]
                 {
                     (MessageBoxButton.OK, null, MessageBoxResult.OK, MessageBoxResult.OK),
                     (MessageBoxButton.OK, "Open", MessageBoxResult.Yes, MessageBoxResult.OK),
                     (MessageBoxButton.OKCancel, null, MessageBoxResult.Cancel, MessageBoxResult.Cancel),
                     (MessageBoxButton.YesNo, null, MessageBoxResult.Yes, null),
                     (MessageBoxButton.YesNoCancel, null, MessageBoxResult.Yes, MessageBoxResult.Cancel),
                 })
        {
            var name = $"message box {button}{(action is null ? "" : " with an action")}";
            MessageDialog Box() => new("Text", "Title", button, MessageBoxImage.Information, actionLabel: action);
            var onEnter = Answer(Box(), Key.Enter, PhysicalKey.Enter);
            var onEscape = Answer(Box(), Key.Escape, PhysicalKey.Escape);
            Expect(onEnter == enter, $"{name}: Return gave {onEnter?.ToString() ?? "nothing"}");
            Expect(onEscape == escape, $"{name}: Escape gave {onEscape?.ToString() ?? "nothing"}");
        }
        foreach (var (key, physical) in new[] { (Key.Enter, PhysicalKey.Enter), (Key.Escape, PhysicalKey.Escape) })
        {
            // The text can be selected, so the focus can be in it.
            foreach (var inText in new[] { false, true })
            {
                Expect(Answer(new ErrorDialog { DataContext = new ErrorDialogViewModel("Text") }, key, physical, inText) is not null,
                    $"error dialog: {key} did not close (focus in the text={inText})");
                Expect(Answer(new SuccessDialog { DataContext = new SuccessDialogViewModel("Text") }, key, physical, inText) is not null,
                    $"success dialog: {key} did not close (focus in the text={inText})");
            }
        }

        Step(1, "EXPORT-FAIL", "dialog-keys", failures.Count == 0,
            $"{checks} checks of Return and Escape in the connect dialog and the message boxes: " +
            (failures.Count == 0 ? "all passed" : string.Join("; ", failures)), shot);

        // #1317. The message shows, the box has the focus, and only the outer frame shows it.
        void ExpectEmptyBoxMessage(ConnectRig rig, string name)
        {
            var error = rig.Vm.SelectedTabIndex == 1 ? rig.Vm.ManualWifiError : rig.Vm.ManualPortError;
            Expect(error?.StartsWith("Enter the ", StringComparison.Ordinal) == true
                   && rig.Dialog.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == error),
                $"{name}: no message shows");
            var box = rig.Dialog.GetVisualDescendants().OfType<TextBox>().Single(b => b.IsEffectivelyVisible);
            Expect(box.IsFocused, $"{name}: the box does not have the focus");
            var inner = box.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement");
            var outer = box.FindAncestorOfType<Border>();
            Expect(inner.BorderThickness == default && inner.Background is ISolidColorBrush { Color.A: 0 },
                $"{name}: the box draws a second frame ({inner.BorderThickness}, {inner.Background})");
            Expect(Equals((outer?.BorderBrush as ISolidColorBrush)?.Color, Color.Parse("#119EDA")),
                $"{name}: the frame is not blue ({outer?.BorderBrush})");
        }

        // The answer the key gave, or null when the box stays open.
        MessageBoxResult? Answer(Window box, Key key, PhysicalKey physical, bool focusText = false)
        {
            var answer = box.ShowDialog<MessageBoxResult>(main);
            Pump();
            if (focusText) { box.GetVisualDescendants().OfType<TextBox>().First().Focus(); }
            box.KeyPress(key, RawInputModifiers.None, physical, null);
            Pump();
            if (answer.IsCompleted) { return answer.Result; }
            box.Close();
            Pump();
            return null;
        }
    }

    /// <summary>
    /// The real connect dialog on one tab, with one device to connect on each tab. With
    /// <c>realDevice</c>, only that one, and the connect is the real one too.
    /// </summary>
    private sealed class ConnectRig : IDisposable
    {
        private readonly TaskCompletionSource _finish = new();

        public ConnectRig(Window main, int tab, string focus, bool withDevice = true, DaqifiStreamingDevice? realDevice = null)
        {
            Vm = new ConnectionDialogViewModel
            {
                ManualIpAddress = withDevice ? "192.0.2.1" : "",
                ManualPortName = withDevice ? "COM-TEST" : "",
            };
            if (realDevice is null)
            {
                Set("_connectDevice", async (IStreamingDevice device) =>
                {
                    Connects++;
                    await _finish.Task;
                    return new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Connected);
                });
            }
            Set("_isPortAvailable", (string _) => true);
            Set("_watcher", null);
            var bootloader = new HeldBootloader("test-hid-path", "Test bootloader");
            Set("_emptyHidDevices", new ReadOnlyObservableCollection<HeldBootloader>([bootloader]));

            Dialog = new ConnectionDialog { DataContext = Vm };
            Dialog.Closed += (_, _) => Closed = true;
            Dialog.Show(main);
            if (withDevice)
            {
                var wifi = realDevice ?? new DaqifiStreamingDevice(IPAddress.Parse("192.0.2.1"), 9760, "Nq1");
                var usb = new SerialStreamingDevice("COM-TEST");
                Vm.AvailableWiFiDevices.Add(wifi);
                Vm.SelectedWiFiDevices.Add(wifi);
                Vm.AvailableSerialDevices.Add(usb);
                Vm.SelectedSerialDevices.Add(usb);
                Vm.SelectedHidDevices.Add(bootloader);
            }
            Vm.SelectedTabIndex = tab;
            PumpFor(TimeSpan.FromMilliseconds(100));

            var header = Dialog.GetVisualDescendants().OfType<TabItem>().ElementAt(tab);
            if (focus == "tab header") { Click(Dialog, header); }
            else if (focus == "content")
            {
                Dialog.GetVisualDescendants().OfType<Control>()
                    .First(c => c is ListBoxItem or TextBox && c.IsEffectivelyVisible).Focus();
            }
            Pump();
        }

        public ConnectionDialogViewModel Vm { get; }
        public ConnectionDialog Dialog { get; }
        public int Connects { get; private set; }
        public bool Closed { get; private set; }

        /// <summary>The button of the tab that shows.</summary>
        public Button VisibleButton() => Dialog.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Content is "Connect" or "Open firmware");

        public void Press(Key key, PhysicalKey physical)
        {
            // The press can close the window, so there is no window left to send a release to.
            if (!Closed) { Dialog.KeyPress(key, RawInputModifiers.None, physical, null); }
            Pump();
        }

        public void Finish() => _finish.SetResult();

        public void Dispose()
        {
            _finish.TrySetResult();
            PumpFor(TimeSpan.FromMilliseconds(50));
            if (!Closed) { Dialog.Close(); }
            Pump();
        }

        private void Set(string field, object? value) =>
            (typeof(ConnectionDialogViewModel).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingFieldException(nameof(ConnectionDialogViewModel), field)).SetValue(Vm, value);
    }
}
