using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;

// --scripted custom-board: no board. The app connects to a simulated board that is not a Nyquist and describes itself.

internal static partial class HeadlessBench
{
    private static void RunCustomBoardRow(Window main, DaqifiViewModel shell)
    {
        // It ends with the process.
        _ = new CustomBoard(BoardAddress, BoardPort);
        var device = ConnectSimulated(shell);
        try
        {
            shell.SelectedIndex = DevicesTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(500));
            var devices = main.GetVisualDescendants().OfType<Control>().Select(c => c.DataContext).OfType<DevicesPaneViewModel>().First();
            devices.OpenSettingsCommand.Execute(devices.Devices[0]);
            PumpFor(TimeSpan.FromMilliseconds(500));
            Step(1, "CUSTOM", "name", devices.SelectedTile?.DeviceTypeDisplay == "Pump rig", $"the device is {DeviceLabels.For(device)}", Capture(main, "custom-1-device"));
            devices.CloseSettingsCommand.Execute(null);

            shell.SelectedIndex = ChannelsTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(500));
            var channels = main.GetVisualDescendants().OfType<Control>().Select(c => c.DataContext).OfType<ChannelsPaneViewModel>().First();
            var pressure = channels.AnalogInputs.First(tile => tile.Channel.Index == 19);
            channels.ToggleChannelCommand.Execute(pressure);
            Pump();
            StartSimulated(shell);
            PumpFor(TimeSpan.FromSeconds(1));
            var reads = ChannelValueFormatter.Format(pressure.Channel);
            Step(1, "CUSTOM", "sensor", pressure.Channel.Name == "Pump pressure" && reads.EndsWith(" psi", StringComparison.Ordinal),
                $"{pressure.Channel.Name} reads {reads}", Capture(main, "custom-2-channels"));

            shell.SelectedIndex = LiveGraphTabIndex;
            PumpFor(TimeSpan.FromSeconds(6));
            Capture(main, "custom-3-live");
            StopSimulated(shell);
        }
        finally
        {
            StopAndDisconnect(shell);
        }
    }
}
