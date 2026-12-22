using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: a channel that goes on or off does not move the list below the finger (#1287) ----
    //
    // Only an active tile had a value line, and all tiles of a section share one row height. So the
    // first channel to go on made all 16 tiles higher, the last to go off made them lower, and the next
    // quick tap selected a different channel (seen on a Galaxy A16).
    //
    // This check hosts the phone Channels view with 16 analog and 16 digital tiles. With 0, 1 and 16
    // channels on in each section, then all off again, each tile, section title and button must have
    // the bounds that it had with all channels off. It runs in portrait and in landscape, at font
    // scale 1.0 and 1.3 (FontScale.Max). It also requires that a tile that is off gives a screen reader
    // only its name and its type, with no empty and no old value. Like channel-settings-in-view, it uses
    // its own window and view-model and saves no screen, so the captures are unchanged.
    private static void CheckChannelTilesStayPut()
    {
        const string name = "channel-tiles-stay-put";
        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                foreach (var (width, height) in new[] { (384, 800), (820, 360) })
                {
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
                        FontScale.Apply(host.Resources, scale);
                        Resize(host, width, height);
                        var label = $"{width}x{height} font {scale.ToString("0.0", CultureInfo.InvariantCulture)}";
                        var problem = MovedTile(view, vm);
                        if (problem is not null) { _failed = true; }
                        Console.WriteLine(problem is null
                            ? $"[OK]   {name} {label}: no tile, title or button moves when channels go on or off"
                            : $"[FAIL] {name} {label}: {problem}");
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

    private static string? MovedTile(ChannelsMobileView view, ChannelsPaneViewModel vm)
    {
        SetActiveChannels(vm, 0, 0);
        var allOff = TileListBounds(view);
        if (allOff.Count(b => b.Key.StartsWith("AI", StringComparison.Ordinal)) != 16
            || allOff.Count(b => b.Key.StartsWith("DIO", StringComparison.Ordinal)) != 16
            || !allOff.ContainsKey("SelectAllAnalogChannels") || !allOff.ContainsKey("DIGITAL IN"))
        {
            return $"found only {string.Join(", ", allOff.Keys)}";
        }

        foreach (var (analog, digital) in new[] { (1, 0), (0, 1), (16, 16), (0, 0) })
        {
            SetActiveChannels(vm, analog, digital);
            foreach (var (item, bounds) in TileListBounds(view))
            {
                if (bounds != allOff[item])
                {
                    return $"with {analog} analog and {digital} digital on, {item} is at {bounds}, " +
                           $"and at {allOff[item]} with all off";
                }
            }
        }

        // All channels are off again, after each had a value.
        foreach (var tile in vm.AnalogInputs.Concat(vm.DigitalInputs))
        {
            var read = view.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => ReferenceEquals(t.DataContext, tile) && t.IsEffectivelyVisible && t.TemplatedParent is null)
                .Select(t => ControlAutomationPeer.CreatePeerForElement(t))
                .Where(p => p.IsControlElement())
                .Select(p => p.GetName())
                .ToList();
            if (!read.SequenceEqual([tile.Name, tile.FooterLabel]))
            {
                return $"{tile.Name} is off, and a screen reader reads '{string.Join("', '", read)}'";
            }
        }
        return null;
    }

    /// <summary>Sets the first channels of each section on and the others off, as a tap does.</summary>
    private static void SetActiveChannels(ChannelsPaneViewModel vm, int analog, int digital)
    {
        for (var i = 0; i < 16; i++)
        {
            ((PosedChannel)vm.AnalogInputs[i].Channel).SetActive(i < analog);
            ((PosedChannel)vm.DigitalInputs[i].Channel).SetActive(i < digital);
        }
        Pump();
    }

    /// <summary>The place in the view of each tile, section title and list button, by name.</summary>
    private static Dictionary<string, Rect> TileListBounds(ChannelsMobileView view)
    {
        var bounds = new Dictionary<string, Rect>();
        foreach (var control in view.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible))
        {
            var item = control switch
            {
                Border b when b.Classes.Contains("channelTile") => AutomationProperties.GetAutomationId(b),
                TextBlock t when t.Classes.Contains("sectionLabel") => t.Text,
                Button b when AutomationProperties.GetAutomationId(b) is "SelectAllAnalogChannels" or "ClearAllChannels"
                    => AutomationProperties.GetAutomationId(b),
                _ => null,
            };
            if (item is not null && control.TranslatePoint(default, view) is { } topLeft)
            {
                bounds.Add(item, new Rect(topLeft, control.Bounds.Size));
            }
        }
        return bounds;
    }
}
