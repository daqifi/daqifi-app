using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using ChannelType = Daqifi.Core.Channel.ChannelType;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: each box, switch and ring is on one line with its label (#1289) ----
    //
    // Fluent keeps the box of a check box in a 32 px cell at the top, and centres the label in the
    // whole control. With the 44 px touch height of the phone, the box was 6 px above its label.
    //
    // This check hosts the phone channel settings of a digital output, and the edit and the new
    // profile pages. The middle of each box, segment and switch must be within 1 px of the middle of
    // its label, each control must be 44 px high or more, and the channel boxes must be in equal
    // columns. A custom name must go to a second line only when it has the full row. OUTPUT STATE drives a real pin, so opening the page must not write it, and one press
    // must write only the state that was pressed. It runs in portrait and in landscape, at font scale
    // 1.0 and 1.3 (FontScale.Max), in its own windows, and saves no screen.
    private static readonly string[] PinNames =
        [.. Enumerable.Range(0, 8).Select(i => $"AI{i}"), .. Enumerable.Range(8, 8).Select(i => $"DIO{i}")];

    private static readonly string[] CustomNames =
    [
        "Pressure left", "AI1", "Pressure right",
        "Exhaust gas temperature thermocouple type K cylinder 3 bank B after turbo housing", .. PinNames[4..],
    ];

    private static void CheckPhoneControlsAligned()
    {
        const string name = "phone-controls-aligned";
        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                foreach (var (width, height) in new[] { (384, 800), (820, 360) })
                {
                    var label = $"{width}x{height} font {scale.ToString("0.0", CultureInfo.InvariantCulture)}";

                    var channels = new ChannelsPaneViewModel();
                    Pose(channels);
                    var settings = new ChannelsMobileView { DataContext = channels };
                    InPhoneWindow(settings, width, height, scale, () =>
                        Report(name, $"{label} channel settings", ChannelSettingsProblems(settings, channels)));
                    channels.Dispose();

                    foreach (var (kind, names) in new[] { ("pin names", PinNames), ("custom names", CustomNames) })
                    {
                        var profiles = new ProfilesPaneViewModel();
                        PoseProfiles(profiles, names);
                        var editor = new ProfilesMobileView { DataContext = profiles };
                        InPhoneWindow(editor, width, height, scale, () =>
                        {
                            Report(name, $"{label} edit profile, {kind}",
                                [.. CheckBoxProblems(editor, 16), .. DeviceNameProblems(editor, profiles)]);
                            profiles.IsNewProfile = true;
                            Pump();
                            Report(name, $"{label} new profile, {kind}", CheckBoxProblems(editor, 17));
                            profiles.IsDrawerOpen = false;
                        });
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

    private static void InPhoneWindow(Control view, int width, int height, double scale, Action check)
    {
        var host = new Window
        {
            SizeToContent = SizeToContent.Manual,
            WindowDecorations = WindowDecorations.None,
            Content = view,
        };
        try
        {
            FontScale.Apply(host.Resources, scale);
            Resize(host, width, height);
            check();
        }
        finally
        {
            host.Close();
            view.DataContext = null;
            Pump();
        }
    }

    private static void Report(string name, string label, List<string> problems)
    {
        if (problems.Count > 0) { _failed = true; }
        Console.WriteLine(problems.Count == 0
            ? $"[OK]   {name} {label}: each control is on one line with its label"
            : $"[FAIL] {name} {label}: {string.Join("; ", problems)}");
    }

    private static List<string> ChannelSettingsProblems(ChannelsMobileView view, ChannelsPaneViewModel vm)
    {
        var problems = new List<string>();
        foreach (var high in new[] { false, true })
        {
            // Not a channel of the list: a tile whose channel changes direction makes the pane
            // build its list again from the connected devices, and there are none here.
            var channel = new PosedChannel("DIO0", ChannelType.Digital)
            {
                ChannelColorBrush = vm.Palette[high ? 1 : 0],
                IsOutput = true,
                IsDigitalOn = high,
            };
            var writes = 0;
            channel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(channel.IsDigitalOn) or nameof(channel.IsOutput)) { writes++; }
            };

            vm.SelectedChannel = channel;
            vm.IsSettingsOpen = true;
            Pump();
            if (writes != 0) { problems.Add($"opening the page of a {(high ? "HIGH" : "LOW")} output wrote its pin"); }

            foreach (var id in new[] { "DirectionInputRadio", "DirectionOutputRadio", "OutputStateLowRadio", "OutputStateHighRadio" })
            {
                if (Find<RadioButton>(view, id) is not { } segment || Label(segment) is not { } text)
                {
                    problems.Add($"no {id}");
                    continue;
                }
                AddIfApart(problems, id, segment, text, view, bothAxes: true);
                if (segment.Bounds.Height < 44) { problems.Add($"{id} is {segment.Bounds.Height} px high"); }
                if (segment.GetVisualDescendants().Any(v => v.Name == "OuterEllipse"))
                {
                    problems.Add($"{id} still draws a circle");
                }
            }

            var pwm = Find<ToggleSwitch>(view, "PwmModeToggle");
            var track = pwm?.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "OuterBorder");
            var pwmLabel = view.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text == "PWM OUTPUT");
            if (track is null || pwmLabel is null) { problems.Add("no PWM switch or label"); }
            else { AddIfApart(problems, "PWM switch", track, pwmLabel, view); }

            var ring = view.GetVisualDescendants().OfType<Border>()
                .SingleOrDefault(b => b.IsEffectivelyVisible && b.CornerRadius == new CornerRadius(11));
            var swatch = ring?.GetVisualParent()?.GetVisualChildren().OfType<Button>().SingleOrDefault();
            if (ring is null || swatch is null) { problems.Add("no ring on the selected colour"); }
            else { AddIfApart(problems, "colour ring", ring, swatch, view, bothAxes: true); }

            // One press writes the state that was pressed, and only that.
            var other = Find<RadioButton>(view, high ? "OutputStateLowRadio" : "OutputStateHighRadio");
            if (other is not null)
            {
                ControlAutomationPeer.CreatePeerForElement(other).GetProvider<ISelectionItemProvider>()?.Select();
                Pump();
                if (writes != 1 || channel.IsDigitalOn == high || !channel.IsOutput)
                {
                    problems.Add($"a press on {(high ? "LOW" : "HIGH")} made {writes} writes, and the output is {channel.IsDigitalOn}");
                }
            }
            vm.CloseSettingsCommand.Execute(null);
            Pump();
        }

        // Nobody knows the level: the page says so, and neither state looks chosen.
        vm.SelectedChannel = new PosedChannel("DIO0", ChannelType.Digital)
        {
            ChannelColorBrush = vm.Palette[0],
            IsOutput = true,
            IsLevelUnknown = true,
        };
        vm.IsSettingsOpen = true;
        Pump();
        if (Find<TextBlock>(view, "OutputLevelUnknownText") is not { IsEffectivelyVisible: true })
        {
            problems.Add("an output with an unknown level does not say so");
        }
        foreach (var id in new[] { "OutputStateLowRadio", "OutputStateHighRadio" })
        {
            if (Find<RadioButton>(view, id) is not { IsChecked: false }) { problems.Add($"{id} is chosen, and the level is unknown"); }
        }
        vm.CloseSettingsCommand.Execute(null);
        Pump();
        return problems;
    }

    private static List<string> CheckBoxProblems(Control view, int count)
    {
        var problems = new List<string>();
        var boxes = view.GetVisualDescendants().OfType<CheckBox>().Where(b => b.IsEffectivelyVisible).ToList();
        if (boxes.Count != count) { problems.Add($"{boxes.Count} check boxes, not {count}"); }
        foreach (var box in boxes)
        {
            var id = AutomationProperties.GetName(box) ?? "check box";
            var square = box.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "NormalRectangle");
            if (square is null || Label(box) is not { } text) { problems.Add($"{id} has no box or no label"); continue; }
            AddIfApart(problems, id, square, text, view);
            if (box.Bounds.Height < 44) { problems.Add($"{id} is {box.Bounds.Height} px high"); }
        }

        var pitch = (double)view.FindResource("WidthChannelBox")!;
        var channels = boxes.TakeLast(16).ToList();
        var left = channels.Min(b => Left(b, view));
        foreach (var box in channels)
        {
            var id = AutomationProperties.GetName(box);
            var columns = (Left(box, view) - left) / pitch;
            if (Math.Abs(columns - Math.Round(columns)) * pitch > 1)
            {
                problems.Add(FormattableString.Invariant($"{id} is {columns:0.##} columns from the left"));
            }
            var row = box.FindAncestorOfType<ItemsControl>()!.Bounds.Width;
            if (Label(box) is { } text && text.Bounds.Height > 2 * text.FontSize && box.Bounds.Width + pitch <= row)
            {
                problems.Add(FormattableString.Invariant(
                    $"{id} is {text.Bounds.Height:0} px high in a box of {box.Bounds.Width:0} px, and the row has {row:0} px"));
            }
        }
        if (channels.Select(b => Math.Round(Left(b, view))).Distinct().Count() < 3)
        {
            problems.Add("the channel boxes have fewer than 3 columns");
        }
        return problems;
    }

    /// <summary>The longest name a device takes, with wide characters.</summary>
    private const string LongestDeviceName = "Kiln MMMM WWWW MMMM WWWW MMMM 1";

    /// <summary>The card of a saved profile shows the full device name and the full serial (#1415).</summary>
    private static List<string> DeviceNameProblems(Control view, ProfilesPaneViewModel vm)
    {
        var problems = new List<string>();
        var serial = Daqifi.Desktop.Device.DeviceSerials.ToDisplay(vm.SelectedProfile!.Devices[0].DeviceSerialNo);
        foreach (var shown in new[] { LongestDeviceName, serial })
        {
            var text = view.GetVisualDescendants().OfType<TextBlock>().SingleOrDefault(t => t.IsEffectivelyVisible && t.Text == shown);
            if (text?.FindAncestorOfType<WrapPanel>() is not { } header) { problems.Add($"no text '{shown}'"); continue; }
            var right = text.TranslatePoint(new Point(text.Bounds.Width, 0), header)!.Value.X;
            if (right > header.Bounds.Width + 0.5 || text.TextLayout.WidthIncludingTrailingWhitespace > text.Bounds.Width + 1)
            {
                problems.Add(FormattableString.Invariant($"'{shown}' ends at {right:0} px in a card of {header.Bounds.Width:0} px"));
            }
        }
        return problems;
    }

    private static double Left(Visual visual, Visual view) => Middle(visual, view).X - visual.Bounds.Width / 2;

    private static TextBlock? Label(Control control) => control.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault();

    private static Point Middle(Visual visual, Visual view) =>
        visual.TranslatePoint(new Point(visual.Bounds.Width / 2, visual.Bounds.Height / 2), view)
        ?? throw new InvalidOperationException($"{visual.Name} is not in the view");

    private static void AddIfApart(
        List<string> problems, string what, Visual mark, Visual label, Visual view, bool bothAxes = false)
    {
        var apart = Middle(mark, view) - Middle(label, view);
        if (Math.Abs(apart.Y) > 1 || (bothAxes && Math.Abs(apart.X) > 1))
        {
            problems.Add(FormattableString.Invariant($"{what} is {apart.X:0.#}, {apart.Y:0.#} px from its label"));
        }
    }

    /// <summary>A stored profile to edit, and one connected device for a new profile, each with 16 channels.</summary>
    private static void PoseProfiles(ProfilesPaneViewModel vm, string[] names)
    {
        var stored = new ProfileDevice
        {
            DeviceName = SeedDeviceName, FriendlyName = LongestDeviceName, DeviceSerialNo = SeedSerialNumber, Channels = [],
        };
        var connected = new NewProfileDeviceItem { Device = SeedSerialDevice(), IsSelected = true };
        for (var i = 0; i < 16; i++)
        {
            stored.Channels.Add(new ProfileChannel { Name = names[i], IsChannelActive = i % 3 == 0 });
            connected.ChannelItems.Add(new NewProfileChannelItem
            {
                Channel = new PosedChannel(names[i], i < 8 ? ChannelType.Analog : ChannelType.Digital),
                IsSelected = i % 3 == 0,
            });
        }
        vm.SelectedProfile = new Profile { Name = "Bench test", Devices = [stored] };
        vm.NewDeviceItems.Add(connected);
        vm.IsDrawerOpen = true;
    }
}
