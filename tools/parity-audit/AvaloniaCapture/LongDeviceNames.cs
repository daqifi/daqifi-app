using System.Globalization;
using System.Net;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.View.Prototype;
using Daqifi.Desktop.ViewModels;
using OxyPlot;
using OxyPlot.Series;

internal static partial class AvaloniaCapture
{
    // ---- Two boards with one long name look different on each screen (#1429) ----
    //
    // A name has up to 31 characters. When two connected boards have the same name, a part of the
    // serial comes after it, and only that part tells the boards apart. The Devices tile drew a long
    // name below its USB badge, and other places cut the end of the text, so both boards looked the same.
    //
    // Each place shows two boards, with the labels that DeviceLabels makes for them: a pair whose
    // serials end differently, a pair that needs the full serial, and a pair with no name of its own.
    // The rows go over the widths 180 to 400, with short and long channel names. Each text must stay in
    // each control around it, must not touch another text, and must show the whole serial (or its part
    // that differs, in a row of one line). The two boards must look different. As
    // with channel-settings-in-view, the check uses its own windows and view-models and saves no
    // screen, so the captures are unchanged.
    private static void CheckLongDeviceNames()
    {
        foreach (var name in new[] { "Kiln 4 third floor, left oven B", "WEST WING MONITOR WAREHOUSE 001" })
        {
            foreach (var (first, second) in new[] { ("125080", "129176"), ("281474976770200", "562949953480856") })
            {
                CheckLongNames(DeviceLabels.TogetherInPieces([(name, first), (name, second)]));
            }
        }
        CheckLongNames(DeviceLabels.TogetherInPieces([("Nyquist 1 E898", "125080"), ("Nyquist 1 F898", "129176")]));
        // A log that states no serial: that device has the name only.
        CheckLongNames(DeviceLabels.TogetherInPieces([("Kiln 4 third floor, left oven B", "Unknown"), ("Kiln 4 third floor, left oven B", "125080")]));
    }

    private static void CheckLongNames(IReadOnlyList<DeviceLabel> labels)
    {
        string[] channelNames = ["AI0", "Temperature probe west", "Exhaust gas temperature thermocouple type K cylinder 3"];

        ChannelsPaneViewModel Channels(IReadOnlyList<DeviceLabel> devices, string name = "AI0")
        {
            var vm = new ChannelsPaneViewModel(null)
            {
                TotalAnalogCount = 4, DeviceName = devices[0].Text, HasConnectedDevice = true, HasMultipleDevices = devices.Count > 1,
            };
            foreach (var device in devices)
            {
                vm.ConnectedDeviceNames.Add(device.Text);
                foreach (var channel in new[] { name, "AI1" })
                {
                    var posed = new PosedChannel(channel, ChannelType.Analog) { Pin = channel == "AI1" ? "AI1" : "AI0" };
                    posed.SetActive(channel == "AI1");
                    vm.AnalogInputs.Add(new ChannelTileViewModel(posed, vm, device, devices.Count > 1));
                }
            }
            return vm;
        }

        DevicesPanePrototype Devices(int? drawer)
        {
            var vm = new DevicesPaneViewModel(null) { HasConnectedDevice = true };
            foreach (var label in labels)
            {
                var device = new DaqifiStreamingDevice(IPAddress.Loopback, 9760, "") { FriendlyName = label.Name };
                typeof(AbstractStreamingDevice).GetProperty("LabelSuffix", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(device, label.Serial);
                vm.Devices.Add(new DeviceTileViewModel(device));
            }
            if (drawer is { } index) { vm.OpenSettingsCommand.Execute(vm.Devices[index]); }
            return new DevicesPanePrototype { DataContext = vm };
        }

        CheckLongName("desktop Devices tiles", labels, 1000, 700, 1.0, () => Devices(null));
        CheckLongName("desktop Devices drawer", labels, 1000, 700, 1.0, () => Devices(1));
        foreach (var channel in channelNames)
        {
            CheckLongName($"desktop Channels, {channel}", labels, 1000, 700, 1.0,
                () => new ChannelsPanePrototype { DataContext = Channels(labels, channel) });
        }
        foreach (var scale in new[] { 1.0, FontScale.Max })
        {
            foreach (var (width, height) in new[] { (320, 640), (360, 740), (820, 360) })
            {
                CheckLongName("phone Channels, one device", [labels[0]], width, height, scale,
                    () => new ChannelsMobileView { DataContext = Channels([labels[0]]) });
                foreach (var channel in channelNames)
                {
                    CheckLongName($"phone Channels, {channel}", labels, width, height, scale,
                        () => new ChannelsMobileView { DataContext = Channels(labels, channel) });
                }
            }
        }

        // The rows alone, in a narrow width: the panes need the shell of the main window.
        var legend = new LiveGraphPane().GetLogicalDescendants().OfType<ItemsControl>()
            .Single(l => l.Styles.OfType<Avalonia.Styling.Style>().Any(s => s.Selector?.ToString()?.Contains("legendValue", StringComparison.Ordinal) == true));
        var statistics = new LoggedDataPanePrototype().GetLogicalDescendants().OfType<ItemsControl>().Single(l => l.Name == "StatsRows");
        foreach (var scale in new[] { 1.0, FontScale.Max })
        {
            foreach (var channel in channelNames)
            {
                for (var width = 180; width <= 400; width += 20)
                {
                    CheckLongName($"Live Graph legend, {channel}", labels, width, 160, scale, () => new ItemsControl
                    {
                        ItemTemplate = legend.ItemTemplate,
                        ItemsSource = labels.Select(l => new LegendChannelViewModel(new PosedChannel(channel, ChannelType.Analog), l)).ToList(),
                    });
                    // Without the styles of the pane, so the numbers take little of the width.
                    CheckLongName($"Logged Data statistics, {channel}", labels, width, 60, scale, () => new ItemsControl
                    {
                        ItemTemplate = statistics.ItemTemplate,
                        ItemsSource = labels.Select(l => new LoggedSeriesLegendItem(
                            channel, channel, "1", OxyColors.Red, true, new LineSeries(), new PlotModel()) { DeviceParts = l }).ToList(),
                    });
                }
            }
        }
    }

    private static void CheckLongName(
        string place, IReadOnlyList<DeviceLabel> labels, int width, int height, double scale, Func<Control> create)
    {
        const string name = "long-device-names";
        var label = $"{place}, {width}x{height} font {scale.ToString("0.0", CultureInfo.InvariantCulture)}, {labels[0]}";
        try
        {
            var view = create();
            var context = view.DataContext as IDisposable;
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
                Pump();
                // Not the placeholder of the NAME box, which is empty here because there is no shell.
                var texts = host.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && t.FindAncestorOfType<TextBox>() is null).ToList();
                var problems = new List<string>();
                var shown = labels.ToDictionary(l => l, _ => new HashSet<string>());
                foreach (var device in labels)
                {
                    // The two-piece control, and the places that wrap the full text.
                    foreach (var pieces in host.GetVisualDescendants().OfType<DeviceNameText>().Where(d => d.IsEffectivelyVisible && d.Label.Text == device.Text))
                    {
                        Add(device, [.. pieces.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible)]);
                    }
                    foreach (var text in texts.Where(t => t.Text == device.Text)) { Add(device, [text]); }
                }

                void Add(DeviceLabel device, IReadOnlyList<TextBlock> blocks)
                {
                    shown[device].Add(string.Join(" ", blocks.Select(ShownText)));
                    var text = string.Concat(blocks.Select(ShownText));
                    if (!text.EndsWith(device.Serial, StringComparison.Ordinal) && !(device.ShortSerial.Length > 0 && text.EndsWith(device.ShortSerial, StringComparison.Ordinal)))
                    {
                        problems.Add($"{device} shows as '{shown[device].Last()}'");
                    }
                    foreach (var block in blocks)
                    {
                        if (OutOfAControl(block, host) is { } outside) { problems.Add(outside); }
                        problems.AddRange(texts.Where(t => t != block && Drawn(t, host).Intersects(Drawn(block, host).Deflate(0.5)))
                            .Select(t => $"'{ShownText(block)}' is over '{ShownText(t)}'"));
                    }
                }

                problems.AddRange(texts.Where(t => t.Text == "CONNECTED").Select(t => OutOfAControl(t, host)).OfType<string>());
                // The drawer shows one of the two, and its tiles show both.
                if (shown.Values.Any(s => s.Count == 0)) { problems.Add("a name does not show"); }
                if (labels.Count == 2 && shown[labels[0]].Overlaps(shown[labels[1]])) { problems.Add("the two devices look the same"); }
                if (problems.Count > 0) { _failed = true; }
                Console.WriteLine(problems.Count == 0
                    ? $"[OK]   {name} {label}: {string.Join(" | ", shown.Values.SelectMany(s => s))}"
                    : $"[FAIL] {name} {label}: {string.Join("; ", problems.Distinct())}");
            }
            finally
            {
                host.Close();
                view.DataContext = null;
                context?.Dispose();
                Pump();
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name} {label}: {ex}");
        }
    }

    /// <summary>Where the lines of the text are drawn, which can be wider than its box.</summary>
    private static Rect Drawn(TextBlock text, Window host) => new(
        text.TranslatePoint(default, host) ?? default,
        new Size(text.TextLayout.TextLines.Max(l => l.Width), text.TextLayout.Height));

    /// <summary>Null when the text is in its box and in each control around it.</summary>
    private static string? OutOfAControl(TextBlock text, Window host)
    {
        var drawn = Drawn(text, host);
        foreach (var around in text.GetVisualAncestors().OfType<Control>().Prepend(text))
        {
            var edge = (around.TranslatePoint(default, host) ?? default) + new Point(around.Bounds.Width, around.Bounds.Height);
            // A list can be higher than its scroller, so only the right edge counts from there on.
            if (drawn.Right > edge.X + 0.5 || (drawn.Bottom > edge.Y + 0.5 && !text.GetVisualAncestors().OfType<ScrollViewer>().Any()))
            {
                return string.Create(CultureInfo.InvariantCulture,
                    $"'{ShownText(text)}' ends at {drawn.Right:0}, {drawn.Bottom:0}, and the {around.GetType().Name} at {edge.X:0}, {edge.Y:0}");
            }
        }

        return null;
    }
}
