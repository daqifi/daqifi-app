using System.Net;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.View.Prototype;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Both heads: a cleared channel name shows the hardware name, and the box stays empty (#1297) ----
    //
    // The channel's Name falls back to "AI0" when it is blank. A box bound to it would fill itself
    // again while the user types the next name (#681), and no unit test hosts the box. This check
    // clears the NAME box with the keyboard in each pane, then types a new name. It uses its own
    // windows and view-models and saves no screen, so the captures are unchanged.
    private static void CheckChannelNameBox()
    {
        CheckChannelNameBox(new ChannelsPanePrototype(), 720, 480);
        CheckChannelNameBox(new ChannelsMobileView(), 384, 800);
    }

    private static void CheckChannelNameBox(UserControl view, int width, int height)
    {
        var name = $"channel-name-box {view.GetType().Name}";
        var vm = new ChannelsPaneViewModel();
        view.DataContext = vm;
        var host = new Window
        {
            SizeToContent = SizeToContent.Manual,
            WindowDecorations = WindowDecorations.None,
            Content = view,
        };
        try
        {
            Resize(host, width, height);
            var device = new DaqifiStreamingDevice(IPAddress.Loopback, 9760, "Nyquist 1 E898");
            var channel = new AnalogChannel(device, new Daqifi.Core.Channel.AnalogChannel(0)) { Name = "Temp" };
            var tile = new ChannelTileViewModel(channel, vm, "", false);
            vm.AnalogInputs.Add(tile);
            vm.TotalAnalogCount = 1;
            vm.HasConnectedDevice = true;
            vm.OpenSettingsCommand.Execute(tile);
            Pump();

            var box = view.GetVisualDescendants().OfType<TextBox>()
                .Single(t => AutomationProperties.GetName(t) == "Channel name");
            box.Focus();
            box.SelectAll();
            host.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            Pump();
            var cleared = (box.Text ?? "", tile.Name, box.PlaceholderText);
            host.KeyTextInput("K");
            host.KeyTextInput("iln");
            Pump();
            var typed = (box.Text ?? "", tile.Name);

            var problem = cleared != ("", "AI0", "AI0") ? $"after the clear, the box, the tile and the placeholder are {cleared}"
                : typed != ("Kiln", "Kiln") ? $"after a new name, the box and the tile are {typed}"
                : null;
            if (problem is not null) { _failed = true; }
            Console.WriteLine(problem is null
                ? $"[OK]   {name}: a cleared name shows AI0, and the box stays empty for the next name"
                : $"[FAIL] {name}: {problem}");
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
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
