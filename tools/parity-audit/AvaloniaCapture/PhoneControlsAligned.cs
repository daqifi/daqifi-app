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
    // columns, with each name on one line. OUTPUT STATE drives a real pin, so opening the page must not write it, and one press
    // must write only the state that was pressed. It runs in portrait and in landscape, at font scale
    // 1.0 and 1.3 (FontScale.Max), in its own windows, and saves no screen.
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

                    var profiles = new ProfilesPaneViewModel();
                    PoseProfiles(profiles);
                    var editor = new ProfilesMobileView { DataContext = profiles };
                    InPhoneWindow(editor, width, height, scale, () =>
                    {
                        Report(name, $"{label} edit profile", CheckBoxProblems(editor, 16));
                        profiles.IsNewProfile = true;
                        Pump();
                        Report(name, $"{label} new profile", CheckBoxProblems(editor, 17));
                        profiles.IsDrawerOpen = false;
                    });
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
            if (text.Bounds.Height > 2 * text.FontSize) { problems.Add($"{id} is on more than one line"); }
        }

        var columns = boxes.TakeLast(16).Select(b => Middle(b, view).X - b.Bounds.Width / 2).Distinct().Order().ToList();
        var pitches = columns.Zip(columns.Skip(1), (left, right) => right - left).ToList();
        if (columns.Count < 3 || pitches.Max() - pitches.Min() > 1)
        {
            problems.Add($"the channel boxes start at x = {string.Join(", ", columns)}, not in equal columns");
        }
        return problems;
    }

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
    private static void PoseProfiles(ProfilesPaneViewModel vm)
    {
        var stored = new ProfileDevice { DeviceName = SeedDeviceName, DeviceSerialNo = SeedSerialNumber, Channels = [] };
        var connected = new NewProfileDeviceItem { Device = SeedSerialDevice(), IsSelected = true };
        for (var i = 0; i < 16; i++)
        {
            // DIO8 to DIO15 last: "DIO15" is the widest name a pin has.
            var (channel, type) = i < 8 ? ($"AI{i}", ChannelType.Analog) : ($"DIO{i}", ChannelType.Digital);
            stored.Channels.Add(new ProfileChannel { Name = channel, IsChannelActive = i % 3 == 0 });
            connected.ChannelItems.Add(new NewProfileChannelItem
            {
                Channel = new PosedChannel(channel, type),
                IsSelected = i % 3 == 0,
            });
        }
        vm.SelectedProfile = new Profile { Name = "Bench test", Devices = [stored] };
        vm.NewDeviceItems.Add(connected);
        vm.IsDrawerOpen = true;
    }
}
