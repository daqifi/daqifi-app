using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Microsoft.Extensions.Logging.Abstractions;
using AnalogChannel = Daqifi.Desktop.Channel.AnalogChannel;
using DigitalChannel = Daqifi.Desktop.Channel.DigitalChannel;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// An app device wrapper over a real, connected Core device on a <see cref="CapturingTransport"/>,
/// with analog inputs that are Core's own channels. What the app sends the board is read off the
/// wire.
/// </summary>
/// <remarks>
/// Core 2.0 owns a channel's enabled state and the commands that change it: the wrapper's
/// <c>AddChannel</c> and <c>RemoveChannel</c> run Core's <c>EnableChannels</c> and
/// <c>DisableChannel</c>, which send the enable mask and record the state. A wrapper with no Core
/// device behind it, which these tests used up to Core 1.10.0, now sends nothing and changes
/// nothing, so a test of what a channel switch does needs a Core device that can carry it out.
/// </remarks>
internal class CoreBackedBenchDevice : AbstractStreamingDevice, IDisposable
{
    private const string AdcMaskCommand = "ENAble:VOLTage:DC ";

    private readonly CapturingTransport _transport;
    private readonly RecordingCoreDevice _core;

    /// <param name="analogInputs">How many analog inputs the Core device describes.</param>
    /// <param name="digitalChannels">How many digital channels the Core device describes.</param>
    /// <param name="usb">Whether the link is USB, which Core 2.0 requires for SD logging.</param>
    public CoreBackedBenchDevice(int analogInputs = 4, int digitalChannels = 0, bool usb = false, bool answersErrorQueue = false)
    {
        _transport = new CapturingTransport(answersErrorQueue) { IsUsbConnection = usb };
        _core = new RecordingCoreDevice(_transport);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = (uint)analogInputs,
            AnalogInRes = 65535,
            DigitalPortNum = (uint)digitalChannels,
        });
        _core.Metadata = _core.Metadata with { FirmwareVersion = "3.10.0" };
        CoreDevice = _core;
    }

    public override ConnectionType ConnectionType => ConnectionType.Usb;

    /// <inheritdoc cref="CapturingTransport.BeforeClose"/>
    public Action? BeforeClose
    {
        set => _transport.BeforeClose = value;
    }

    /// <inheritdoc cref="CapturingStream.StandbyAnswers"/>
    public int StandbyAnswers
    {
        set => _transport.StandbyAnswers = value;
    }

    /// <inheritdoc cref="CapturingStream.RefusedStarts"/>
    public int RefusedStarts
    {
        set => _transport.RefusedStarts = value;
    }

    /// <inheritdoc cref="CapturingStream.RefusesNames"/>
    public bool RefusesNames
    {
        set => _transport.RefusesNames = value;
    }

    /// <inheritdoc cref="CapturingStream.DeviceLog"/>
    public string? DeviceLog
    {
        set => _transport.DeviceLog = value;
    }

    /// <summary>The Core device behind this wrapper.</summary>
    public TestCoreDevice Core => _core;

    /// <summary>Wraps Core's analog input <paramref name="channelNumber"/> and adds it, named <paramref name="name"/>.</summary>
    public AnalogChannel AddAnalogInput(int channelNumber, string name)
    {
        var coreChannel = _core.GetChannelsSnapshot()
            .OfType<IAnalogChannel>()
            .Single(c => c.ChannelNumber == channelNumber);
        var channel = new AnalogChannel(this, coreChannel) { Name = name };
        DataChannels.Add(channel);
        return channel;
    }

    /// <summary>Wraps Core's digital channel <paramref name="channelNumber"/> and adds it, named <paramref name="name"/>.</summary>
    public DigitalChannel AddDigitalChannel(int channelNumber, string name)
    {
        var coreChannel = _core.GetChannelsSnapshot()
            .OfType<IDigitalChannel>()
            .Single(c => c.ChannelNumber == channelNumber);
        var channel = new DigitalChannel(this, coreChannel) { Name = name };
        DataChannels.Add(channel);
        return channel;
    }

    /// <summary>SD operations go to the same Core device, as they do for a USB device.</summary>
    protected override Daqifi.Core.Device.DaqifiStreamingDevice? CoreDeviceForSd => CoreDevice;

    /// <summary>Every command sent to the board, in order.</summary>
    /// <remarks>
    /// Recorded where Core's commands enter its send path rather than read off the transport:
    /// Core writes through a queued producer on its own thread, so the transport can lag the call
    /// that sent the command.
    /// </remarks>
    internal IReadOnlyList<string> Sent => _core.Sent;

    /// <summary>
    /// Runs on the sending thread after each text command. Core waits for the board's answer only
    /// after this returns, so a test can act between a command and its confirmation.
    /// </summary>
    internal Action<string>? AfterSend
    {
        set => _core.AfterSend = value;
    }

    /// <summary>The last analog-input enable mask the board was sent.</summary>
    internal string LastAdcMask() =>
        Sent.Last(s => s.StartsWith(AdcMaskCommand, StringComparison.Ordinal))[AdcMaskCommand.Length..];

    /// <summary>A Core device that records each text command as it is sent.</summary>
    internal sealed class RecordingCoreDevice(CapturingTransport transport)
        : TestCoreDevice("bench-core", transport, NullLogger.Instance)
    {
        private readonly Lock _gate = new();
        private readonly List<string> _sent = [];

        public Action<string>? AfterSend { get; set; }

        public IReadOnlyList<string> Sent
        {
            get
            {
                lock (_gate)
                {
                    return [.. _sent];
                }
            }
        }

        public override void Send<T>(Daqifi.Core.Communication.Messages.IOutboundMessage<T> message)
        {
            base.Send(message);

            // After the base call, so a command Core refused is not recorded as sent.
            if (message.Data is string command)
            {
                lock (_gate)
                {
                    _sent.Add(command);
                }

                AfterSend?.Invoke(command);
            }
        }
    }

    public void Dispose()
    {
        CoreDevice = null;
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
    }
}
