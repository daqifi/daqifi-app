using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Series;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using FontWeights = OxyPlot.FontWeights;
using TickStyle = OxyPlot.Axes.TickStyle;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Owns the pure OxyPlot <em>construction</em> extracted from <see cref="DatabaseLogger"/> (issue #592):
/// building the main logged-data <see cref="PlotModel"/> and its Analog/Digital/Time axes, the overview
/// minimap model with its axes and selection/dim annotations, a channel's <see cref="LineSeries"/> plus
/// its <see cref="LoggedSeriesLegendItem"/>, and the minimap's per-channel line series.
/// <para>
/// Every method is a side-effect-free constructor of OxyPlot objects — no EF, no threading, no
/// Dispatcher, no <c>InvalidatePlot</c>, no live-axis mutation — so the factory is unit-testable without
/// a WPF runtime, a database, or background threads, and has no dependency on desktop singletons
/// (<c>App.ServiceProvider</c>, <c>AppLogger.Instance</c>). <see cref="DatabaseLogger"/> remains the
/// composition root and the live-model owner: it calls the factory to build the models, then keeps every
/// viewport/minimap-sync mutation (axis subscription, <c>Zoom</c>, annotation bounds, <c>InvalidatePlot</c>)
/// to itself.
/// </para>
/// </summary>
public sealed class PlotModelFactory
{
    #region Axis Keys
    /// <summary>Key of the left-hand analog (volts) Y axis on the main plot.</summary>
    public const string ANALOG_AXIS_KEY = "Analog";

    /// <summary>
    /// Key of the right-hand axis on the main plot that names the lanes of the digital channels. A
    /// digital series has this key until <see cref="LayOutValueAxes"/> gives it a lane.
    /// </summary>
    public const string DIGITAL_AXIS_KEY = "Digital";

    /// <summary>Start of the key of each digital channel's own hidden Y axis; the lane number follows.</summary>
    internal const string LANE_AXIS_KEY = "DigitalLane";

    /// <summary>Key of the bottom time (ms) X axis on the main plot.</summary>
    public const string TIME_AXIS_KEY = "Time";

    /// <summary>Key of the minimap's time X axis.</summary>
    public const string MINIMAP_TIME_AXIS_KEY = "MinimapTime";

    /// <summary>Key of the minimap's value Y axis.</summary>
    public const string MINIMAP_Y_AXIS_KEY = "MinimapY";

    /// <summary>Title of the analog axis for a session in volts.</summary>
    public const string ANALOG_AXIS_TITLE = "Analog (V)";

    /// <summary>Shared axis title when the analog values have no known common unit (#1107).</summary>
    internal const string UNITLESS_ANALOG_TITLE = "Analog";

    /// <summary>Title of the analog axis for a session of raw ADC counts (#801).</summary>
    public const string RAW_COUNTS_AXIS_TITLE = "Analog (raw counts)";
    #endregion

    #region Markers
    /// <summary>A marker of the user: a dashed line over all the plots and lanes, with its name at the top.</summary>
    /// <param name="x">Milliseconds on the time axis.</param>
    internal static LineAnnotation CreateMark(double x, string name) => new()
    {
        Type = LineAnnotationType.Vertical,
        X = x,
        Text = name,
        Color = MarkColor,
        TextColor = MarkColor,
        LineStyle = LineStyle.Dash,
        StrokeThickness = 1,
        TextOrientation = AnnotationTextOrientation.Horizontal,
        TextHorizontalAlignment = HorizontalAlignment.Left,
        TextVerticalAlignment = VerticalAlignment.Top,
        TextLinePosition = 1,
        ClipByYAxis = false,
        XAxisKey = TIME_AXIS_KEY,
        YAxisKey = ANALOG_AXIS_KEY,
    };

    private static readonly OxyColor MarkColor = OxyColor.FromRgb(0xF2, 0xC1, 0x4E);
    #endregion

    #region Main Plot
    /// <summary>
    /// Builds the main logged-data plot model: a left analog (V) axis, a right digital axis, a bottom
    /// time (ms) axis, the shared dark theme applied to the model and each axis, and the built-in legend
    /// disabled (the legend is rendered by the WPF panel instead). The caller subscribes to the time
    /// axis' <c>AxisChanged</c> event for minimap sync — that wiring is viewport machinery and stays in
    /// <see cref="DatabaseLogger"/>.
    /// </summary>
    /// <returns>A configured main <see cref="PlotModel"/> with its three axes added.</returns>
    public PlotModel CreateMainPlotModel()
    {
        var plotModel = new PlotModel();

        var analogAxis = new AnalogAxis
        {
            Position = AxisPosition.Left,
            TickStyle = TickStyle.None,
            MajorGridlineStyle = LineStyle.Solid,
            MinorGridlineStyle = LineStyle.Solid,
            TitleFontSize = 12,
            TitleFontWeight = FontWeights.Bold,
            MinimumPadding = 0.1,
            MaximumPadding = 0.1,
            AxisDistance = 5,
            Key = ANALOG_AXIS_KEY,
            Title = ANALOG_AXIS_TITLE
        };

        var digitalAxis = new DigitalLaneAxis { Key = DIGITAL_AXIS_KEY };

        // Elapsed time as a clock (m:ss / h:mm:ss), not raw milliseconds: issue #585.
        var timeAxis = new ElapsedTimeAxis
        {
            Key = TIME_AXIS_KEY
        };

        OxyPlotDarkTheme.ApplyTo(plotModel);
        OxyPlotDarkTheme.ApplyTo(analogAxis);
        OxyPlotDarkTheme.ApplyTo(digitalAxis);
        OxyPlotDarkTheme.ApplyTo(timeAxis);

        plotModel.Axes.Add(analogAxis);
        plotModel.Axes.Add(digitalAxis);
        plotModel.Axes.Add(timeAxis);
        plotModel.IsLegendVisible = false; // Disable the built-in legend

        return plotModel;
    }

    /// <summary>
    /// Gives each visible digital series a lane of its own, first series at the top, and shows each
    /// value axis only while a visible series uses it (issues #776 and #1278). With no analog series
    /// the lanes fill the plot; else they are a band below the analog axis. A plot with no visible
    /// series keeps its analog axis, so its frame still reads as a plot.
    /// </summary>
    /// <remarks>
    /// A lane is a hidden axis over a part of the plot height, so a series keeps its values of 0 and 1
    /// and the tracker reads them. The live plot (<see cref="PlotLogger"/>), both Logged Data plots
    /// and the overview call this after each change to their series and to which of them show. It is
    /// the one method here that changes a live model; the caller must hold the model's lock where the
    /// model is shared and invalidate the plot itself.
    /// </remarks>
    /// <param name="plotModel">A model from this factory, or the live plot.</param>
    public static void LayOutValueAxes(PlotModel plotModel)
    {
        // Not the echo of the last sweep: it repeats a channel, and it hides later than its channel.
        var visible = plotModel.Series
            .OfType<XYAxisSeries>()
            .Where(series => series.IsVisible && series.XAxisKey != PlotLogger.SWEEP_ECHO_AXIS_KEY)
            .ToList();
        var digital = visible
            .OfType<ChannelLineSeries>()
            .Where(series => series.IsDigital)
            .OrderBy(series => series.LaneOrder)
            .ToList();
        var analogUsed = visible.Count > digital.Count;

        var band = DigitalLanes.Band(digital.Count, analogUsed);
        LayOutAnalogPlots(plotModel, analogUsed && digital.Count > 0 ? band + DigitalLanes.GAP : 0, visible);

        foreach (var axis in plotModel.Axes.ToList())
        {
            if (axis is DigitalLaneAxis names)
            {
                names.SetLanes([.. digital.Select(series => series.Title)], band);
            }
            else if (axis.Key is ANALOG_AXIS_KEY or MINIMAP_Y_AXIS_KEY)
            {
                if (axis.Key == MINIMAP_Y_AXIS_KEY) { axis.StartPosition = analogUsed && digital.Count > 0 ? band + DigitalLanes.GAP : 0; }
                if (axis.Key == ANALOG_AXIS_KEY)
                {
                    // The vertical zoom buttons must not move an axis that the user cannot see.
                    axis.IsAxisVisible = axis.IsZoomEnabled = analogUsed || digital.Count == 0;
                }
            }
            else if (axis.Key?.StartsWith(LANE_AXIS_KEY, StringComparison.Ordinal) == true)
            {
                plotModel.Axes.Remove(axis);
            }
        }

        // Last in the list: the first vertical axis is the default one, and the live plot has its axes by index.
        for (var lane = 0; lane < digital.Count; lane++)
        {
            digital[lane].YAxisKey = $"{LANE_AXIS_KEY}{lane}";
            plotModel.Axes.Add(new LinearAxis
            {
                Key = digital[lane].YAxisKey,
                Position = AxisPosition.Right,
                IsAxisVisible = false,
                IsZoomEnabled = false,
                IsPanEnabled = false,
                Title = "Digital",
                Minimum = DigitalLanes.LOWEST,
                Maximum = DigitalLanes.HIGHEST,
                StartPosition = band * (digital.Count - lane - 1) / digital.Count,
                EndPosition = band * (digital.Count - lane) / digital.Count
            });
        }
    }

    /// <summary>The space between two analog plots, as a share of the plot height.</summary>
    private const double PLOT_GAP = 0.04;

    /// <summary>
    /// Stacks the analog plots from <paramref name="bottom"/> to the top of the picture: one for each
    /// <see cref="ChannelLineSeries.Plot"/> in use, all with the same height, each with a value axis of its own, over
    /// one time axis (issue #1631). The analog axis of the model is the one at the top, so a model with one plot does
    /// not change.
    /// </summary>
    private static void LayOutAnalogPlots(PlotModel plotModel, double bottom, IReadOnlyList<XYAxisSeries> visible)
    {
        if (plotModel.Axes.FirstOrDefault(axis => axis.Key == ANALOG_AXIS_KEY) is not { } first) { return; }

        var numbers = visible.OfType<ChannelLineSeries>().Where(series => !series.IsDigital)
            .Select(series => series.Plot).Distinct().Order().ToList();
        var count = Math.Max(numbers.Count, 1);
        var height = (1 - bottom - PLOT_GAP * (count - 1)) / count;
        for (var at = 0; at < count; at++)
        {
            var key = AnalogAxisKey(at);
            var axis = plotModel.Axes.FirstOrDefault(other => other.Key == key);
            if (axis is null)
            {
                axis = ((AnalogAxis)first).Another(key);
                plotModel.Axes.Add(axis);
            }

            axis.EndPosition = 1 - at * (height + PLOT_GAP);
            axis.StartPosition = at == count - 1 ? bottom : axis.EndPosition - height;
        }

        foreach (var unused in plotModel.Axes.Where(axis => IsAnalogAxis(axis) && axis != first).ToList())
        {
            if (Enumerable.Range(1, count - 1).All(at => AnalogAxisKey(at) != unused.Key)) { plotModel.Axes.Remove(unused); }
        }

        // The hidden ones too: their axis can be gone, and OxyPlot needs one for each series.
        foreach (var series in plotModel.Series.OfType<ChannelLineSeries>().Where(series => !series.IsDigital))
        {
            series.YAxisKey = AnalogAxisKey(Math.Max(numbers.IndexOf(series.Plot), 0));
        }
    }

    /// <summary>The key of the value axis of the analog plot <paramref name="at"/> places from the top.</summary>
    private static string AnalogAxisKey(int at) => at == 0 ? ANALOG_AXIS_KEY : $"{ANALOG_AXIS_KEY} plot {at + 1}";

    /// <summary>True for the value axis of an analog plot, whichever place it has.</summary>
    public static bool IsAnalogAxis(Axis axis) => axis.Key?.StartsWith(ANALOG_AXIS_KEY, StringComparison.Ordinal) == true;

    /// <summary>
    /// Only name a unit if it describes every analog series. The tracker and PNG both use this axis.
    /// </summary>
    public static void LabelAnalogAxis(PlotModel plotModel, bool rawCounts, IEnumerable<string?> units, string axisKey = ANALOG_AXIS_KEY)
    {
        if (plotModel.Axes.FirstOrDefault(axis => axis.Key == axisKey) is { } analogAxis)
        {
            var distinct = units.Distinct().ToList();
            analogAxis.Title = rawCounts ? RAW_COUNTS_AXIS_TITLE
                : distinct is [] or [RecordedChannel.VOLTS] ? ANALOG_AXIS_TITLE
                : distinct is [{ } unit] ? $"Analog ({unit})"
                : UNITLESS_ANALOG_TITLE;
        }
    }

    /// <summary>
    /// Rounds the tracker time of a session plot to the fastest stored sample rate (issue #1193):
    /// <c>0:55.008</c> at 1 kHz, not the board clock's <c>0:55.0079999</c>. With no stored rate (an
    /// empty map, or a session from before the rate was stored), the tracker shows every digit.
    /// </summary>
    public static void SetTrackerSampleRate(PlotModel plotModel, IReadOnlyDictionary<string, int> frequencyHz)
    {
        if (plotModel.Axes.FirstOrDefault(axis => axis.Key == TIME_AXIS_KEY) is ElapsedTimeAxis timeAxis)
        {
            var fastestHz = frequencyHz.Values.DefaultIfEmpty(0).Max();
            timeAxis.TrackerSampleIntervalMs = fastestHz > 0 ? ElapsedTimeFormat.MS_PER_SECOND / fastestHz : double.NaN;
        }
    }

    /// <summary>
    /// Builds a channel's main-plot <see cref="LineSeries"/> and its paired
    /// <see cref="LoggedSeriesLegendItem"/>, selecting the Analog or Digital Y axis from the channel
    /// type. The series carries a <c>(deviceSerialNo, channelName)</c> tag the viewport code keys on,
    /// and the legend item is given the live <paramref name="plotModel"/> and
    /// <paramref name="databaseLogger"/> so toggling its visibility still invalidates the plot and mirrors
    /// the change onto the matching minimap series.
    /// </summary>
    /// <param name="channelName">Channel identifier (e.g., "AI0"); also the series title.</param>
    /// <param name="deviceSerialNo">Serial number of the owning device, used for the tag and legend grouping.</param>
    /// <param name="type">Channel type; selects the <see cref="ANALOG_AXIS_KEY"/> or <see cref="DIGITAL_AXIS_KEY"/> Y axis.</param>
    /// <param name="color">
    /// Series color as persisted with the samples (e.g., "#FFD32F2F"). A value
    /// <see cref="OxyColor.Parse"/> cannot use — a legacy row's null or blank included — draws the
    /// series in <see cref="ChannelSeriesColor.FALLBACK_CHANNEL_COLOR"/> rather than failing the load.
    /// </param>
    /// <param name="plotModel">The live main plot model the legend item invalidates on visibility changes.</param>
    /// <param name="databaseLogger">Logger the legend item uses to sync minimap series visibility, or null to skip that sync.</param>
    /// <param name="deviceLabel">
    /// The device label the legend and the tracker show ("Nyquist 1 E898", issue #836): the label
    /// the session stored, or one made from the stored name and serial
    /// (<see cref="DeviceLabels.ForStored"/>). Null makes it from the serial alone.
    /// </param>
    /// <returns>The configured series and its legend item.</returns>
    public (LineSeries series, LoggedSeriesLegendItem legendItem) CreateChannelSeries(
        string channelName,
        string deviceSerialNo,
        ChannelType type,
        string color,
        PlotModel plotModel,
        DatabaseLogger? databaseLogger,
        DeviceLabel? deviceLabel = null)
    {
        var label = deviceLabel ?? DeviceLabels.ForStored(null, deviceSerialNo);

        var newLineSeries = new ChannelLineSeries
        {
            IsDigital = type == ChannelType.Digital,
            Title = channelName,
            Tag = (deviceSerialNo, channelName),
            Color = ChannelSeriesColor.ParseOrFallback(color),
            IsVisible = true,
            DeviceLabel = label.Text,
            TrackerFormatString = TrackerFormat(label.Text)
        };

        var legendItem = new LoggedSeriesLegendItem(
            newLineSeries.Title,
            channelName,
            deviceSerialNo,
            newLineSeries.Color,
            newLineSeries.IsVisible,
            newLineSeries,
            plotModel,
            databaseLogger)
        {
            DeviceParts = label
        };

        newLineSeries.YAxisKey = type switch
        {
            ChannelType.Analog => ANALOG_AXIS_KEY,
            ChannelType.Digital => DIGITAL_AXIS_KEY,
            _ => newLineSeries.YAxisKey
        };

        return (newLineSeries, legendItem);
    }

    /// <summary>
    /// The tracker text of a channel series: the channel (the series' title, so a rename during a live
    /// stream shows, and a brace in the name is only text), the device label in brackets (none when
    /// <paramref name="deviceLabel"/> is null, as the phone viewer of a one-device session shows it,
    /// issue #1129), then the time and the value.
    /// </summary>
    internal static string TrackerFormat(string? deviceLabel)
    {
        // The label goes into a format string, and OxyPlot has no escape for a brace: it reads "{{1}}" as
        // a property name and throws on the hover. So a brace in a device name shows as a round bracket.
        var label = deviceLabel is null ? string.Empty : $" ({deviceLabel.Replace('{', '(').Replace('}', ')')})";
        return $"{{0}}{label}\n{{1}}: {{2}}\n{{3}}: {{4:0.######}}";
    }
    #endregion

    #region Minimap
    /// <summary>
    /// Builds the overview minimap plot model: a non-interactive time and value axis pair, plus the
    /// three <see cref="RectangleAnnotation"/>s the logger drives as the viewport moves — two dim
    /// overlays shading the unselected regions and the accent-bordered selection rectangle. The
    /// annotations are returned alongside the model so the logger keeps its field references; setting
    /// their bounds and invalidating the model are live mutations that stay in
    /// <see cref="DatabaseLogger"/>.
    /// </summary>
    /// <returns>The minimap model with the selection and dim annotation handles.</returns>
    public MinimapPlotComponents CreateMinimapPlotModel()
    {
        var minimapPlotModel = new PlotModel
        {
            IsLegendVisible = false,
            PlotMargins = new OxyThickness(4, 2, 4, 2),
            Padding = new OxyThickness(0)
        };
        OxyPlotDarkTheme.ApplyTo(minimapPlotModel);

        var minimapTimeAxis = new LinearAxis
        {
            Position = AxisPosition.Bottom,
            Key = MINIMAP_TIME_AXIS_KEY,
            // The axes only place the overview; the main plot above has the labels. A visible axis
            // drew its labels into the 4 px margin, where only a clipped digit showed (issue #836).
            IsAxisVisible = false,
            TickStyle = TickStyle.None,
            MajorGridlineStyle = LineStyle.None,
            MinorGridlineStyle = LineStyle.None,
            TitleFontSize = 0,
            FontSize = 0,
            IsZoomEnabled = false,
            IsPanEnabled = false
        };

        var minimapYAxis = new LinearAxis
        {
            Position = AxisPosition.Left,
            Key = MINIMAP_Y_AXIS_KEY,
            IsAxisVisible = false,
            TickStyle = TickStyle.None,
            MajorGridlineStyle = LineStyle.None,
            MinorGridlineStyle = LineStyle.None,
            TitleFontSize = 0,
            FontSize = 0,
            IsZoomEnabled = false,
            IsPanEnabled = false,
            MinimumPadding = 0.1,
            MaximumPadding = 0.1
        };

        minimapPlotModel.Axes.Add(minimapTimeAxis);
        minimapPlotModel.Axes.Add(minimapYAxis);

        // Dim overlays for areas outside the selected range
        var dimLeft = new RectangleAnnotation
        {
            Fill = OxyPlotDarkTheme.MinimapDim,
            Stroke = OxyColors.Transparent,
            StrokeThickness = 0,
            MinimumX = -1e18,
            MaximumX = 0,
            MinimumY = -1e18,
            MaximumY = 1e18,
            Layer = AnnotationLayer.AboveSeries,
            // Over the digital lanes too, not only over the part of the analog axis.
            ClipByYAxis = false,
            XAxisKey = MINIMAP_TIME_AXIS_KEY,
            YAxisKey = MINIMAP_Y_AXIS_KEY
        };

        var dimRight = new RectangleAnnotation
        {
            Fill = OxyPlotDarkTheme.MinimapDim,
            Stroke = OxyColors.Transparent,
            StrokeThickness = 0,
            MinimumX = 0,
            MaximumX = 1e18,
            MinimumY = -1e18,
            MaximumY = 1e18,
            Layer = AnnotationLayer.AboveSeries,
            // Over the digital lanes too, not only over the part of the analog axis.
            ClipByYAxis = false,
            XAxisKey = MINIMAP_TIME_AXIS_KEY,
            YAxisKey = MINIMAP_Y_AXIS_KEY
        };

        // Selection rectangle border
        var selectionRect = new RectangleAnnotation
        {
            Fill = OxyColors.Transparent,
            Stroke = OxyPlotDarkTheme.Accent,
            StrokeThickness = 2,
            MinimumY = -1e18,
            MaximumY = 1e18,
            Layer = AnnotationLayer.AboveSeries,
            // Over the digital lanes too, not only over the part of the analog axis.
            ClipByYAxis = false,
            XAxisKey = MINIMAP_TIME_AXIS_KEY,
            YAxisKey = MINIMAP_Y_AXIS_KEY
        };

        minimapPlotModel.Annotations.Add(dimLeft);
        minimapPlotModel.Annotations.Add(dimRight);
        minimapPlotModel.Annotations.Add(selectionRect);

        return new MinimapPlotComponents(minimapPlotModel, selectionRect, dimLeft, dimRight);
    }

    /// <summary>
    /// Builds a single minimap <see cref="LineSeries"/> bound to the minimap axes for a channel's
    /// downsampled overview points. The caller adds it to the live model, tracks it for visibility
    /// sync, and invalidates the plot — all live mutations that stay in <see cref="DatabaseLogger"/>.
    /// </summary>
    /// <param name="color">The series color, matched to its main-plot counterpart.</param>
    /// <param name="downsampled">The downsampled overview points to render.</param>
    /// <param name="isDigital">True for a digital channel, which draws vertical edges.</param>
    /// <returns>A minimap line series bound to the <see cref="MINIMAP_TIME_AXIS_KEY"/>/<see cref="MINIMAP_Y_AXIS_KEY"/> axes.</returns>
    public LineSeries CreateMinimapSeries(OxyColor color, List<DataPoint> downsampled, bool isDigital = false)
    {
        return new ChannelLineSeries
        {
            IsDigital = isDigital,
            Color = color,
            StrokeThickness = 1,
            ItemsSource = downsampled,
            XAxisKey = MINIMAP_TIME_AXIS_KEY,
            YAxisKey = MINIMAP_Y_AXIS_KEY
        };
    }
    #endregion
}
