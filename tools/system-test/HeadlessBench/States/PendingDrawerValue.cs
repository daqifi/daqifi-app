using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.ViewModels;

// --scripted pending-drawer-value: a rate or a PWM duty that the drawer has not written yet when it goes away.

internal static partial class HeadlessBench
{
    /// <summary>Longer than the 500 ms that the FREQUENCY and DUTY CYCLE bindings wait.</summary>
    private static readonly TimeSpan PastDrawerDelay = TimeSpan.FromMilliseconds(1200);

    /// <summary>
    /// DEV-RATE/pending and CH-PWM/pending: the drawer's rate box, rate slider and duty slider write
    /// 500 ms after the last change (<c>Delay=500</c>). A drawer that closed, or a tab that changed,
    /// in that time dropped the value with no message, so the next recording ran at the old rate.
    /// </summary>
    /// <remarks>
    /// Each case makes the change with real keys, then asserts that the value is still NOT written, so
    /// a slow machine fails the case and cannot pass it for the wrong reason. The <c>wait</c> case is
    /// the control: the value is written before the close, which was always correct.
    /// </remarks>
    private static void RunPendingDrawerValueRow(Window main, DaqifiViewModel shell)
    {
        var device = new ScriptedDevice(ScriptedSerial);
        var pin = device.AddPwmPin(0);
        ConnectScripted(shell, device);
        try
        {
            var rates = new List<string>();
            var ratesOk = true;
            foreach (var (name, startHz, change, wantHz, leave) in new (string, int, Action, int, Action)[]
            {
                ("box, wait, close", 100, () => TypeRate("150"), 150, () => { PumpFor(PastDrawerDelay); CloseDrawer(); }),
                ("box, close", 100, () => TypeRate("250"), 250, CloseDrawer),
                ("box, other tab", 100, () => TypeRate("400"), 400, () => shell.SelectedIndex = LiveGraphTabIndex),
                ("slider, close", 100, () => StepSlider("SamplingFrequencyInput"), 200, CloseDrawer),
                ("slider, other tab", 100, () => StepSlider("SamplingFrequencyInput"), 200, () => shell.SelectedIndex = LiveGraphTabIndex),
                ("empty box, close", 100, () => TypeRate(""), 100, CloseDrawer),
            })
            {
                shell.SelectedIndex = DevicesTabIndex;
                Pump();
                device.StreamingFrequency = startHz;
                OpenDeviceDrawer(DevicesPane(), device);
                PumpFor(TimeSpan.FromMilliseconds(300));
                Judge(rates, ref ratesOk, name, () => device.StreamingFrequency, startHz, change, wantHz, leave);
            }

            Step(1, "DEV-RATE", "pending", ratesOk, string.Join("; ", rates), null);

            var duties = new List<string>();
            var dutiesOk = true;
            foreach (var (name, leave) in new (string, Action)[]
            {
                ("slider, wait, close", () => { PumpFor(PastDrawerDelay); ChannelsPane().CloseSettingsCommand.Execute(null); }),
                ("slider, close", () => ChannelsPane().CloseSettingsCommand.Execute(null)),
                ("slider, other tab", () => shell.SelectedIndex = LiveGraphTabIndex),
            })
            {
                shell.SelectedIndex = ChannelsTabIndex;
                Pump();
                pin.PwmDutyCyclePercent = 50;
                var pane = ChannelsPane();
                pane.OpenSettingsCommand.Execute(FindTile(pane, pin));
                PumpFor(TimeSpan.FromMilliseconds(300));
                Judge(duties, ref dutiesOk, name, () => pin.PwmDutyCyclePercent, 50, () => StepSlider("PwmDutyCycleSlider"), 51, leave);
            }

            Step(1, "CH-PWM", "pending", dutiesOk, string.Join("; ", duties), null);
        }
        finally
        {
            EndScriptedRow(shell, "DEV-RATE", device);
        }

        void Judge(List<string> evidence, ref bool ok, string name, Func<int> value, int start, Action change, int want, Action leave)
        {
            change();
            var pending = value() == start;
            leave();
            PumpFor(PastDrawerDelay);
            var got = value();
            ok &= pending && got == want;
            evidence.Add($"{name}: not written yet={pending}, {start} -> {got} (expected {want})");
        }

        DevicesPaneViewModel DevicesPane() => PaneOf<Daqifi.Desktop.View.Prototype.DevicesPanePrototype, DevicesPaneViewModel>();
        ChannelsPaneViewModel ChannelsPane() => PaneOf<Daqifi.Desktop.View.Prototype.ChannelsPanePrototype, ChannelsPaneViewModel>();

        TModel PaneOf<TView, TModel>() where TView : Control where TModel : class =>
            main.GetVisualDescendants().OfType<TView>().FirstOrDefault()?.DataContext as TModel
            ?? throw new InvalidOperationException($"the tab did not build its {typeof(TView).Name}");

        void CloseDrawer() => DevicesPane().CloseSettingsCommand.Execute(null);

        // No pump after the change: the time to the close must stay well under the delay.
        void TypeRate(string text)
        {
            var box = main.GetVisualDescendants().OfType<TextBox>()
                .First(b => AutomationProperties.GetName(b) == "Sampling frequency in hertz");
            box.Focus();
            box.SelectAll();
            if (text.Length > 0) { main.KeyTextInput(text); }
            else { main.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null); }
        }

        void StepSlider(string automationId)
        {
            ByAutomationId(main, automationId)!.Focus();
            main.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        }
    }
}
