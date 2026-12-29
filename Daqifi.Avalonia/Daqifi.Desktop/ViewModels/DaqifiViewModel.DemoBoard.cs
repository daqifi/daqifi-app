using CommunityToolkit.Mvvm.Input;
using Daqifi.Demo;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.View;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.ViewModels;

// Downstream-only: no upstream counterpart.
public partial class DaqifiViewModel
{
    /// <summary>The inputs that TRY THE DEMO turns on: a vibration, a slow drift and a clean tone.</summary>
    private const int DemoInputs = 3;

    /// <summary>
    /// TRY THE DEMO: connects the <see cref="DemoBoard"/>, turns on its first inputs and starts a live preview, so a
    /// person with no board sees moving signals after one click. It records nothing until the user turns on REC.
    /// </summary>
    /// <remarks>
    /// When the board comes back with the inputs that the user chose before, those stay. From the Devices tab it goes
    /// to Live Graph, where the signals are.
    /// </remarks>
    [RelayCommand]
    private async Task TryDemoAsync()
    {
        try
        {
            var device = DemoBoard.CreateDevice();
            if (!(await ConnectionManager.Instance.Connect(device)).IsConnected)
            {
                ReportDemoProblem(device.LastConnectError);
                return;
            }

            if (!device.DataChannels.Any(channel => channel.IsActive))
            {
                var inputs = device.DataChannels
                    .Where(channel => channel is { Type: ChannelType.Analog, IsOutput: false, Index: < DemoInputs })
                    .ToList();
                device.AddChannels(inputs);
                foreach (var input in inputs) { LoggingManager.Instance.Subscribe(input); }
            }
        }
        catch (Exception ex)
        {
            ReportDemoProblem(ex);
            return;
        }

        SelectedIndex = LiveGraphTabIndex;
        StartLiveView();
    }

    private void ReportDemoProblem(Exception? ex)
    {
        _appLogger.Warning(ex ?? new InvalidOperationException("no reason given"), "The demo board did not connect.");
        _ = _dialogService.ShowDialogAsync<ErrorDialog>(
            this, new ErrorDialogViewModel("The demo board did not start. Restart DAQiFi and try again."));
    }
}
