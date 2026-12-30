using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A concrete <see cref="AbstractStreamingDevice"/> whose only addition is a way to replay the
/// Core status transition that a real transport reports when a connection goes away.
/// </summary>
/// <remarks>
/// <para>
/// The base class needs two members implemented and neither is exercised here: no test
/// using this double connects or sends anything. There is no Core device behind it,
/// which is exactly the state a wrapper is in for the properties these tests read
/// (<c>IsConnected</c> is false, <c>IsStreaming</c> is false), and it keeps the tests off any
/// transport.
/// </para>
/// <para>
/// Driving <c>OnCoreStatusChanged</c> directly is the seam these tests use because the real
/// producer is <c>DaqifiDevice.StatusChanged</c>, which cannot be raised without a live transport
/// — the one part of the path a unit test cannot own. Everything downstream of it, which is the
/// whole of the behaviour under test, is real code.
/// </para>
/// </remarks>
internal sealed class DroppableTestDevice : AbstractStreamingDevice
{
    public DroppableTestDevice(string serialNumber = "SN-TEST", ConnectionType connectionType = ConnectionType.Wifi)
    {
        DeviceSerialNo = serialNumber;
        Name = serialNumber;
        _connectionType = connectionType;
    }

    private readonly ConnectionType _connectionType;

    public override ConnectionType ConnectionType => _connectionType;

    protected override void SendMessage(IOutboundMessage<string> message)
    {
        if (!RecordSentMessages)
        {
            throw new NotSupportedException();
        }

        SentMessages.Add(message);
    }

    /// <summary>
    /// When set, <see cref="SendMessage"/> records each command in <see cref="SentMessages"/>
    /// instead of throwing.
    /// </summary>
    public bool RecordSentMessages { get; init; }

    /// <summary>The commands sent while <see cref="RecordSentMessages"/> is set.</summary>
    public List<IOutboundMessage<string>> SentMessages { get; } = [];

    /// <summary>Raises <c>PropertyChanged</c> for <paramref name="propertyName"/> from the real
    /// device's own notification path.</summary>
    public void Announce(string propertyName) => OnPropertyChanged(propertyName);

    /// <summary>How many times <see cref="RebootAsync"/> ran.</summary>
    public int RebootCalls { get; private set; }

    /// <summary>A reboot that works. This double has no connection for a real one.</summary>
    public override Task RebootAsync()
    {
        RebootCalls++;
        return Task.CompletedTask;
    }

    /// <summary>How many times <see cref="Disconnect"/> ran — each call disposes the connection.</summary>
    public int DisconnectCalls { get; private set; }

    /// <summary>
    /// Reports a successful connect without opening anything, so a test can drive
    /// <c>ConnectionManager.Connect</c> down its accept-the-device path. The real
    /// <see cref="AbstractStreamingDevice.Connect"/> needs a transport this double has no business
    /// owning; what the test is checking is what the manager does once a device has connected.
    /// </summary>
    public bool PretendConnectSucceeds { get; init; }

    /// <summary>
    /// Reports a successful connect whose transport is already gone by the time the call returns —
    /// the narrow window between <c>Connect()</c> succeeding and the manager wiring its loss
    /// handler, where a drop is unobservable and the only signal left is the device's own state.
    /// </summary>
    public bool PretendTransportDiesDuringConnect { get; init; }

    /// <summary>
    /// Backs <see cref="IsConnected"/> for the pretend-connect path. The real property reads
    /// <c>CoreDevice?.IsConnected</c>, and this double has no Core device — so without this the
    /// double would report itself permanently disconnected and could never be accepted.
    /// </summary>
    private bool _pretendConnected;

    public override bool IsConnected
    {
        get
        {
            // Core reports the loss at the first read after the manager has wired its loss
            // handler: the window between SubscribeDeviceEvents and the end of Connect.
            if (PretendLostOnceWired && _pretendConnected && HasConnectionLostSubscriber())
            {
                ReportCoreStatus(DeviceState.Lost);
            }

            return PretendConnectSucceeds || PretendTransportDiesDuringConnect || PretendLostOnceWired
                ? _pretendConnected
                : base.IsConnected;
        }
    }

    /// <summary>
    /// Connects, then has Core report the transport <see cref="DeviceState.Lost"/> as soon as
    /// the manager has attached its loss handler and reads the device state again (#617 review).
    /// The handler posts its teardown to the UI thread, so a test that queues that post sees the
    /// device still listed while its transport is gone, which is the state the manager must catch.
    /// </summary>
    public bool PretendLostOnceWired { get; init; }

    private bool HasConnectionLostSubscriber() =>
        typeof(AbstractStreamingDevice)
            .GetField(nameof(ConnectionLost), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?
            .GetValue(this) != null;

    /// <summary>
    /// When set, <see cref="Connect"/> publishes this serial number as it returns, reproducing the
    /// device whose identity is not knowable until it has connected — a WiFi unit's serial arrives
    /// with its first status message, so the manager's pre-connect duplicate check has nothing to
    /// compare and only the post-connect one can see the clash.
    /// </summary>
    public string? SerialRevealedOnConnect { get; init; }

    /// <summary>
    /// Completes as soon as <see cref="Connect"/> has been entered, so a test can wait until this
    /// device's connect is genuinely in flight before starting another one.
    /// </summary>
    public TaskCompletionSource ConnectEntered { get; } = new();

    /// <summary>
    /// When set, <see cref="Connect"/> waits on it before doing anything, so a test can pin the
    /// order in which two overlapping connects finish. Null (the default) means no gate.
    /// </summary>
    /// <remarks>
    /// Blocking is the right shape here: <c>ConnectionManager.Connect</c> calls this from inside a
    /// <c>Task.Run</c>, so the wait sits on a pool thread and never on the caller's.
    /// </remarks>
    public TaskCompletionSource? ConnectGate { get; init; }

    public override bool Connect()
    {
        ConnectEntered.TrySetResult();
        ConnectGate?.Task.GetAwaiter().GetResult();

        if (SerialRevealedOnConnect != null)
        {
            DeviceSerialNo = SerialRevealedOnConnect;
        }

        if (PretendTransportDiesDuringConnect)
        {
            _pretendConnected = false;
            return true;
        }

        if (!PretendConnectSucceeds && !PretendLostOnceWired)
        {
            return base.Connect();
        }

        _pretendConnected = true;
        return true;
    }

    public override bool Disconnect()
    {
        DisconnectCalls++;
        _pretendConnected = false;
        return base.Disconnect();
    }

    /// <summary>Replays what Core reports when the transport's status changes.</summary>
    /// <remarks>
    /// The state is settled BEFORE the raise, matching the real wrapper: Core has already moved the
    /// device off Connected by the time it reports the transition, so a subscriber reading
    /// <see cref="IsConnected"/> during teardown must see the settled value.
    /// </remarks>
    public void ReportCoreStatus(DeviceState status)
    {
        if (status is DeviceState.Lost or DeviceState.Failed)
        {
            _pretendConnected = false;
        }

        OnCoreStatusChanged(this, new DeviceStateChangedEventArgs(DeviceState.Ready, status));
    }
}

/// <summary>
/// A minimal <see cref="AbstractChannel"/>. The teardown tests care only about channel identity
/// and about which instances get released, so everything else is the simplest implementation that
/// satisfies the base class.
/// </summary>
internal sealed class FakeChannel : AbstractChannel
{
    /// <param name="name">The channel's label.</param>
    /// <param name="deviceSerialNo">The owning device's serial number.</param>
    /// <param name="index">
    /// The input number. Channel identity is the device, the type and this index (#670), so a device
    /// with several fake channels must give each its own.
    /// </param>
    public FakeChannel(string name, string deviceSerialNo, int index = 0)
    {
        _name = name;
        DeviceSerialNo = deviceSerialNo;
        Index = index;
    }

    private string _name;
    private ChannelDirection _direction = ChannelDirection.Input;
    private bool _isActive = true;

    public override string Name
    {
        get => _name;
        set => _name = value;
    }

    public override ChannelDirection Direction
    {
        get => _direction;
        set => _direction = value;
    }

    public override int Index { get; }
    public override string PhysicalName => Daqifi.Avalonia.Tests.Channels.TestChannelNames.Physical(Type, Index);

    public override ChannelType Type => ChannelType.Analog;

    // Core 2.0 makes the production IsActive read-only; a test sets this double's.
    public override bool IsActive => _isActive;

    public bool Active
    {
        get => _isActive;
        set => _isActive = value;
    }

    public override bool IsDigital => false;

    public override bool IsAnalog => true;
}
