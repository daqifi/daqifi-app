using System.Globalization;
using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Channel;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.View.Prototype;
using Daqifi.Desktop.ViewModels;
using OxyPlot;
using OxyPlot.Series;

internal static partial class AvaloniaCapture
{
    // ---- A device name of the longest length shows its start and its end (#1429) ----
    //
    // A name has up to 31 characters. When two connected boards have the same name, a part of the
    // serial comes after it, and only that part tells the boards apart. The Devices tile drew the
    // text below its USB badge, and an ellipsis at the end removed the part of the serial.
    //
    // Each place gets the longest name with such a part. The text must stay in its box and in each
    // control around it, and what it shows must start and end as the name does: an ellipsis can be
    // in the middle only. As with channel-settings-in-view, the check uses its own windows and
    // view-models and saves no screen, so the captures are unchanged.
    private const string LongDeviceName = "Kiln 4 third floor, left oven B (1A2B)";

    private static void CheckLongDeviceNames()
    {
        ChannelsPaneViewModel Channels(bool twoDevices)
        {
            var vm = new ChannelsPaneViewModel(new StreamWaitsForInput());
            for (var i = 0; i < 16; i++)
            {
                vm.AnalogInputs.Add(new ChannelTileViewModel(
                    new PosedChannel($"AI{i}", ChannelType.Analog), vm, LongDeviceName, twoDevices));
            }
            vm.TotalAnalogCount = 16;
            vm.DeviceName = LongDeviceName;
            vm.HasConnectedDevice = true;
            vm.HasMultipleDevices = twoDevices;
            if (twoDevices) { vm.ConnectedDeviceNames.Add(LongDeviceName); }
            return vm;
        }

        foreach (var drawer in new[] { false, true })
        {
            CheckLongName($"desktop Devices {(drawer ? "drawer" : "tile")}", 1000, 700, 1.0, () =>
            {
                var vm = new DevicesPaneViewModel(null);
                var device = new DaqifiStreamingDevice(IPAddress.Loopback, 9760, "") { FriendlyName = LongDeviceName };
                var tile = new DeviceTileViewModel(device);
                vm.Devices.Add(tile);
                vm.HasConnectedDevice = true;
                if (drawer) { vm.OpenSettingsCommand.Execute(tile); }
                return new DevicesPanePrototype { DataContext = vm };
            });
        }

        foreach (var twoDevices in new[] { false, true })
        {
            var devices = twoDevices ? "two devices" : "one device";
            CheckLongName($"desktop Channels, {devices}", 1000, 700, 1.0,
                () => new ChannelsPanePrototype { DataContext = Channels(twoDevices) });
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                foreach (var (width, height) in new[] { (360, 740), (820, 360) })
                {
                    CheckLongName($"phone Channels, {devices}", width, height, scale,
                        () => new ChannelsMobileView { DataContext = Channels(twoDevices) });
                }
            }
        }

        // The rows alone, at the width of the legend and at a width that has no room for the name.
        CheckLongName("Live Graph legend row", 180, 60, 1.0, () => Row(new LiveGraphPane(),
            new LegendChannelViewModel(new PosedChannel("AI0", ChannelType.Analog), LongDeviceName)));
        CheckLongName("Logged Data statistics row", 180, 60, 1.0, () => Row(new LoggedDataPanePrototype(),
            new LoggedSeriesLegendItem("AI0", "AI0", "1", OxyColors.Red, true, new LineSeries(), new PlotModel())
            { DeviceLabel = LongDeviceName }, "StatsRows"));
    }

    /// <summary>One row of the list in <paramref name="pane"/> that shows items of the type of <paramref name="item"/>.</summary>
    private static Control Row(Control pane, object item, string? listName = null)
    {
        var list = pane.GetLogicalDescendants().OfType<ItemsControl>()
            .First(l => listName is null ? l.ItemTemplate is IDataTemplate && LegendRowTemplate(l) : l.Name == listName);
        return new ContentControl
        {
            Content = item,
            ContentTemplate = list.ItemTemplate,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
        };
    }

    /// <summary>The Live Graph legend is the only list whose own styles name its value text.</summary>
    private static bool LegendRowTemplate(ItemsControl list) =>
        list.Styles.OfType<Avalonia.Styling.Style>().Any(s => s.Selector?.ToString()?.Contains("legendValue", StringComparison.Ordinal) == true);

    private static void CheckLongName(string place, int width, int height, double scale, Func<Control> create)
    {
        const string name = "long-device-names";
        var label = $"{place}, {width}x{height} font {scale.ToString("0.0", CultureInfo.InvariantCulture)}";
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
                var texts = host.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && t.Text is LongDeviceName or "CONNECTED")
                    .ToList();
                var problems = texts.Select(t => LongNameProblem(t, host)).OfType<string>().Distinct().ToList();
                if (texts.All(t => t.Text != LongDeviceName)) { problems.Add("the name does not show"); }
                if (problems.Count > 0) { _failed = true; }
                Console.WriteLine(problems.Count == 0
                    ? $"[OK]   {name} {label}: {string.Join(", ", texts.Select(ShownText).Distinct())}"
                    : $"[FAIL] {name} {label}: {string.Join("; ", problems)}");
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

    /// <summary>Null when the text is in its box and in each control around it, and shows its start and its end.</summary>
    private static string? LongNameProblem(TextBlock text, Window host)
    {
        var widest = text.TextLayout.TextLines.Max(l => l.Width);
        var shown = ShownText(text);
        if (widest > text.Bounds.Width + 0.5)
        {
            return string.Create(CultureInfo.InvariantCulture, $"'{shown}' needs {widest:0} px, has {text.Bounds.Width:0} px");
        }

        var right = text.TranslatePoint(new Point(widest, 0), host)!.Value.X;
        foreach (var around in text.GetVisualAncestors().OfType<Control>())
        {
            var edge = around.TranslatePoint(new Point(around.Bounds.Width, 0), host)!.Value.X;
            if (right > edge + 0.5)
            {
                return string.Create(CultureInfo.InvariantCulture, $"'{shown}' ends at x = {right:0}, and the {around.GetType().Name} around it at {edge:0}");
            }
        }

        return shown.StartsWith(text.Text![..6], StringComparison.Ordinal) && shown.EndsWith(text.Text![^6..], StringComparison.Ordinal)
            ? null
            : $"the name shows as '{shown}'";
    }
}
