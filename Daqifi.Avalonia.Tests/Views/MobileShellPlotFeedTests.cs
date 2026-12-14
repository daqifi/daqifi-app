using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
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

    /// <summary>The series hold 30 s at the stream's rate, as the 20 Hz poll's 600 points did.</summary>
    [Fact]
    public void The_series_hold_thirty_seconds_at_the_stream_rate() =>
        Assert.Equal(30 * RateHz, Assert.Single(_shell.Series).Capacity);

    private void Publish(int sampleNumber) =>
        Analog(0).ActiveSample = new DataSample
        {
            Value = Math.Sin(sampleNumber * 0.1),
            TimestampTicks = _start + sampleNumber * PeriodTicks,
        };

    private IChannel Analog(int index) =>
        _device.DataChannels.Single(c => c.Type == ChannelType.Analog && c.Index == index);

    private (double[] Values, double[] Times, int Count) Snapshot()
    {
        ChannelSeries series = Assert.Single(_shell.Series);
        var values = new double[series.Capacity];
        var times = new double[series.Capacity];
        var count = series.CopyTo(values, times);
        return (values, times, count);
    }
}
