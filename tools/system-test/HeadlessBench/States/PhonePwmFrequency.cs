using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.ViewModels;

// --scripted phone-pwm-frequency: what the board gets while the user types a PWM frequency on the phone.

internal static partial class HeadlessBench
{
    /// <summary>
    /// PHONE-PWM/typing: the phone's PWM frequency box, in the phone's own Channels view, with real
    /// key input. One timer drives all PWM pins of the board, so a half-typed number changes every
    /// output that runs. Nothing may go to the board while the user types, and the finished number
    /// must go exactly once, however the user leaves the box.
    /// </summary>
    /// <remarks>
    /// <c>Done</c> is the Enter key that the keyboards of Android and iOS send for it. That a phone
    /// sends that key, and the close of the on-screen keyboard, can only be seen on a phone.
    /// </remarks>
    private static void RunPhonePwmFrequencyRow(Window main, DaqifiViewModel shell)
    {
        var device = new ScriptedDevice(ScriptedSerial);
        var pin = device.AddPwmPin(0);
        ConnectScripted(shell, device);
        try
        {
            var evidence = new List<string>();
            var ok = true;
            Action<Window, ChannelsPaneViewModel> done = (host, _) => host.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            Action<Window, ChannelsPaneViewModel> otherControl = (host, _) => ByAutomationId(host, "PwmDutyCycleSlider")!.Focus();
            foreach (var (name, before, text, leave) in new (string, int, string, Action<Window, ChannelsPaneViewModel>)[]
            {
                ("Done", 1000, "2000", done),
                ("other control", 1000, "2000", otherControl),
                ("back", 1000, "2000", (_, pane) => MobileBack(pane)),
                ("other tab", 1000, "2000", (host, _) => host.Content = null),
                // Not whole hertz: the board gets nothing, and the box shows what still applies.
                ("Done", 1000, "50,000", done),
                ("other control", 1000, "50,000", otherControl),
                ("Done", 1000, "", done),
                // Past the limit, at the limit: nothing changes, and the box must not keep the number.
                ("Done", 50000, "60000", done),
                ("other control", 50000, "60000", otherControl),
            })
            {
                device.PwmFrequencyHz = before;
                device.PwmFrequencyWrites.Clear();
                var pane = new ChannelsPaneViewModel();
                var host = new Window { Width = 360, Height = 760, Content = new ChannelsMobileView { DataContext = pane } };
                host.Show();
                PumpFor(TimeSpan.FromMilliseconds(300));
                try
                {
                    pane.OpenSettingsCommand.Execute(FindTile(pane, pin));
                    PumpFor(TimeSpan.FromMilliseconds(300));
                    var box = (TextBox)ByAutomationId(host, "PwmFrequencyInput")!;
                    Click(host, box);
                    box.SelectAll();
                    if (text.Length == 0) { host.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null); }
                    foreach (var digit in text) { host.KeyTextInput(digit.ToString()); Pump(); }
                    var typed = box.IsFocused && (box.Text ?? "") == text;
                    var whileTyping = device.PwmFrequencyWrites.ToList();
                    if (name == "Done" && text == "2000") { Capture(host, "phone-pwm-typed"); }

                    leave(host, pane);
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    int[] expected = text == "2000" ? [2000] : [];
                    var shows = text == "2000" || (box.Text == $"{before}" && !DataValidationErrors.GetHasErrors(box));
                    ok &= typed && whileTyping.Count == 0 && device.PwmFrequencyWrites.SequenceEqual(expected) && shows;
                    evidence.Add($"{name} after \"{text}\": typed={typed}, sent while typing=[{string.Join(", ", whileTyping)}], " +
                                 $"sent in all=[{string.Join(", ", device.PwmFrequencyWrites)}] (expected [{string.Join(", ", expected)}])" +
                                 (text == "2000" ? "" : $", then the box shows \"{box.Text}\" (must be {before}), error={DataValidationErrors.GetHasErrors(box)}"));
                }
                finally
                {
                    host.Close();
                    pane.Dispose();
                    Pump();
                }
            }

            Step(1, "PHONE-PWM", "typing", ok, string.Join("; ", evidence), null);
        }
        finally
        {
            EndScriptedRow(shell, "PHONE-PWM", device);
        }

        // What MobileBackNavigation, which is internal, does for the Back gesture of Android.
        static void MobileBack(ChannelsPaneViewModel pane) => pane.CloseSettingsCommand.Execute(null);
    }
}
