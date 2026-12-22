using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.ViewModels;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: a tap on a channel's settings button shows its settings at once (#1022) ----
    //
    // The phone put the settings card after the last channel tile, in the same scroll flow, and
    // did not scroll to it. With 16 analog and 16 digital channels the card was eight long swipes
    // below the tapped tile, so the button seemed to do nothing (seen on a Galaxy A16). No unit
    // test can see that: it is a question of layout, and the test project builds no controls.
    //
    // This check hosts the phone Channels view with 16 analog and 16 digital tiles, scrolls each
    // tapped tile into view as a user does, taps its settings button, and requires the Back button
    // and the channel name of the card to be inside the window. Then it scrolls the card to its
    // end, taps Back and requires the list at the scroll position it had; the next channel's card
    // must open at its top again. The gear has the keyboard focus before the tap, as for a user
    // who tabbed to it: the focus must go to Back on open, stay out of the list for three Tabs
    // (the list was covered, not hidden, and Tab then Enter opened a channel nobody could see),
    // and come back to the gear on close. It runs in portrait and in landscape, at font scale 1.0
    // and 1.3 (FontScale.Max). It uses its own window and its own view-model, registers no device
    // and saves no screen, so the captures are unchanged.
    private static void CheckChannelSettingsInView()
    {
        const string name = "channel-settings-in-view";
        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                foreach (var (width, height) in new[] { (384, 800), (820, 360) })
                {
                    // A view-model and a view per window. A closed window's view that is still
                    // bound to a shared view-model keeps its DIRECTION radio buttons in one group
                    // with the next view's, and the two then write IsOutput into the channel.
                    var vm = new ChannelsPaneViewModel();
                    Pose(vm);
                    var view = new ChannelsMobileView { DataContext = vm };
                    var host = new Window
                    {
                        SizeToContent = SizeToContent.Manual,
                        WindowDecorations = WindowDecorations.None,
                        Content = view,
                    };
                    try
                    {
                        // On the window, not the application: the captures after this read the
                        // application's sizes, which must stay at 1.0.
                        FontScale.Apply(host.Resources, scale);
                        Resize(host, width, height);
                        foreach (var channel in new[] { "AI0", "AI15", "DIO15" })
                        {
                            CheckOne(name, host, view, vm, channel,
                                     $"{width}x{height} font {scale.ToString("0.0", CultureInfo.InvariantCulture)} {channel}");
                        }
                    }
                    finally
                    {
                        host.Close();
                        view.DataContext = null;
                        vm.Dispose();
                        Pump();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static void CheckOne(
        string name, Window host, ChannelsMobileView view, ChannelsPaneViewModel vm, string channel, string label)
    {
        var tile = view.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == channel);
        var gear = tile?.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "ChannelSettingsButton");
        var list = view.FindControl<ScrollViewer>("ChannelListScroller");
        if (tile is null || gear is null || list is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name} {label}: no {channel} tile, no settings button on it, or no list");
            return;
        }

        // The user scrolls the tile on screen before the tap.
        gear.BringIntoView();
        Pump();
        // #1089: selection can lock while the user is already at the end of the list.
        // The reason stays on screen, the settings gear works and Stop restores selection.
        foreach (var locked in new[] { true, false })
        {
            vm.IsSelectionLocked = locked;
            Pump();
            var notice = Find<TextBlock>(view, "SelectionLockNotice");
            var toggle = Find<Button>(tile, "ChannelTile");
            // #1105: Fluent paints a disabled background on the presenter even when the
            // Button itself is transparent. Check the applied template, not just the XAML.
            var background = toggle?.Presenter?.Background;
            if (toggle?.Presenter is null || background is not (null or Avalonia.Media.ISolidColorBrush { Color.A: 0 }))
            {
                _failed = true;
                Console.WriteLine($"[FAIL] {name} {label}: tile presenter background {background} with lock at {locked}");
            }
            var noticeMatches = locked
                ? notice is not null && notice.Text == vm.SelectionLockedText && OutsideWindow(notice, host) is null
                : notice is null;
            if (!noticeMatches || tile.Opacity != 1 || toggle is null
                || toggle.IsEffectivelyEnabled == locked || !gear.IsEffectivelyEnabled)
            {
                _failed = true;
                Console.WriteLine($"[FAIL] {name} {label}: tile opacity, selection controls or notice with lock at {locked}");
            }
        }
        gear.BringIntoView();
        Pump();
        var listOffset = list.Offset;
        gear.Focus();

        Press(gear);

        var back = Find<Button>(view, "BackToChannelsButton");
        var title = Find<TextBlock>(view, "ChannelSettingsName");
        var problem =
            !vm.IsSettingsOpen ? "the tap did not open the settings"
            : back is null || title is null ? "the card has no BackToChannelsButton or no ChannelSettingsName"
            : title.Text != channel ? $"the card shows '{title.Text}'"
            : OutsideWindow(back, host) ?? OutsideWindow(title, host)
              ?? (Focused(host) == back ? null : $"the focus is on {Describe(Focused(host))}, not on Back");
        if (problem == null && channel == "DIO15")
        {
            // #1082: starting a recording while the drawer is already open must disable
            // both ways to turn a measured input into an output. Stop restores both.
            var output = Find<RadioButton>(view, "DirectionOutputRadio");
            var pwm = Find<Control>(view, "PwmModeToggle");
            foreach (var locked in new[] { true, false })
            {
                vm.IsSelectionLocked = locked;
                Pump();
                if (output?.IsEffectivelyVisible != true || pwm?.IsEffectivelyVisible != true
                    || output.IsEffectivelyEnabled == locked || pwm.IsEffectivelyEnabled == locked)
                {
                    problem = $"output or PWM has the wrong state with the selection lock at {locked}";
                    break;
                }
            }
        }
        for (var tab = 1; problem is null && tab <= 3; tab++)
        {
            host.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Pump();
            if (Focused(host) is Visual focused && list.IsVisualAncestorOf(focused))
            {
                problem = $"Tab {tab} put the focus on {Describe(focused)} in the hidden list";
            }
            else if (vm.SelectedChannel?.Name != channel)
            {
                problem = $"after Tab {tab} the page shows {vm.SelectedChannel?.Name ?? "nothing"}";
            }
        }

        // The user scrolls down to SCALING before Back, so the next open must start at the top again.
        if (view.FindControl<ScrollViewer>("SettingsPage") is { } page)
        {
            page.Offset = new Vector(0, page.Extent.Height);
            Pump();
        }

        // Back, through the card's own button, which also resets the state for the next channel.
        if (back is not null) { Press(back); }
        if (problem is null && vm.IsSettingsOpen) { problem = "Back did not close the settings"; }
        if (problem is null && Math.Abs(list.Offset.Y - listOffset.Y) > 0.5)
        {
            problem = $"Back moved the list from {listOffset.Y:0} to {list.Offset.Y:0}";
        }
        if (problem is null && Focused(host) != gear)
        {
            problem = $"after Back the focus is on {Describe(Focused(host))}, not on the {channel} gear";
        }
        vm.CloseSettingsCommand.Execute(null);
        Pump();

        if (problem is not null) { _failed = true; }
        Console.WriteLine(problem is null
            ? $"[OK]   {name} {label}: the card is on screen with the focus on Back, Tab stays out of the list, and Back keeps the list position and gives the gear the focus"
            : $"[FAIL] {name} {label}: {problem}");
    }

    /// <summary>
    /// A tap, through the button's automation peer. A raised Click event does not run the
    /// button's command; the peer's invoke runs the same path as a tap.
    /// </summary>
    private static void Press(Button button)
    {
        var invoke = ControlAutomationPeer.CreatePeerForElement(button).GetProvider<IInvokeProvider>()
            ?? throw new InvalidOperationException($"{AutomationProperties.GetAutomationId(button)} has no invoke provider");
        invoke.Invoke();
        Pump();
    }

    private static IInputElement? Focused(Window host) => host.FocusManager?.GetFocusedElement();

    private static string Describe(object? element) => element switch
    {
        null => "nothing",
        Control c => $"{c.GetType().Name} '{AutomationProperties.GetAutomationId(c) ?? c.Name}'",
        _ => element.GetType().Name,
    };

    private static T? Find<T>(Control root, string automationId) where T : Control =>
        root.GetVisualDescendants().OfType<T>()
            .FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == automationId && c.IsEffectivelyVisible);

    /// <summary>Null when all of <paramref name="control"/> is inside the window, else where it is.</summary>
    private static string? OutsideWindow(Control control, Window host)
    {
        var topLeft = control.TranslatePoint(default, host);
        if (topLeft is null) { return $"{AutomationProperties.GetAutomationId(control)} is not in the window"; }
        var rect = new Rect(topLeft.Value, control.Bounds.Size);
        var window = new Rect(host.ClientSize);
        return window.Contains(rect)
            ? null
            : $"{AutomationProperties.GetAutomationId(control)} is at y={rect.Top:0}..{rect.Bottom:0}, " +
              $"but the window is 0..{window.Bottom:0} high";
    }

    /// <summary>
    /// Gives the view-model the channel set of a Nyquist: 16 analog inputs and 16 digital inputs.
    /// Set directly, with no device, so nothing is registered with the ConnectionManager.
    /// </summary>
    private static void Pose(ChannelsPaneViewModel vm)
    {
        for (var i = 0; i < 16; i++)
        {
            vm.AnalogInputs.Add(new ChannelTileViewModel(new PosedChannel($"AI{i}", ChannelType.Analog), vm, "", false));
            vm.DigitalInputs.Add(new ChannelTileViewModel(new PosedChannel($"DIO{i}", ChannelType.Digital), vm, "", false));
        }
        vm.TotalAnalogCount = 16;
        vm.TotalDigitalInCount = 16;
        vm.DeviceName = SeedDeviceName;
        vm.HasConnectedDevice = true;
    }

    /// <summary>A channel with a name and a type, and nothing behind it.</summary>
    private sealed class PosedChannel : AbstractChannel
    {
        private string _name;
        private bool _active;

        /// <summary>Sets the channel on, with a sample so that its tile has a value, or off.</summary>
        public void SetActive(bool active)
        {
            ActiveSample = active ? new DataSample { Value = 1 } : null;
            _active = active;
            OnPropertyChanged(nameof(IsActive));
        }

        public PosedChannel(string name, ChannelType type)
        {
            _name = name;
            Type = type;
            IsBidirectional = IsDigital;
            _active = IsDigital;
            DeviceName = "";
            DeviceSerialNo = "";
        }

        public override string Name { get => _name; set => _name = value; }
        public override ChannelDirection Direction { get => ChannelDirection.Input; set { } }
        public override bool IsActive => _active;
        public override bool IsPwmCapable => IsDigital;
        public override int Index => 0;
        /// <summary>The pin, when the name is a custom one.</summary>
        public string? Pin { get; init; }
        public override string PhysicalName => Pin ?? _name;
        public override ChannelType Type { get; }
        public override bool IsDigital => Type == ChannelType.Digital;
        public override bool IsAnalog => Type == ChannelType.Analog;
    }
}
