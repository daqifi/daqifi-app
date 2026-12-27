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
/// Issue #1313: the phone's Live Graph had a trace for the analog inputs only. A stream of a digital
/// input alone was an empty grey box.
/// </summary>
/// <remarks>The device is set up as in <see cref="MobileShellPlotFeedTests"/>.</remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellDigitalPlotTests : IDisposable
{
    private readonly CapturingTransport _transport = new();
    private readonly CoreStreamingDevice _core;
    private readonly ShellTestDevice _device;
    private readonly MobileShellViewModel _shell = new() { StreamingFrequencyMemory = TestSettings.Private() };
    private readonly long _start = new DateTime(2026, 12, 5).Ticks;

    public MobileShellDigitalPlotTests()
    {
        _shell.PostToUiThread = action => action();
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 2, AnalogInRes = 65535, DigitalPortNum = 4 });

        _device = new ShellTestDevice("Digital plot test device");
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);
        _device.AdoptInto(_shell);
    }

    public void Dispose()
    {
        _shell.Dispose();
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
    }

    [Fact]
    public void A_stream_of_one_digital_input_has_a_series_with_its_levels()
    {
        Start(analog: [], digital: [1]);

        Publish(ChannelType.Digital, 1, 0, 1, 0);

        var series = Assert.Single(_shell.Series);
        Assert.True(series.IsDigital);
        Assert.Equal(Input(ChannelType.Digital, 1).Name, series.Name);
        Assert.Equal(MobileShellViewModel.SeriesColorArgb(Input(ChannelType.Digital, 1)), series.ColorArgb);
        Assert.Equal(new double[] { 0, 1, 0 }, Values(series));
    }

    /// <summary>AI1 and DIO1 have the same index. Each keeps its own samples, and the analog one is first.</summary>
    [Fact]
    public void An_analog_and_a_digital_input_with_one_index_keep_their_own_samples()
    {
        Start(analog: [1], digital: [1, 0]);

        Publish(ChannelType.Digital, 1, 1, 0);
        Publish(ChannelType.Analog, 1, 2.5, 2.6, 2.7);

        Assert.Equal([false, true, true], _shell.Series.Select(s => s.IsDigital));
        Assert.Equal([Input(ChannelType.Analog, 1).Name, Input(ChannelType.Digital, 0).Name, Input(ChannelType.Digital, 1).Name],
            _shell.Series.Select(s => s.Name));
        Assert.Equal(new[] { 2.5, 2.6, 2.7 }, Values(_shell.Series[0]));
        Assert.Empty(Values(_shell.Series[1]));
        Assert.Equal(new double[] { 1, 0 }, Values(_shell.Series[2]));
    }

    private void Start(int[] analog, int[] digital)
    {
        foreach (var channel in _device.DataChannels.ToList())
        {
            var wanted = (channel.Type == ChannelType.Analog ? analog : digital).Contains(channel.Index);
            if (wanted && !channel.IsActive) { _device.AddChannel(channel); }
            if (!wanted && channel.IsActive) { _device.RemoveChannel(channel); }
        }
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
    }

    private void Publish(ChannelType type, int index, params double[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            Input(type, index).ActiveSample = new DataSample
            {
                Value = values[i],
                TimestampTicks = _start + i * TimeSpan.TicksPerMillisecond * 10,
            };
        }
    }

    private IChannel Input(ChannelType type, int index) =>
        _device.DataChannels.Single(c => c.Type == type && c.Index == index);

    private static double[] Values(ChannelSeries series)
    {
        var values = new double[series.Capacity];
        var count = series.CopyTo(values, new double[series.Capacity]);
        return values[..count];
    }
}
