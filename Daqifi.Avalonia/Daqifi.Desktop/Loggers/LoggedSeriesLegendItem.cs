using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using OxyPlot;
using OxyPlot.Series;
using Avalonia.Threading;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Legend item linked to a single plot <see cref="LineSeries"/>. Toggling <see cref="IsVisible"/>
/// flips the series visibility, invalidates the main plot, and (when a <see cref="DatabaseLogger"/>
/// is supplied) mirrors the change onto the matching minimap series. Built by
/// <see cref="PlotModelFactory.CreateChannelSeries"/>; the typed logger reference is retained so the
/// minimap-sync callback keeps working exactly as before this type moved out of
/// <see cref="DatabaseLogger"/> (issue #592).
/// </summary>
public partial class LoggedSeriesLegendItem : ObservableObject
{
    [ObservableProperty]
    private string _displayName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTipText), nameof(StatsToolTipText))]
    private string _channelName;

    /// <summary>
    /// The legend chip's tooltip: the full channel name, which a narrow chip cuts off, then the
    /// click hint (#803). The device group's header names the device, so the tooltip does not.
    /// </summary>
    // Downstream-only (issue #803).
    public string ToolTipText => LegendChannelViewModel.ToolTipFor(ChannelName, null);

    [ObservableProperty]
    private string _deviceSerialNo;

    /// <summary>
    /// The device label the statistics row shows beside the channel ("Nyquist 1 E898"), the rule
    /// the live screens use (issue #836). Set by <see cref="PlotModelFactory.CreateChannelSeries"/>
    /// from the label the session stored, or from the stored device name and serial
    /// (<see cref="DeviceLabels.ForStored"/>); without either it is made from the serial alone.
    /// </summary>
    // Replaces the upstream TruncatedSerialNo ("...4104", the decimal serial's tail).
    public string DeviceLabel => DeviceParts.Text;

    /// <summary><see cref="DeviceLabel"/> in its two pieces, which the statistics row shows.</summary>
    public DeviceLabel DeviceParts { get; init; }

    /// <summary>
    /// True when the session has more than one device: the phone's legend then has the device after the
    /// channel, because two devices both have an "AI0".
    /// </summary>
    // Downstream-only.
    public bool NamesDevice { get; init; }

    /// <summary>What a screen reader says for the phone's legend chip: "AI0" or "AI0, Nyquist 1 E898".</summary>
    // Downstream-only.
    public string SpokenName => NamesDevice ? $"{ChannelName}, {DeviceLabel}" : ChannelName;

    [ObservableProperty]
    private OxyColor _seriesColor;

    /// <summary>
    /// Statistics of this series over the plot's visible time range, kept current by
    /// <see cref="DatabaseLogger"/>. <see cref="VisibleRangeStats.Pending"/> until they are first
    /// computed, and <see cref="VisibleRangeStats.Empty"/> while the series is hidden.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatsToolTipText))]
    private VisibleRangeStats _visibleStats = VisibleRangeStats.Pending;

    /// <summary>
    /// What is different in the open recording from the compared one, in the range that shows. Null without a
    /// comparison, for a hidden channel, and for a channel that the other recording does not have.
    /// </summary>
    // Downstream-only.
    [ObservableProperty]
    private StatsChange? _change;

    /// <summary>
    /// The tooltip of the statistics row: the full channel name and device label, which a narrow
    /// row cuts off, then what the numbers were computed from.
    /// </summary>
    // Downstream-only (issue #1279).
    public string StatsToolTipText => $"{ChannelName}\n{DeviceLabel}\n{VisibleStats.SourceDescription}";

    /// <summary>
    /// The unit of this channel's recorded values (<see cref="RecordedChannel.UnitOf"/>), which
    /// <see cref="VisibleStats"/> writes after each value (issue #862), or the row one time
    /// (<see cref="StatsRowUnit"/>). Set by
    /// <see cref="DatabaseLogger"/> when it opens the session.
    /// </summary>
    // Downstream-only (issue #862).
    public string? Unit { get; set; }

    /// <summary>
    /// The unit that the statistics row shows before the first number, for raw ADC counts: four
    /// numbers with "counts" after each touched (#1437). Null for any other unit.
    /// </summary>
    public string? StatsRowUnit => Unit == DatabaseLogger.RAW_COUNTS_STATS_UNIT ? Unit : null;

    private bool _isVisible;
    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (SetProperty(ref _isVisible, value) && ActualSeries != null)
            {
                ActualSeries.IsVisible = _isVisible;

                void ApplyVisibility()
                {
                    if (_plotModel is not null)
                    {
                        PlotModelFactory.LayOutValueAxes(_plotModel);
                        _plotModel.InvalidatePlot(true);
                    }

                    _databaseLogger?.SetMinimapSeriesVisibility(DeviceSerialNo, ChannelName, _isVisible);
                }

                // In the desktop app this is a UI-thread dispatch as before. A host with no started
                // desktop App (the phone, which toggles from a tap on the UI thread, and the unit
                // tests, where Invoke never returns) runs the work inline: the WPF
                // Application.Current == null case.
                if (App.IsStarted && !Dispatcher.UIThread.CheckAccess())
                {
                    Dispatcher.UIThread.Invoke(ApplyVisibility);
                }
                else
                {
                    ApplyVisibility();
                }
            }
        }
    }

    public LineSeries ActualSeries { get; }

    public AvaloniaList<double>? TraceDashes => TraceStyles.LegendDashes(ActualSeries);
    private readonly PlotModel _plotModel;
    private readonly DatabaseLogger? _databaseLogger;

    /// <summary>
    /// Initializes a new legend item linked to a plot series and optional minimap sync.
    /// </summary>
    /// <param name="displayName">Full display name including channel and device info.</param>
    /// <param name="channelName">Channel identifier (e.g., "AI0").</param>
    /// <param name="deviceSerialNo">Device serial number for grouping.</param>
    /// <param name="seriesColor">Color of the associated plot series.</param>
    /// <param name="isVisible">Initial visibility state of the series.</param>
    /// <param name="actualSeries">The OxyPlot LineSeries this legend item controls.</param>
    /// <param name="plotModel">The main PlotModel to invalidate on visibility changes.</param>
    /// <param name="databaseLogger">Optional logger for syncing minimap series visibility.</param>
    public LoggedSeriesLegendItem(
        string displayName,
        string channelName,
        string deviceSerialNo,
        OxyColor seriesColor,
        bool isVisible,
        LineSeries actualSeries,
        PlotModel plotModel,
        DatabaseLogger? databaseLogger = null)
    {
        _displayName = displayName;
        _channelName = channelName;
        _deviceSerialNo = deviceSerialNo;
        DeviceParts = DeviceLabels.ForStored(null, deviceSerialNo);
        _seriesColor = seriesColor;
        _isVisible = isVisible; // Initialize the backing field
        ActualSeries = actualSeries;
        ActualSeries.IsVisible = isVisible; // Ensure series visibility matches
        _plotModel = plotModel;
        _databaseLogger = databaseLogger;
    }
}
