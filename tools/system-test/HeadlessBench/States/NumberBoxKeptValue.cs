using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;

// --scripted number-box-kept-value: what a rate or PWM frequency box keeps and shows after the user leaves it.

internal static partial class HeadlessBench
{
    /// <summary>
    /// NUMBER-BOX: the app holds a rate and a PWM frequency to the range of the board. When the value
    /// is already at the limit and the user types a number past it, the box must show the limit again
    /// after the user leaves it, and not the number that the app did not take.
    /// </summary>
    /// <remarks>
    /// Real key input in the real views, with the desktop drawers in the main window and the phone
    /// view in a window of phone size. A number in the range, typed after that, is the control. A text
    /// that is not a number, for example "1,000", leaves the last value. The state
    /// <c>phone-pwm-frequency</c> has the PWM box of the phone.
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
            OpenDeviceDrawer(ModelOf<DevicesPaneViewModel>(main), device);
            PumpFor(TimeSpan.FromMilliseconds(300));
            Check(main, "device rate, left at once", Box(main, rateName), () => device.StreamingFrequency, 1000);
            device.StreamingFrequency = device.MaxStreamingFrequency;
            Check(main, "device rate, left later", Box(main, rateName), () => device.StreamingFrequency, 1000, TimeSpan.FromMilliseconds(1200));

            shell.SelectedIndex = ChannelsTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(300));
            var channels = ModelOf<ChannelsPaneViewModel>(main);
            device.PwmFrequencyHz = 50000;
            channels.OpenSettingsCommand.Execute(FindTile(channels, pin));
            PumpFor(TimeSpan.FromMilliseconds(300));
            Check(main, "PWM frequency", Box(main, "PWM frequency in hertz"), () => device.PwmFrequencyHz, 50000);
            channels.CloseSettingsCommand.Execute(null);

            shell.SelectedIndex = 4;
            PumpFor(TimeSpan.FromMilliseconds(500));
            CheckProfiles("desktop", main, ModelOf<ProfilesPaneViewModel>(main));

            var phoneProfiles = new ProfilesPaneViewModel();
            try { OnPhone(new ProfilesMobileView { DataContext = phoneProfiles }, host => CheckProfiles("phone", host, phoneProfiles)); }
            finally { phoneProfiles.Cleanup(); }

            RunRateBoxWaysOutRow(main, shell);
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
            var grouped = TypeAndLeave("1,000");
            var keptGrouped = kept();
            var empty = TypeAndLeave("");
            var notANumberOk = keptGrouped == 150 && grouped == "150" && kept() == 150 && empty == "150" && !DataValidationErrors.GetHasErrors(box);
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
    }

    /// <summary>
    /// NUMBER-BOX/ways-out: the rate box of a new and of a saved profile writes when it loses the focus,
    /// and not at each key. Each way out of the box must still keep a rate that was typed, also a way
    /// that does not take the focus: Escape, a click on the scrim, Back on the phone, and a press from a
    /// screen reader. After "1,000", which is not a number here, each way keeps the 150 Hz of before.
    /// </summary>
    /// <remarks>For a saved profile and after SAVE, the check reads the rate in the profiles file.</remarks>
    private static void RunRateBoxWaysOutRow(Window main, DaqifiViewModel shell)
    {
        var evidence = new List<string>();
        var ok = true;
        foreach (var (typed, expected) in new[] { ("250", 250), ("1,000", 150) })
        {
            WaysOut("desktop", use =>
            {
                shell.SelectedIndex = 4;
                PumpFor(TimeSpan.FromMilliseconds(300));
                use(main, ModelOf<ProfilesPaneViewModel>(main));
            }, typed, expected);
            WaysOut("phone", use =>
            {
                var pane = new ProfilesPaneViewModel();
                try { OnPhone(new ProfilesMobileView { DataContext = pane }, host => use(host, pane)); }
                finally { pane.Cleanup(); }
            }, typed, expected);
        }
        Step(1, "NUMBER-BOX", "ways-out", ok, string.Join("; ", evidence), null);

        void WaysOut(string where, Action<Action<Window, ProfilesPaneViewModel>> open, string typed, int expected)
        {
            var phone = where == "phone";
            foreach (var (way, leave) in new (string, Action<Window, ProfilesPaneViewModel>)[]
            {
                (phone ? "SAVE, touch" : "SAVE, mouse", (host, _) => Press(host, Named(host, "SaveNewProfileButton"))),
                ("SAVE, screen reader", (host, _) => Invoke(Named(host, "SaveNewProfileButton"))),
                ("Enter, then SAVE", (host, _) => { PressKey(host, Key.Enter, PhysicalKey.Enter); Invoke(Named(host, "SaveNewProfileButton")); }),
            })
            {
                open((host, pane) =>
                {
                    var before = LoggingManager.Instance.SubscribedProfiles.ToList();
                    pane.OpenNewDrawerCommand.Execute(null);
                    pane.NewProfileFrequency = 150;
                    pane.NewDeviceItems[0].IsSelected = true;
                    pane.NewDeviceItems[0].ChannelItems[0].IsSelected = true;
                    PumpFor(TimeSpan.FromMilliseconds(300));
                    TypeRate(host);
                    var whileTyping = pane.NewProfileFrequency;
                    leave(host, pane);
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    var saved = LoggingManager.Instance.SubscribedProfiles.Except(before).SingleOrDefault();
                    Judge($"{where}, new, {way}", whileTyping, saved?.Devices[0].SamplingFrequency, FileRate(saved));
                    if (saved is not null) { LoggingManager.Instance.UnsubscribeProfile(saved); }
                    if (pane.IsDrawerOpen) { pane.CloseDrawerCommand.Execute(null); }
                    Pump();
                });
            }

            var other = Subscribe("Other pump");
            var ways = new List<(string, Action<Window, ProfilesPaneViewModel>)>
            {
                ("Tab, then close", (host, pane) => { PressKey(host, Key.Tab, PhysicalKey.Tab); Close(pane); }),
                ("Enter, then close", (host, pane) => { PressKey(host, Key.Enter, PhysicalKey.Enter); Close(pane); }),
                (phone ? "Back or another tab" : "close by a screen reader", (_, pane) => Close(pane)),
                ("other profile", (_, pane) => pane.OpenEditDrawerCommand.Execute(other)),
                ("new profile", (_, pane) => pane.OpenNewDrawerCommand.Execute(null)),
                ("DUPLICATE, screen reader", (host, pane) =>
                {
                    Invoke(Named(host, "DuplicateProfileButton"));
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    var copy = pane.SelectedProfile!;
                    Close(pane);
                    LoggingManager.Instance.UnsubscribeProfile(copy);
                }),
            };
            if (!phone)
            {
                ways.Add(("Escape", (host, _) => PressKey(host, Key.Escape, PhysicalKey.Escape)));
                ways.Add(("scrim", (host, _) =>
                {
                    host.MouseDown(new Point(300, 300), MouseButton.Left);
                    host.MouseUp(new Point(300, 300), MouseButton.Left);
                }));
                ways.Add(("other tab", (_, _) => shell.SelectedIndex = DevicesTabIndex));
            }
            foreach (var (way, leave) in ways)
            {
                open((host, pane) =>
                {
                    var profile = Subscribe("Pump test");
                    pane.OpenEditDrawerCommand.Execute(profile);
                    PumpFor(TimeSpan.FromMilliseconds(300));
                    TypeRate(host);
                    var whileTyping = profile.Devices[0].SamplingFrequency;
                    leave(host, pane);
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    Judge($"{where}, saved, {way}", whileTyping, profile.Devices[0].SamplingFrequency, FileRate(profile));
                    if (pane.IsDrawerOpen) { pane.CloseDrawerCommand.Execute(null); }
                    Pump();
                    LoggingManager.Instance.UnsubscribeProfile(profile);
                });
            }
            LoggingManager.Instance.UnsubscribeProfile(other);

            void TypeRate(Window host)
            {
                var box = Box(host, "Sampling frequency in hertz");
                box.BringIntoView();
                Pump();
                box.Focus();
                box.SelectAll();
                foreach (var digit in typed) { host.KeyTextInput(digit.ToString()); Pump(); }
                ok &= box.IsFocused && box.Text == typed;
            }

            void Judge(string name, int whileTyping, int? kept, int? file)
            {
                var passed = whileTyping == 150 && kept == expected && file == expected;
                ok &= passed;
                evidence.Add($"{name}: 150, typed {typed} -> while typing {whileTyping}, then {kept}, in the file {file} (expected {expected}, OK={passed})");
            }
        }

        // What the Back gesture and a tab change of the phone do: MobileBackNavigation and MobileProfileEdit, both internal.
        static void Close(ProfilesPaneViewModel pane) => pane.CloseDrawerCommand.Execute(null);

        static Button Named(Window host, string id) =>
            host.GetVisualDescendants().OfType<Button>()
                .First(b => b.IsEffectivelyVisible && AutomationProperties.GetAutomationId(b) == id);

        // A press from a screen reader does not move the focus.
        static void Invoke(Button button) => ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(button)).Invoke();

        static void Press(Window host, Button button)
        {
            if (host.Width > 400) { Click(host, button); return; }
            button.BringIntoView();
            PumpFor(TimeSpan.FromMilliseconds(200));
            var centre = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), host)!.Value;
            host.TouchEnd(host.TouchBegin(centre), centre);
        }

        static Profile Subscribe(string name)
        {
            var profile = new Profile
            {
                Name = name, ProfileId = Guid.NewGuid(), CreatedOn = DateTime.Today,
                Devices = [new ProfileDevice { DeviceName = "Nyquist", DeviceSerialNo = "", SamplingFrequency = 150, Channels = [] }],
            };
            LoggingManager.Instance.SubscribeProfile(profile);
            return profile;
        }

        static int? FileRate(Profile? profile) => profile is null ? null :
            (int?)XDocument.Load(Path.Combine(AppDataPaths.DataDirectory, "DAQifiProfilesConfiguration.xml"))
                .Descendants("Profile").Single(p => (string?)p.Element("ProfileID") == profile.ProfileId.ToString())
                .Descendants("SamplingFrequency").Single();
    }

    private static void OnPhone(Control view, Action<Window> check)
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

    private static TModel ModelOf<TModel>(Window host) where TModel : class =>
        host.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible)
            .Select(c => c.DataContext).OfType<TModel>().First();

    private static TextBox Box(Window host, string name) =>
        host.GetVisualDescendants().OfType<TextBox>()
            .First(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);
}
