using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Desktop.Channel;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The phone plot drew no trace when the start lowered the rate (#1024). The user asks for
/// 22000 Hz (a profile can set it), and the device start lowers it to 3518 Hz, what the bench
/// board can stream with 16 analog inputs (#980). The plot's gap rule took its sample period from
/// the picker, which keeps the rate that was asked for: 5 periods at 22000 Hz are 227 µs, the
/// samples are 284 µs apart, so the rule broke the line between every two samples.
/// </summary>
/// <remarks>
/// Below the view-model everything is real, as in <see cref="MobileShellPlotFeedTests"/>: the
/// app's device wrapper over a real Core device on a silent transport. Only the capability read is
/// answered by the test, with the cap the bench board reports.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellCappedRatePlotTests : IDisposable
{
    private const int BoardCeilingHz = 22000;
    private const int CappedHz = 3518;
    private const int OneChannelCapHz = 7746;

    private readonly CapturingTransport _transport = new();
    private readonly CappingCoreDevice _core;
    private readonly ShellTestDevice _device;
    private readonly MobileShellViewModel _shell = new() { StreamingFrequencyMemory = TestSettings.Private() };
    private readonly long _start = new DateTime(2026, 12, 11).Ticks;

    public MobileShellCappedRatePlotTests()
    {
        _shell.PostToUiThread = action => action();
        _core = new CappingCoreDevice(_transport);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 2, AnalogInRes = 65535 });
        _core.Metadata = _core.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = BoardCeilingHz } };

        _device = new ShellTestDevice("Capped rate plot test device");
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = BoardCeilingHz } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);
        _device.AdoptInto(_shell);

        foreach (var toggle in _shell.Channels) { toggle.IsSelected = toggle.Index == 0; }
    }

    public void Dispose()
    {
        _shell.Dispose();
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
    }

    /// <summary>
    /// The defect: 22000 Hz asked, 3518 Hz streamed. The plot period is the streamed rate, so a
    /// continuous run of samples is one line.
    /// </summary>
    [Fact]
    public void A_stream_the_start_lowered_is_drawn_as_one_line()
    {
        Start(BoardCeilingHz);
        Assert.Equal(BoardCeilingHz, _shell.SampleRate);
        Assert.Equal(CappedHz, _device.RunningStreamingFrequency);
        // The device keeps the rate that was set; only the start runs at less (#1254).
        Assert.Equal(BoardCeilingHz, _device.StreamingFrequency);

        for (var i = 0; i < 200; i++) { Publish(i, CappedHz); }

        var (values, times, count) = Snapshot();
        Assert.Equal(200, count);
        Assert.Equal(new[] { (0, 200) }, LivePlotRuns.Of(values, times, count, 5 * _shell.PlotPointPeriod));
        Assert.Equal(1.0 / CappedHz, _shell.PlotPointPeriod, 12);
    }

    /// <summary>The gap rule still works at the lowered rate: a real pause breaks the line.</summary>
    [Fact]
    public void A_real_gap_in_a_lowered_stream_is_still_a_gap()
    {
        Start(BoardCeilingHz);

        for (var i = 0; i < 100; i++) { Publish(i, CappedHz); }
        for (var i = 200; i < 300; i++) { Publish(i, CappedHz); }

        var (values, times, count) = Snapshot();
        Assert.Equal(new[] { (0, 100), (100, 200) }, LivePlotRuns.Of(values, times, count, 5 * _shell.PlotPointPeriod));
    }

    /// <summary>
    /// #1254 on the phone: a stop, fewer channels, and a new start with the same 22000 Hz asked.
    /// The new start runs at the cap of its own channels, and the notice beside the picker names
    /// that rate, not the rate of the start before.
    /// </summary>
    [Fact]
    public void A_later_start_runs_at_the_cap_of_its_own_channels()
    {
        Start(BoardCeilingHz);
        Assert.Equal("Limited to 3518 Hz by these channels.", _shell.RateNotice);
        _shell.StreamToggleCommand.Execute(null);
        Assert.False(_shell.IsStreaming, $"Streaming did not stop ({_shell.Status}).");

        _core.CapHz = OneChannelCapHz;
        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStreaming, $"Streaming did not start again ({_shell.Status}).");
        Assert.Equal(OneChannelCapHz, _device.RunningStreamingFrequency);
        Assert.Equal(BoardCeilingHz, _device.StreamingFrequency);
        Assert.Equal("Limited to 7746 Hz by these channels.", _shell.RateNotice);
        Assert.Equal(1.0 / OneChannelCapHz, _shell.PlotPointPeriod, 12);
    }

    /// <summary>A rate under the cap is not lowered, and the plot period is that rate.</summary>
    [Fact]
    public void A_rate_under_the_cap_keeps_its_own_period()
    {
        Start(1000);

        Assert.Equal(1000, _device.StreamingFrequency);
        Assert.Equal(1.0 / 1000, _shell.PlotPointPeriod, 12);
    }

    private void Start(int rateHz)
    {
        _shell.SampleRate = rateHz;
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
    }

    private void Publish(int sampleNumber, int rateHz) =>
        Analog(0).ActiveSample = new DataSample
        {
            Value = Math.Sin(sampleNumber * 0.1),
            TimestampTicks = _start + (long)Math.Round(sampleNumber * (double)TimeSpan.TicksPerSecond / rateHz),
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

    /// <summary>
    /// A Core device whose capability read answers with the bench board's cap for 16 analog
    /// inputs, as the device does when the start reads it.
    /// </summary>
    private sealed class CappingCoreDevice(IStreamTransport transport)
        : TestCoreDevice("core", transport, NullLogger.Instance)
    {
        /// <summary>The cap the next read answers with. A test lowers or raises it between starts.</summary>
        public int CapHz { get; set; } = CappedHz;

        public override Task<CapabilityDocument?> ReadCapabilityDocumentAsync(CancellationToken cancellationToken = default)
        {
            var document = new CapabilityDocument
            {
                SchemaVersion = 2,
                Streaming = new CapabilityStreaming
                {
                    MaximumSampleRateHz = BoardCeilingHz,
                    CurrentMaximumSampleRateHz = CapHz,
                    RateValidation = "error",
                },
            };
            Metadata = Metadata.WithCapabilityDocumentForTest(document);
            return Task.FromResult<CapabilityDocument?>(document);
        }
    }
}
