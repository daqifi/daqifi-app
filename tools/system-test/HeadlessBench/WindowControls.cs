using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;
using OxyPlot;
using OxyPlot.Series;

// Find a control in the window, click it, and read what it shows.

internal static partial class HeadlessBench
{
    /// <summary>Positions in MainWindow's nav TabControl, whose SelectedIndex binds
    /// <c>DaqifiViewModel.SelectedIndex</c>: 0 Live Graph, 1 Logged Data, 2 Channels, 3 Devices.</summary>
    private const int LiveGraphTabIndex = 0;
    private const int LoggedDataTabIndex = 1;
    private const int ChannelsTabIndex = 2;
    private const int DevicesTabIndex = 3;

    /// <summary>Open the Devices drawer on a device, as clicking its tile does. Also what seeds the
    /// drawer's NAME box and points SetFriendlyNameCommand at the device (it reads
    /// DaqifiViewModel.SelectedDevice, which OpenSettings sets).</summary>
    private static void OpenDeviceDrawer(DevicesPaneViewModel pane, IStreamingDevice device)
    {
        // The pane rebuilds its tiles from ConnectionManager on a posted notification, so a device
        // that has only just connected may not have one yet. Executing the command with a null tile
        // would close the drawer and leave the shell's SelectedDevice pointing at the previous one,
        // which is a confusing way to fail a rename.
        PumpUntil(() => pane.Devices.Any(t => ReferenceEquals(t.Device, device)), TimeSpan.FromSeconds(5));
        pane.OpenSettingsCommand.Execute(pane.Devices.FirstOrDefault(t => ReferenceEquals(t.Device, device)));
        Pump();
    }

    /// <summary>The pane's live tile for a channel, from whichever section it is shelved in. Always
    /// re-fetch after a change that can re-shelve it: the pane disposes and rebuilds every tile.</summary>
    private static ChannelTileViewModel? FindTile(ChannelsPaneViewModel pane, IChannel channel) =>
        pane.AnalogInputs.Concat(pane.DigitalInputs).Concat(pane.DigitalOutputs)
            .FirstOrDefault(t => ReferenceEquals(t.Channel, channel));

    /// <summary>
    /// A real left click at the centre of <paramref name="target"/>: <c>MouseDown</c> and
    /// <c>MouseUp</c> on the headless window, so the click is hit-tested and routed through the
    /// same pointer pipeline as a mouse click. Returns where the click landed, for the evidence.
    /// </summary>
    /// <remarks>The drawer scrolls, so the target is brought into view first; a click on a point
    /// outside the viewport would land on whatever is drawn there instead. A disabled control is
    /// not hit-testable, so a click on one reports the element under it.</remarks>
    private static string Click(Window main, Control target)
    {
        target.BringIntoView();
        PumpFor(TimeSpan.FromMilliseconds(200));
        var centre = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), main)
            ?? throw new InvalidOperationException(
                $"'{AutomationProperties.GetAutomationId(target)}' is not in the window, so it cannot be clicked");
        var hit = main.InputHitTest(centre) as Visual;
        var onTarget = hit is not null && (ReferenceEquals(hit, target) || target.IsVisualAncestorOf(hit));
        main.MouseDown(centre, MouseButton.Left);
        main.MouseUp(centre, MouseButton.Left);
        PumpFor(TimeSpan.FromMilliseconds(300));
        return $"at ({centre.X:0},{centre.Y:0}), landed on {(onTarget ? "the button" : hit?.GetType().Name ?? "nothing")}";
    }

    /// <summary>The control the app tagged with <paramref name="id"/>. Reading the same
    /// <c>AutomationProperties.AutomationId</c> a UI-automation script would means a row and a
    /// FlaUI selector cannot drift apart silently.</summary>
    private static Control? ByAutomationId(Window w, string id) =>
        w.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == id);

    /// <summary>Whether the plot view that draws <paramref name="model"/> is on screen (#616: a plot
    /// with nothing to draw is hidden, and the pane's empty state shows in its place). Null when no
    /// view in the window draws that model, so a "hidden" check cannot pass on a view that was
    /// never built.</summary>
    private static bool? PlotShown(Window main, PlotModel model) =>
        main.GetVisualDescendants().OfType<OxyPlot.Avalonia.PlotView>()
            .FirstOrDefault(v => ReferenceEquals(v.Model, model))?.IsEffectivelyVisible;

    private static bool? TextShown(Window main, string text) =>
        main.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Text == text)?.IsEffectivelyVisible;

    private static string Shown(bool? shown) => shown?.ToString() ?? "NO VIEW FOUND";

    /// <summary>Every point a plot model is actually drawing. <c>LineSeries.ItemsSource</c> is where
    /// <c>DatabaseLogger.SetupUiCollections</c> puts the downsampled buckets; <c>Points</c> is the
    /// other way of filling a LineSeries and is left empty by this path, so read both.</summary>
    private static IEnumerable<DataPoint> Drawn(PlotModel model) =>
        model.Series.OfType<LineSeries>()
            .SelectMany(s => s.ItemsSource?.OfType<DataPoint>() ?? s.Points);

    /// <summary>One key down and up on the headless window, so the focused control's own key
    /// handling runs — not a property write that skips it.</summary>
    private static void PressKey(Window main, Key key, PhysicalKey physical)
    {
        main.KeyPress(key, RawInputModifiers.None, physical, null);
        main.KeyRelease(key, RawInputModifiers.None, physical, null);
        Pump();
    }

    /// <summary>The list of sessions in the Logged Data pane.</summary>
    private static ListBox? SessionList(Window main) =>
        main.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(l => l.Name == "SessionList");
}
