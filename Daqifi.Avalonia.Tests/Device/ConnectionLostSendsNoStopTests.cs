using Daqifi.Core.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #690, M10: when Core reports a drop, <c>AbstractStreamingDevice.OnConnectionLost</c>
/// marks the stream inactive and must not call <c>StopStreaming</c>, because that writes a stop
/// command to the transport that just died, on Core's transport thread.
/// </summary>
/// <remarks>
/// <para>
/// A real drop cannot show the guard. Core sets the device to <see cref="DeviceState.Lost"/>
/// before it raises <c>StateChanged</c>, so a <c>StopStreaming</c> inside the report finds the
/// device not connected and Core refuses the write. These tests replay the
/// <see cref="DeviceState.Lost"/> report while the Core device still reads connected. That is the
/// state in which a call to <c>StopStreaming</c> would reach the wire, so the test fails if
/// somebody adds the call, whatever order a future Core uses.
/// </para>
/// <para>
/// Everything is production code except the replay: a real Core <see cref="DaqifiStreamingDevice"/>
/// on <see cref="CapturingTransport"/>, and the real <see cref="SerialStreamingDevice"/>.
/// </para>
/// </remarks>
public sealed class ConnectionLostSendsNoStopTests : IDisposable
{
    private const string StopCommand = "SYSTem:StopStreamData";

    // Long enough for Core's producer thread to flush a queued write; see the positive twin.
    private static readonly TimeSpan WriteWait = TimeSpan.FromSeconds(1);

    private readonly CapturingTransport _transport = new();
    private readonly DaqifiStreamingDevice _core;
    private readonly ReplayingSerialDevice _device;

    public ConnectionLostSendsNoStopTests()
    {
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.StartStreaming();
        _device = new ReplayingSerialDevice(_core) { IsStreaming = true };
        _transport.ClearSent();
    }

    public void Dispose()
    {
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
    }

    /// <summary>
    /// The positive twin: from the same state, <c>StopStreaming</c> does write the stop command.
    /// So the probe below can see the write, and the empty result there means something.
    /// </summary>
    [Fact]
    public void StopStreaming_on_a_streaming_device_writes_the_stop_command()
    {
        _device.StopStreaming();

        Assert.True(_transport.WaitForSentText(StopCommand, WriteWait), $"Sent: {_transport.SentText}");
    }

    [Fact]
    public void A_lost_report_marks_the_stream_inactive_and_writes_no_stop_command()
    {
        _device.ReplayCoreLost();

        // The premise: Core still reads connected, so Core would not refuse a stop command.
        Assert.True(_core.IsConnected);
        Assert.False(_device.IsStreaming);
        Assert.False(_transport.WaitForSentText(StopCommand, WriteWait), $"Sent: {_transport.SentText}");
    }

    /// <summary>The real USB wrapper on a connected Core device, with a replay of Core's drop report.</summary>
    private sealed class ReplayingSerialDevice : SerialStreamingDevice
    {
        private readonly DaqifiStreamingDevice _core;

        public ReplayingSerialDevice(DaqifiStreamingDevice core)
            : base("/dev/cu.usbmodem-test-690", core)
        {
            _core = core;
        }

        public void ReplayCoreLost() =>
            OnCoreStatusChanged(_core, new DeviceStateChangedEventArgs(DeviceState.Ready, DeviceState.Lost));
    }
}
