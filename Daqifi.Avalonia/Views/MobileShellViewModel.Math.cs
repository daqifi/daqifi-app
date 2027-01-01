using System.Collections.Concurrent;
using Avalonia.Media;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Channel;
using Daqifi.SignalLab;

namespace Daqifi.Avalonia.Views;

// The math channels on the graph of the phone. The lab computes them on its own thread, and only from samples of the run.
public partial class MobileShellViewModel
{
    /// <summary>A trace for each math channel that had its inputs in this run. A hidden one goes on, so it has its history when it shows again.</summary>
    private ConcurrentDictionary<SignalKey, ChannelSeries> _mathSeries = new();

    /// <summary>A math value has the device time of its inputs, so it goes on the time axis as they do.</summary>
    /// <param name="sample">The value.</param>
    /// <param name="traces">The traces of the run.</param>
    /// <param name="start">The device time of the first sample of the run, or null before it.</param>
    private static void PlotMath(DataSample sample, ConcurrentDictionary<SignalKey, ChannelSeries> traces, long? start)
    {
        if (start is not { } first || !traces.TryGetValue(new SignalKey(sample.DeviceSerialNo, sample.ChannelName), out var series)) { return; }
        series.ScaledDecimals = sample.ScaledDecimals;
        series.Append(sample.Value, TimeSpan.FromTicks(sample.TimestampTicks - first).TotalSeconds, sample.IsScaled);
    }

    /// <summary>
    /// Gives each math channel that runs a trace, and shows the ones that the user did not hide. After a stop the traces
    /// stay, as those of the inputs do.
    /// </summary>
    private void ShowMathTraces()
    {
        // A start puts the inputs there first, and their colours with them.
        if (Series.Count == 0) { return; }
        var shown = new HashSet<ChannelSeries>();
        foreach (var channel in SignalLab.Math.Channels)
        {
            if (channel.Output is not { } key) { continue; }
            if (!_mathSeries.TryGetValue(key, out var series))
            {
                if (channel.Task is null || RunningBoards.FirstOrDefault(b => b.Device.DeviceSerialNo == key.DeviceSerial) is not { } board) { continue; }
                var color = UnusedColor(Color.Parse(channel.Definition.Color).ToUInt32(), [.. Series.Select(other => other.ColorArgb)]);
                series = new ChannelSeries(channel.Name + board.Run!.LegendSuffix, color, PlotCapacityOf(board));
                _mathSeries[key] = series;
            }

            if (channel.IsVisible) { shown.Add(series); }
        }

        foreach (var series in _mathSeries.Values)
        {
            if (!shown.Contains(series)) { Series.Remove(series); }
            else if (!Series.Contains(series)) { Series.Insert(Series.TakeWhile(other => !other.IsDigital).Count(), series); }
        }
    }

    private void RemoveMathTraces(string deviceSerial)
    {
        foreach (var key in _mathSeries.Keys.Where(key => key.DeviceSerial == deviceSerial))
        {
            if (_mathSeries.TryRemove(key, out var series)) { Series.Remove(series); }
        }
    }
}
