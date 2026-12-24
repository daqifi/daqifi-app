using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;

// --scripted number-box-kept-value: a number past the limit, typed in each rate and PWM frequency box.

internal static partial class HeadlessBench
{
    /// <summary>
    /// NUMBER-BOX: the app holds a rate and a PWM frequency to the range of the board. When the value
    /// is already at the limit and the user types a number past it, the box must show the limit again
    /// after the user leaves it, and not the number that the app did not take.
    /// </summary>
    /// <remarks>
    /// Real key input in the real views, with the desktop drawers in the main window and the phone
    /// views in a window of phone size. A number in the range, typed after that, is the control.
    /// </remarks>
    private static void RunNumberBoxKeptValueRow(Window main, DaqifiViewModel shell)
    {
        const string rateName = "Sampling frequency in hertz";
        var device = new ScriptedDevice(ScriptedSerial);
        var pin = device.AddPwmPin(0);
        ConnectScripted(shell, device);
        var evidence = new List<string>();
        var ok = true;
        try
        {
            shell.SelectedIndex = DevicesTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(300));
            device.StreamingFrequency = device.MaxStreamingFrequency;
            OpenDeviceDrawer(ModelOf<DevicesPaneViewModel>(), device);
            PumpFor(TimeSpan.FromMilliseconds(300));
            Check(main, "device rate, left at once", Box(main, rateName), () => device.StreamingFrequency, 1000);
            device.StreamingFrequency = device.MaxStreamingFrequency;
            Check(main, "device rate, left later", Box(main, rateName), () => device.StreamingFrequency, 1000, TimeSpan.FromMilliseconds(1200));

            shell.SelectedIndex = ChannelsTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(300));
            var channels = ModelOf<ChannelsPaneViewModel>();
            device.PwmFrequencyHz = 50000;
            channels.OpenSettingsCommand.Execute(FindTile(channels, pin));
            PumpFor(TimeSpan.FromMilliseconds(300));
            Check(main, "PWM frequency", Box(main, "PWM frequency in hertz"), () => device.PwmFrequencyHz, 50000);
            channels.CloseSettingsCommand.Execute(null);

            shell.SelectedIndex = 4;
            PumpFor(TimeSpan.FromMilliseconds(500));
            CheckProfiles("desktop", main, ModelOf<ProfilesPaneViewModel>());

            device.PwmFrequencyHz = 50000;
            using (var phoneChannels = new ChannelsPaneViewModel())
            {
                OnPhone(new ChannelsMobileView { DataContext = phoneChannels }, host =>
                {
                    phoneChannels.OpenSettingsCommand.Execute(FindTile(phoneChannels, pin));
                    PumpFor(TimeSpan.FromMilliseconds(300));
                    Check(host, "phone, PWM frequency", (TextBox)ByAutomationId(host, "PwmFrequencyInput")!, () => device.PwmFrequencyHz, 50000);
                });
            }

            var phoneProfiles = new ProfilesPaneViewModel();
            try { OnPhone(new ProfilesMobileView { DataContext = phoneProfiles }, host => CheckProfiles("phone", host, phoneProfiles)); }
            finally { phoneProfiles.Cleanup(); }

            Step(1, "NUMBER-BOX", "limit", ok, string.Join("; ", evidence), Capture(main, "t1-numberbox"));
        }
        finally
        {
            EndScriptedRow(shell, "NUMBER-BOX", device);
        }

        void CheckProfiles(string where, Window host, ProfilesPaneViewModel profiles)
        {
            profiles.OpenNewDrawerCommand.Execute(null);
            PumpFor(TimeSpan.FromMilliseconds(300));
            profiles.NewProfileFrequency = profiles.NewProfileMaxFrequency;
            Check(host, $"{where}, new profile", Box(host, rateName), () => profiles.NewProfileFrequency, 1000);

            var profile = new Profile
            {
                Name = "Pump test", ProfileId = Guid.NewGuid(), CreatedOn = DateTime.Today,
                Devices = [new ProfileDevice { DeviceName = device.Name, DeviceSerialNo = device.DeviceSerialNo, SamplingFrequency = 1000, Channels = [] }],
            };
            profiles.Profiles.Add(profile);
            try
            {
                profiles.OpenEditDrawerCommand.Execute(profile);
                PumpFor(TimeSpan.FromMilliseconds(300));
                Check(host, $"{where}, saved profile", Box(host, rateName), () => profile.Devices[0].SamplingFrequency, 1000);
                profiles.CloseDrawerCommand.Execute(null);
                PumpFor(TimeSpan.FromMilliseconds(100));
            }
            finally { profiles.Profiles.Remove(profile); }
        }

        void Check(Window host, string name, TextBox box, Func<int> kept, int limit, TimeSpan? wait = null)
        {
            var (atStart, startText) = (kept(), box.Text);
            var over = TypeAndLeave("60000");
            var keptOver = kept();
            var overOk = keptOver == limit && over == $"{limit}";
            var inRange = TypeAndLeave("150");
            var keptInRange = kept();
            var inRangeOk = keptInRange == 150 && inRange == "150";
            // A box that writes at each key has written the 1 of "1,000" already, and must show that.
            var grouped = TypeAndLeave("1,000");
            var keptGrouped = kept();
            var empty = TypeAndLeave("");
            var notANumberOk = grouped == $"{keptGrouped}" && empty == $"{kept()}" && !DataValidationErrors.GetHasErrors(box);
            ok &= atStart == limit && startText == $"{limit}" && overOk && inRangeOk && notANumberOk;
            evidence.Add($"{name}: at {atStart}, typed 60000 -> the app keeps {keptOver}, the box shows {over} (OK={overOk}), " +
                         $"typed 150 -> {keptInRange}, the box shows {inRange}, " +
                         $"typed 1,000 -> {keptGrouped}, the box shows {grouped}, cleared -> {kept()}, the box shows {empty} (OK={notANumberOk})");

            string? TypeAndLeave(string text)
            {
                box.BringIntoView();
                Pump();
                box.Focus();
                box.SelectAll();
                if (text.Length == 0) { host.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null); }
                foreach (var digit in text) { host.KeyTextInput(digit.ToString()); }
                PumpFor(wait ?? TimeSpan.Zero);
                host.GetVisualDescendants().OfType<Slider>().First(s => s.IsEffectivelyVisible && s.IsEffectivelyEnabled).Focus();
                PumpFor(TimeSpan.FromMilliseconds(700));
                return box.Text;
            }
        }

        static void OnPhone(Control view, Action<Window> check)
        {
            var host = new Window { Width = 360, Height = 760, Content = view };
            host.Show();
            PumpFor(TimeSpan.FromMilliseconds(300));
            try { check(host); }
            finally
            {
                host.Close();
                view.DataContext = null;
                Pump();
            }
        }

        TModel ModelOf<TModel>() where TModel : class =>
            main.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible)
                .Select(c => c.DataContext).OfType<TModel>().First();

        static TextBox Box(Window host, string name) =>
            host.GetVisualDescendants().OfType<TextBox>()
                .First(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);
    }
}
