using System.ComponentModel;
using System.Reflection;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The live plot of a <see cref="DaqifiViewModel"/> in a test, connected as the window's start
/// connects it: the view model hears its changes, and the start of a run clears it.
/// </summary>
internal sealed class LivePlotFeed : IDisposable
{
    private readonly PlotLogger _plot = new();

    public LivePlotFeed(DaqifiViewModel viewModel)
    {
        typeof(DaqifiViewModel).GetProperty(nameof(DaqifiViewModel.Plotter))!.SetValue(viewModel, _plot);
        _plot.PropertyChanged += typeof(DaqifiViewModel)
            .GetMethod("OnPlotChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<PropertyChangedEventHandler>(viewModel);
        LoggingManager.Instance.AddLogger(_plot);
    }

    public void Dispose() => LoggingManager.Instance.Loggers.Remove(_plot);

    /// <summary>Puts one sample on the plot, as the render tick does.</summary>
    public void Sample()
    {
        _plot.Log(new DataSample
        {
            ChannelName = "AI0",
            DeviceName = "Nyquist",
            DeviceSerialNo = "SN-1",
            Type = ChannelType.Analog,
            Color = "#FFD32F2F",
            Value = 1.25,
            TimestampTicks = 638000000000000000
        });
        _plot.DrainPendingSamples();
    }
}
