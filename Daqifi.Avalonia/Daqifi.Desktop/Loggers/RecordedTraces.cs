using Daqifi.Desktop.Device;
using OxyPlot;
using OxyPlot.Series;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// The traces of a recording and their legend, for the desktop's Logged Data pane and for the phone's
/// viewer. The names, colours, dashes, units and device labels are decided here, so both show the same.
/// </summary>
/// <param name="Series">One line for each channel, with no points yet.</param>
/// <param name="Legend">The legend item of each line, in the same order.</param>
/// <param name="AnalogUnits">The unit of each analog line, for <see cref="PlotModelFactory.LabelAnalogAxis"/>.</param>
internal sealed record RecordedTraces(
    List<LineSeries> Series, List<LoggedSeriesLegendItem> Legend, IReadOnlyList<string?> AnalogUnits)
{
    /// <summary>Makes the traces. It reads the database, so call it on a background thread.</summary>
    /// <param name="repository">Reads the units and the device labels that the recording stored.</param>
    /// <param name="session">The recording.</param>
    /// <param name="channels">All channels of the recording, in the order to draw them.</param>
    /// <param name="model">The plot that the legend items update. The lines are not added to it.</param>
    /// <param name="overview">The logger whose overview follows the legend, or null when there is none (phone).</param>
    /// <param name="isDrawn">Says no for a channel that gets no trace. Null: each channel gets one.</param>
    /// <param name="namesOnlyDevice">
    /// Whether the tracker also names the device of a recording that has only one. The phone leaves it
    /// out (#1129): it is nearly always one board, and "AI1 (Nyquist 1 E898)" then says nothing new.
    /// </param>
    internal static RecordedTraces Make(
        SessionDataRepository repository,
        LoggingSession session,
        IReadOnlyList<SessionChannelInfo> channels,
        PlotModel model,
        DatabaseLogger? overview = null,
        Func<SessionChannelInfo, bool>? isDrawn = null,
        bool namesOnlyDevice = true)
    {
        var recorded = repository.LoadRecordedChannels(session.ID);
        var analogUnit = session.AnalogValuesAreRawCounts ? DatabaseLogger.RAW_COUNTS_STATS_UNIT : null;
        var namesDevices = namesOnlyDevice || channels.Select(c => c.DeviceSerialNo).Distinct().Count() > 1;
        var deviceLabels = DeviceLabels.ForSession(
            channels.Select(c => ((string?)c.DeviceName, c.DeviceSerialNo)),
            namesDevices ? repository.LoadSessionDeviceLabels(session.ID) : new Dictionary<string, string>());

        var factory = new PlotModelFactory();
        List<LineSeries> lines = [];
        List<LoggedSeriesLegendItem> legend = [];
        List<string?> analogUnits = [];
        foreach (var channel in channels)
        {
            if (isDrawn?.Invoke(channel) == false) { continue; }

            var (series, legendItem) = factory.CreateChannelSeries(
                channel.ChannelName, channel.DeviceSerialNo, channel.Type, channel.Color, model, overview,
                deviceLabels[channel.DeviceSerialNo], namesDevices);
            if (!namesDevices) { series.TrackerFormatString = PlotModelFactory.TrackerFormat(null); }

            // The same unit as in the statistics and in the header of the CSV.
            legendItem.Unit = channel.RecordedUnit(recorded, analogUnit);
            if (series.YAxisKey == PlotModelFactory.ANALOG_AXIS_KEY) { analogUnits.Add(legendItem.Unit); }

            lines.Add(series);
            legend.Add(legendItem);
        }

        // Traces with one colour get different dashes (#1090, #1178).
        TraceStyles.Apply(legend.Select(item => (item.DeviceSerialNo, item.ChannelName, item.ActualSeries)));
        return new RecordedTraces(lines, legend, analogUnits);
    }
}
