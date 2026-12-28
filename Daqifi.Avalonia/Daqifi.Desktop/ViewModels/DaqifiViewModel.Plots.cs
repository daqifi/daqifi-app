using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.ViewModels;

// Downstream-only: no upstream counterpart. The plots of Live Graph, one above the other (issue #1631).
public partial class DaqifiViewModel
{
    /// <summary>
    /// True when the analog channels of the legend are on more than one plot. The channels hold the layout
    /// (<see cref="IChannel.Plot"/>), so it is saved with their settings and with a profile, and this only reads it.
    /// </summary>
    public bool IsPlotSplit { get; private set; }

    private IEnumerable<IChannel> AnalogLegendChannels => LegendChannels.Select(row => row.Channel).Where(channel => channel.IsAnalog);

    /// <summary>The settings of a channel can come back on a pool thread, at a connect.</summary>
    private static void RunOnUiThread(Action action)
    {
        if (App.IsStarted && !Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(action); }
        else { action(); }
    }

    private void RefreshPlots()
    {
        var isSplit = AnalogLegendChannels.Select(channel => channel.Plot).Distinct().Skip(1).Any();
        foreach (var row in LegendChannels) { row.SetSplit(isSplit); }
        ToggleSplitPlotsCommand.NotifyCanExecuteChanged();
        if (IsPlotSplit == isSplit) { return; }
        IsPlotSplit = isSplit;
        OnPropertyChanged(nameof(IsPlotSplit));
    }

    /// <summary>
    /// All channels on one plot, or on a first guess of several: one plot for the volts and one for each scaled
    /// channel, or one for each channel when none is scaled.
    /// The fourth plot takes the rest. The number in a legend row then moves its channel.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSplitPlots))]
    private void ToggleSplitPlots()
    {
        var channels = AnalogLegendChannels.ToList();
        if (IsPlotSplit)
        {
            foreach (var channel in channels) { channel.Plot = 1; }
            return;
        }

        SpreadOverPlots(channels);
    }

    internal static void SpreadOverPlots(IReadOnlyList<IChannel> channels)
    {
        // Volts share the first plot. Each scaled channel can have a unit of its own, and the app does not know it.
        var volts = channels.Where(channel => !channel.AppliesScaling).ToList();
        if (volts.Count < channels.Count) { channels = [.. volts, .. channels.Where(channel => channel.AppliesScaling)]; }
        else { volts = []; }
        for (var i = 0; i < channels.Count; i++)
        {
            // Plot clamps, so the fifth and later ones are on the last plot.
            channels[i].Plot = i < volts.Count ? 1 : 1 + i - Math.Max(volts.Count - 1, 0);
        }
    }

    private bool CanSplitPlots() => AnalogLegendChannels.Skip(1).Any();

    /// <summary>Moves a channel to the next plot, and from the last one to the first.</summary>
    [RelayCommand]
    private static void NextPlot(IChannel? channel)
    {
        if (channel is not null) { channel.Plot = channel.Plot % AbstractChannel.MaxPlots + 1; }
    }
}
