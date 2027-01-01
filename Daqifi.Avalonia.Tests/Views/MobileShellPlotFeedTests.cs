using Avalonia;
using Avalonia.Input;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.SignalLab;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #799 on the phone, measured on a Galaxy A16 over WiFi: the 50 ms poll took only the LATEST
/// sample of each channel and timed it by the poll. WiFi delivers frames in bursts, so a pause of
/// more than five polls between two bursts drew a false gap about every 8 to 10 s, with no sample
/// lost. Now every published sample goes into its series as it arrives, at its device time, and the
/// plot's gap rule (5 sample periods) runs on that.
/// </summary>
/// <remarks>
/// Below the view-model everything is real, as in <c>MobileShellChannelIdentityTests</c>: the app's
/// device wrapper over a real Core device on a silent transport. In the <c>ConnectionManager</c>
/// singleton collection because the shell's adopt step registers the device there.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellPlotFeedTests : IDisposable
{
    private const int AnalogPorts = 2;
    private const int RateHz = 100;
    private const long PeriodTicks = TimeSpan.TicksPerSecond / RateHz;
    private const double MaxGap = 5.0 / RateHz;

    private readonly CapturingTransport _transport = new();
    private readonly CoreStreamingDevice _core;
    private readonly ShellTestDevice _device;
    private readonly MobileShellViewModel _shell = new() { StreamingFrequencyMemory = TestSettings.Private() };
    private readonly long _start = new DateTime(2026, 12, 5).Ticks;

    public MobileShellPlotFeedTests()
    {
        _shell.PostToUiThread = action => action();
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = AnalogPorts, AnalogInRes = 65535 });

        _device = new ShellTestDevice("Plot feed test device");
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);
        _device.AdoptInto(_shell);

        foreach (var toggle in _shell.Channels) { toggle.IsSelected = toggle.Index == 0; }
        _shell.SampleRate = RateHz;
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
    }

    public void Dispose()
    {
        // The lab keeps its math channels in the settings that the next test reads.
        _shell.SignalLab.Math.DeleteAll();
        _shell.Dispose();
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
    }

    /// <summary>
    /// The A16 case: 1 s of samples at 100 Hz, continuous in device time, delivered in four bursts
    /// with a poll between each. Every sample is plotted, and the trace is one line.
    /// </summary>
    [Fact]
    public void Bursty_arrival_with_continuous_device_times_is_one_run_of_every_sample()
    {
        for (var burst = 0; burst < 4; burst++)
        {
            for (var i = 0; i < 25; i++) { Publish(burst * 25 + i); }
            _shell.PollActiveSamples();
        }

        var (values, times, count) = Snapshot();
        Assert.Equal(100, count);
        Assert.Equal(new[] { (0, 100) }, LivePlotRuns.Of(values, times, count, MaxGap));
        Assert.Equal(0.99, times[count - 1], 9);
    }

    /// <summary>A real pause: no sample in device time for 1 s. The trace breaks there.</summary>
    [Fact]
    public void A_real_gap_in_device_time_is_two_runs()
    {
        for (var i = 0; i < 50; i++) { Publish(i); }
        for (var i = 150; i < 200; i++) { Publish(i); }
        _shell.PollActiveSamples();

        var (values, times, count) = Snapshot();
        Assert.Equal(new[] { (0, 50), (50, 100) }, LivePlotRuns.Of(values, times, count, MaxGap));
    }

    /// <summary>
    /// A rotation: the UI thread (and so the poll) stops for 1 s while the samples keep arriving.
    /// None is lost, and no gap and no diagonal is drawn.
    /// </summary>
    [Fact]
    public void A_stall_of_the_poll_with_no_lost_samples_is_one_run()
    {
        for (var i = 0; i < 20; i++) { Publish(i); }
        _shell.PollActiveSamples();
        for (var i = 20; i < 120; i++) { Publish(i); }   // the poll does not run for these 1 s
        _shell.PollActiveSamples();

        var (values, times, count) = Snapshot();
        Assert.Equal(120, count);
        Assert.Equal(new[] { (0, 120) }, LivePlotRuns.Of(values, times, count, MaxGap));
    }

    /// <summary>
    /// #1230 (Codex on PR #1250): a frozen plot is a view, and the stream must not lose a sample to
    /// it. Over the frozen interval the shell counts every published sample and its series takes
    /// every one, and a long-press cursor reads the published value at its time.
    /// </summary>
    /// <remarks>
    /// The recorder takes the samples from the device, not from the plot. What reaches SQLite over a
    /// frozen interval is a device check (the real recorder needs the app host).
    /// </remarks>
    [Fact]
    public void A_frozen_plot_loses_no_sample_and_its_cursor_reads_the_published_value()
    {
        for (var i = 0; i < 300; i++) { Publish(i); }
        _shell.PollActiveSamples();
        Action? hold = null;
        var plot = new LivePlot
        {
            Series = _shell.Series, PointPeriod = 1.0 / RateHz,
            ScheduleHold = (action, _) => { hold = action; return new Disposable(); },
        };
        plot.RefreshCopies(plot.Series!);
        // 0 to 2.99 s on 299 px: 1 px a sample.
        plot.SetTraceArea(0, 299);

        // A drag freezes the plot.
        var drag = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, true);
        plot.FingerDown(drag, new Point(200, 50));
        plot.FingerMoved(drag, new Point(150, 50));
        plot.FingerUp(drag);
        Assert.True(plot.IsFrozen);

        var before = _shell.TotalSamples;
        for (var i = 300; i < 800; i++) { Publish(i); }
        _shell.PollActiveSamples();
        plot.RefreshCopies(plot.Series!);

        Assert.Equal(500, _shell.TotalSamples - before);
        var (_, times, count) = Snapshot();
        Assert.Equal(800, count);
        Assert.Equal(7.99, times[count - 1], 9);

        // A long press on the frozen view: sample 123 at 1.23 s.
        plot.ResumeLive();
        plot.RefreshCopies(plot.Series!);
        plot.SetTraceArea(0, 799);
        var press = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, true);
        plot.FingerDown(press, new Point(123, 50));
        Assert.NotNull(hold);
        hold!();

        Assert.Equal(1.23, plot.CursorTime, 9);
        Assert.Equal(123, plot.CursorIndex(0));
        Assert.Equal(LivePlot.FormatReading(Math.Sin(123 * 0.1), false, System.Globalization.CultureInfo.CurrentCulture),
            plot.LegendReading(0));
    }

    private sealed class Disposable : IDisposable
    {
        public void Dispose() { }
    }

    /// <summary>The series hold 30 s at the stream's rate, as the 20 Hz poll's 600 points did.</summary>
    [Fact]
    public void The_series_hold_thirty_seconds_at_the_stream_rate() =>
        Assert.Equal(30 * RateHz, Assert.Single(_shell.Series).Capacity);

    /// <summary>
    /// A second stream on the same channels, after a pause on the same clock. The spectrum of the first one
    /// must not stay as if it was live: at a low rate the first new one takes minutes.
    /// </summary>
    [Fact]
    public void A_new_stream_does_not_show_the_spectrum_of_the_last_one()
    {
        var lab = _shell.SignalLab;
        lab.IsOpen = true;
        for (var i = 0; i < 400; i++) { Publish(i); }
        Assert.True(SpinWait.SpinUntil(() => { lab.Refresh(); return lab.Spectrum.HasResult; }, TimeSpan.FromSeconds(10)));

        _shell.StreamToggleCommand.Execute(null);
        Assert.False(_shell.IsStreaming);
        Assert.True(lab.Spectrum.HasResult);
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
        Assert.False(lab.Spectrum.HasResult);
        for (var i = 1000; i < 1025; i++) { Publish(i); }
        Assert.True(SpinWait.SpinUntil(() => { lab.Refresh(); return lab.Spectrum.Message.Contains("It has 25."); }, TimeSpan.FromSeconds(10)));
        Assert.False(lab.Spectrum.HasResult);
        Assert.True(lab.Spectrum.IsFilling);
    }

    /// <summary>The water meter of the ready-made setups showed only its pulses on the phone, and never the flow.</summary>
    [Fact]
    public void A_math_channel_has_a_trace_at_the_times_of_its_input()
    {
        _shell.SignalLab.Math.Load([new("Double", "AI0 * 2", "#FFFFD54F")]);
        Assert.Equal(["AI0", "Double"], _shell.Series.Select(s => s.Name));
        for (var i = 0; i < 50; i++) { Publish(i); }
        Assert.True(SpinWait.SpinUntil(() => Read(_shell.Series[1]).Count == 50, TimeSpan.FromSeconds(10)));
        var (input, math) = (Read(_shell.Series[0]), Read(_shell.Series[1]));
        Assert.Equal(input.Times[..50], math.Times[..50]);
        Assert.Equal(input.Values[..50].Select(v => v * 2), math.Values[..50]);

        // Hidden, it goes on, so that it has no hole when it shows again.
        var channel = Assert.Single(_shell.SignalLab.Math.Channels);
        _shell.SignalLab.Math.ToggleVisibleCommand.Execute(channel);
        Assert.Equal(["AI0"], _shell.Series.Select(s => s.Name));
        for (var i = 50; i < 80; i++) { Publish(i); }
        _shell.SignalLab.Math.ToggleVisibleCommand.Execute(channel);
        Assert.True(SpinWait.SpinUntil(() => Read(_shell.Series[1]).Count == 80, TimeSpan.FromSeconds(10)));

        // The traces stay after the stop, and the next run starts at zero.
        _shell.StreamToggleCommand.Execute(null);
        Assert.Equal(2, _shell.Series.Count);
        _shell.StreamToggleCommand.Execute(null);
        Assert.Equal(["AI0", "Double"], _shell.Series.Select(s => s.Name));
        Assert.Equal(0, Read(_shell.Series[1]).Count);
        for (var i = 1000; i < 1010; i++) { Publish(i); }
        Assert.True(SpinWait.SpinUntil(() => Read(_shell.Series[1]).Count == 10, TimeSpan.FromSeconds(10)));
        Assert.Equal(0, Read(_shell.Series[1]).Times[0]);
    }

    /// <summary>The lab can be behind when the user presses STOP. Its last values still belong on the graph, and not on the next one.</summary>
    [Fact]
    public void A_stop_keeps_the_math_values_that_the_lab_computes_after_it()
    {
        _shell.SignalLab.Math.Load([new("Double", "AI0 * 2", "#FFFFD54F")]);
        using var busy = new BusyTask();
        _shell.SignalLab.Engine.Add(busy);
        try
        {
            Assert.True(busy.Holds.Wait(TimeSpan.FromSeconds(10)));
            for (var i = 0; i < 50; i++) { Publish(i); }
            Assert.Equal(0, Read(_shell.Series[1]).Count);
            _shell.StreamToggleCommand.Execute(null);

            var (input, math) = (Read(_shell.Series[0]), Read(_shell.Series[1]));
            Assert.Equal(50, math.Count);
            Assert.Equal(input.Times[..50], math.Times[..50]);
        }
        finally
        {
            _shell.SignalLab.Engine.Remove(busy);
            busy.Release.Set();
        }

        _shell.StreamToggleCommand.Execute(null);
        for (var i = 1000; i < 1010; i++) { Publish(i); }
        Assert.True(SpinWait.SpinUntil(() => Read(_shell.Series[1]).Count >= 10, TimeSpan.FromSeconds(10)));
        Assert.Equal(Read(_shell.Series[0]).Times[..10], Read(_shell.Series[1]).Times[..10]);
        Assert.Equal(10, Read(_shell.Series[1]).Count);
    }

    /// <summary>Holds the worker thread of the lab.</summary>
    private sealed class BusyTask : Daqifi.SignalLab.LabTask, IDisposable
    {
        public ManualResetEventSlim Holds { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        protected override void Run(Daqifi.SignalLab.SignalLabEngine engine)
        {
            Holds.Set();
            Release.Wait(TimeSpan.FromSeconds(30));
        }

        // Not disposed: the worker can still be on its way out of Run.
        public void Dispose() => Release.Set();
    }

    /// <summary>A formula with an input that is off waits. It must not have an empty trace.</summary>
    [Fact]
    public void A_math_channel_without_its_input_has_no_trace()
    {
        _shell.SignalLab.Math.Load([new("Difference", "AI0 - AI1", "#FFFFD54F")]);
        Assert.Equal(["AI0"], _shell.Series.Select(s => s.Name));
    }

    private void Publish(int sampleNumber) =>
        Analog(0).ActiveSample = new DataSample
        {
            DeviceSerialNo = Analog(0).DeviceSerialNo,
            ChannelName = Analog(0).RecordedName,
            Value = Math.Sin(sampleNumber * 0.1),
            TimestampTicks = _start + sampleNumber * PeriodTicks,
        };

    private IChannel Analog(int index) =>
        _device.DataChannels.Single(c => c.Type == ChannelType.Analog && c.Index == index);

    private (double[] Values, double[] Times, int Count) Snapshot() => Read(Assert.Single(_shell.Series));

    private static (double[] Values, double[] Times, int Count) Read(ChannelSeries series)
    {
        var values = new double[series.Capacity];
        var times = new double[series.Capacity];
        var count = series.CopyTo(values, times);
        return (values, times, count);
    }
}
