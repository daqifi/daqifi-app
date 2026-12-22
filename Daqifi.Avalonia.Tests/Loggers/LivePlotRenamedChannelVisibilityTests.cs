using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Core.Communication.Messages;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Series;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// #668: the live plot keys a series by the name its samples carry, which a session now fixes when it
/// starts. The plot also looks a series up from its subscribed channel to show or hide it, and that
/// lookup used the channel's current name. After a rename during the session it found nothing, so
/// the legend's show/hide no longer reached the renamed channel's line.
/// </summary>
/// <remarks>
/// On the app-host collection because the plot reads <c>LoggingManager.Instance</c>, and a channel
/// is subscribed there for the length of each test.
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class LivePlotRenamedChannelVisibilityTests : IDisposable
{
    private const string Serial = "SN-668-VIS";

    private readonly BenchDevice _device = new() { Name = "Nq1", DeviceSerialNo = Serial };
    private readonly AnalogChannel _channel;
    private readonly PlotLogger _plot;

    public LivePlotRenamedChannelVisibilityTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        var coreChannel = new CoreAnalogChannel(1);

        // Enabled, as the device's AddChannel leaves a channel before it is subscribed. Core 2.0
        // owns this state and the logging manager no longer writes it; no device owns this
        // channel, so it is set directly.
        coreChannel.SetEnabledForTest(true);
        _channel = new AnalogChannel(_device, coreChannel) { Name = "AI1" };
        _device.DataChannels.Add(_channel);
        _plot = new PlotLogger();

        LoggingManager.Instance.Subscribe(_channel);
        LoggingManager.FixRecordedNames([_channel]);   // what a session start does
        _channel.Name = "Temp";                         // renamed during the session
    }

    public void Dispose() => LoggingManager.Instance.Unsubscribe(_channel);

    /// <summary>A channel hidden before its first sample gets a hidden line.</summary>
    [Fact]
    public void A_renamed_channel_hidden_before_its_first_sample_gets_a_hidden_line()
    {
        _channel.IsVisible = false;

        _plot.Log(new DataSample(_device, _channel, DateTime.UtcNow, 1.0));
        _plot.DrainPendingSamples();

        Assert.False(_plot.LoggedChannels[(Serial, "AI1")].IsVisible);
    }

    /// <summary>Hiding a renamed channel on the legend hides its line at the next redraw.</summary>
    [Fact]
    public void Hiding_a_renamed_channel_hides_its_line()
    {
        _plot.Log(new DataSample(_device, _channel, DateTime.UtcNow, 1.0));
        _plot.DrainPendingSamples();
        var line = _plot.LoggedChannels[(Serial, "AI1")];
        Assert.True(line.IsVisible);

        _channel.IsVisible = false;
        RenderTick();

        Assert.False(line.IsVisible);
    }

    /// <summary>
    /// #816: the hover text names the device as the legend does. It named it "...-VIS". A brace in
    /// either name must not break the text: OxyPlot formats it on each hover.
    /// </summary>
    [Fact]
    public void The_tracker_names_the_device_as_the_legend_does()
    {
        _device.FriendlyName = "Kiln {1}";
        var channel = Digital(3);
        try
        {
            var start = DateTime.UtcNow;
            for (var i = 0; i <= 10; i++) { _plot.Log(new DataSample(_device, channel, start.AddMilliseconds(100 * i), 1)); }
            _plot.DrainPendingSamples();
            channel.Name = "Relay {9}";
            RenderTick();
            LaneNames(); // Renders, which gives the axes their scale.

            var line = _plot.LoggedChannels[(Serial, "DIO3")];
            Assert.Equal(_device.ShortLabel, line.DeviceLabel);
            var middle = new ScreenPoint(line.XAxis.Transform(500), line.YAxis.Transform(1));
            Assert.StartsWith("Relay {9} (Kiln (1))\n", line.GetNearestPoint(middle, true)!.Text);
        }
        finally
        {
            LoggingManager.Instance.Unsubscribe(channel);
        }
    }

    /// <summary>
    /// In Sweep mode the echo of the last sweep hides after its channel. The axis must not wait for it:
    /// no later tick looks at the axes again.
    /// </summary>
    [Fact]
    public void Hiding_the_last_analog_channel_in_a_sweep_hides_the_analog_axis()
    {
        _plot.TimeWindow = LiveGraphWindow.FromSeconds(10);
        _plot.Display = LiveGraphDisplay.All.Single(d => d.Mode == LiveGraphDisplayMode.Sweep);
        var start = DateTime.UtcNow;
        for (var i = 0; i <= 120; i++)
        {
            var time = start.AddMilliseconds(100 * i);
            _plot.Log(new DataSample(_device, _channel, time, 1.0));
            _plot.Log(new DataSample
            {
                ChannelName = "DIO0",
                DeviceName = "Nq1",
                DeviceSerialNo = Serial,
                Type = Daqifi.Core.Channel.ChannelType.Digital,
                Color = "#FF1976D2",
                Value = i % 2,
                TimestampTicks = time.Ticks
            });
        }

        _plot.DrainPendingSamples();
        Assert.Contains(_plot.PlotModel.Series, s => s is LineSeries { IsVisible: true, XAxisKey: PlotLogger.SWEEP_ECHO_AXIS_KEY });

        _channel.IsVisible = false;
        RenderTick();

        var analog = _plot.PlotModel.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY);
        Assert.False(analog.IsAxisVisible);
        Assert.False(analog.IsZoomEnabled);
    }

    /// <summary>
    /// #1278: the lane had the name from the start of the stream, while the legend showed the new one.
    /// The tracker must agree with them, and two channels with one name must stay apart.
    /// </summary>
    [Fact]
    public void Renaming_a_streaming_digital_channel_renames_its_lane_and_its_tracker()
    {
        var (first, second) = (Digital(0), Digital(1));
        try
        {
            _plot.TimeWindow = LiveGraphWindow.FromSeconds(10);
            _plot.Display = LiveGraphDisplay.From(LiveGraphDisplayMode.Sweep);
            var start = DateTime.UtcNow;
            for (var i = 0; i <= 120; i++)
            {
                _plot.Log(new DataSample(_device, first, start.AddMilliseconds(100 * i), 0));
                _plot.Log(new DataSample(_device, second, start.AddMilliseconds(100 * i), 1));
            }

            _plot.DrainPendingSamples();
            RenderTick();
            Assert.Equal(["DIO0", "DIO1"], LaneNames());

            second.Name = "Pump relay";
            RenderTick();
            Assert.Equal(["DIO0", "Pump relay"], LaneNames());
            var line = _plot.LoggedChannels[(Serial, "DIO1")];
            var middle = new ScreenPoint(line.XAxis.Transform(11_000), line.YAxis.Transform(1));
            Assert.StartsWith("Pump relay (", line.GetNearestPoint(middle, true)!.Text);
            Assert.Equal(2, _plot.PlotModel.Series.Count(s => s.Title == "Pump relay")); // The line and its echo.

            first.Name = "Pump relay";
            RenderTick();
            Assert.Equal(["Pump relay", "Pump relay (DIO1)"], LaneNames());
        }
        finally
        {
            LoggingManager.Instance.Unsubscribe(first);
            LoggingManager.Instance.Unsubscribe(second);
        }
    }

    private DigitalChannel Digital(int index)
    {
        var core = new Daqifi.Core.Channel.DigitalChannel(index);
        core.SetEnabledForTest(true);
        var channel = new DigitalChannel(_device, core) { Name = $"DIO{index}" };
        _device.DataChannels.Add(channel);
        LoggingManager.Instance.Subscribe(channel);
        LoggingManager.FixRecordedNames([channel]);
        return channel;
    }

    /// <summary>The names beside the lanes, from the top, after a render.</summary>
    private List<string> LaneNames()
    {
        SvgExporter.ExportToString(_plot.PlotModel, 1200, 500, isDocument: false);
        var axis = _plot.PlotModel.Axes.Single(a => a.Key == PlotModelFactory.DIGITAL_AXIS_KEY);
        axis.GetTickValues(out var ticks, out _, out _);
        return ticks.Select(axis.FormatValue).ToList();
    }

    /// <summary>
    /// One tick of the plot's render timer, which is where it mirrors each channel's visibility onto
    /// its line. The timer does not run here, and the tick redraws only once its interval has passed
    /// since the last redraw, so that time is first moved back.
    /// </summary>
    private void RenderTick()
    {
        typeof(PlotLogger)
            .GetField("_lastUpdateMilliSeconds", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_plot, -1_000_000L);
        typeof(PlotLogger)
            .GetMethod("CompositionTargetRendering", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(_plot, [null, EventArgs.Empty]);
    }

    /// <summary>A wrapper with no transport. Nothing here reads what it would send.</summary>
    private sealed class BenchDevice : AbstractStreamingDevice
    {
        public override ConnectionType ConnectionType => ConnectionType.Usb;

        protected override void SendMessage(IOutboundMessage<string> message)
        {
        }
    }
}
