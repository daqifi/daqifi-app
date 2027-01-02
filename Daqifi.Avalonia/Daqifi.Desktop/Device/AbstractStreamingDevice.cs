using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Logger; // LoggingManager.RecordedNamesFor
using Daqifi.Desktop.Loggers; // SdCardLogChannelStore (#777)
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Core.Communication;
using Daqifi.Core.Device.Network;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using Daqifi.Desktop.Models;
using System.Globalization;
using System.IO;
using ScpiMessageProducer = Daqifi.Core.Communication.Producers.ScpiMessageProducer;
using CommunityToolkit.Mvvm.ComponentModel; // Added using
using Daqifi.Core.Device; // Added for DeviceType, DeviceTypeDetector, DeviceMetadata, DeviceCapabilities, DeviceState
using Daqifi.Core.Communication.Transport; // Added for TransportNotConnectedException (typed connect-classification)
using Daqifi.Core.Communication.Messages; // Added for IInboundMessage
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;
using Daqifi.Core.Device.Diagnostics;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Device.Capabilities;
using CoreSdCardFileInfo = Daqifi.Core.Device.SdCard.SdCardFileInfo;
using CoreWifiLinkState = Daqifi.Core.Device.Network.WifiLinkState;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Desktop.Device;

// Changed base class and added partial keyword
public abstract partial class AbstractStreamingDevice : ObservableObject, IStreamingDevice
{
    private readonly ParkedCommandFollower _parkedCommands;
    private readonly DigitalOutputs _digitalOutputs;

    /// <summary>
    /// How the device reaches the UI thread. Core raises its events from its own threads, and bindings
    /// read this device and its channels.
    /// </summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    protected AbstractStreamingDevice()
    {
        _parkedCommands = new ParkedCommandFollower(
            () => CoreDevice, notify => UiThread.RunOrPost(notify), AppLogger, () => this.LogName());
        _digitalOutputs = new DigitalOutputs(
            () => CoreDevice, ExecuteDeviceCommand, _parkedCommands, AppLogger, () => this.LogName(),
            () => OnPropertyChanged(nameof(PwmFrequencyHz)));
        Rate = new StreamRate(() => Capabilities, AppLogger, () => DisplayIdentifier, RaiseRateChanged);
    }

    public abstract ConnectionType ConnectionType { get; }

    /// <summary>
    /// The rate in Hz a device starts at before the user or a profile chooses one (#770). At 1 Hz, as
    /// upstream has it, the first live graph of a new user looks frozen.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public const int DefaultStreamingFrequency = 100;

    /// <summary>The rate that was set and the rate of the latest start.</summary>
    internal StreamRate Rate { get; }

    /// <summary>The highest rate in Hz that this device says it can run at (<see cref="StreamRate.MaximumHz"/>).</summary>
    // Downstream-only: no upstream counterpart.
    public int MaxStreamingFrequency => Rate.MaximumHz;

    /// <summary>The rate in Hz that was set, held to what the device can run at (<see cref="StreamRate.RequestedHz"/>).</summary>
    // The member exists upstream; the guard does not — upstream is the same unguarded
    // [ObservableProperty] field this replaces, so it stores 0, -1 and 1001 too.
    public int StreamingFrequency
    {
        get => Rate.RequestedHz;
        set => Rate.RequestedHz = value;
    }

    /// <summary>The rate in Hz that the device runs at (<see cref="StreamRate.RunningHz"/>).</summary>
    // Downstream-only: no upstream counterpart.
    public int RunningStreamingFrequency => Rate.RunningHz(IsStreaming);

    private void RaiseRateChanged()
    {
        OnPropertyChanged(nameof(StreamingFrequency));
        if (!IsStreaming)
        {
            OnPropertyChanged(nameof(RunningStreamingFrequency));
        }
    }

    // DeviceType property with default value of Unknown.
    // HasWincWifiModule now reads Core's capability flag rather than DeviceType, but the two are
    // refreshed by the same HydrateDeviceMetadata call, so this notification is still the one that
    // covers a board becoming known. HydrateDeviceMetadata raises it explicitly as well, for the
    // case where the capabilities are re-derived without DeviceType changing value.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWincWifiModule))]
    private DeviceType _deviceType = DeviceType.Unknown;

    /// <summary>
    /// Device-wide PWM frequency shown (and commanded on the first enable) before the user
    /// picks one. The device does not report its frequency usefully — readback echoes the
    /// last request — so the session starts from a mid-range default.
    /// </summary>
    private List<SdCardFile> _sdCardFiles = [];

    // Occurrence counters for the three per-message paths. See ReportStreamProcessingFailure —
    // these exist so a persistent fault is reported with its frequency instead of once per
    // streamed message. Reset when streaming starts, so each session reports afresh rather than
    // inheriting the previous session's suppression.
    // long, not int: at the documented 1 kHz persistent-failure rate an int wraps negative
    // after ~24.9 days, and a negative occurrence fails IsPowerOfTen while satisfying
    // "< FullyLoggedFailureCount" — so every message would take the warning branch and the
    // throttle would invert into exactly the write storm it exists to prevent.
    private long _analogProcessingFailureCount;
    private long _digitalProcessingFailureCount;
    private long _debugDataFailureCount;
    private long _deviceMessageFailureCount;

    /// <summary>What the stream lost in the current session. Reset with the counters above.</summary>
    private readonly StreamLossReport _losses = new(AppLogger.Instance);

    /// <summary>The log lines of the frames in debug mode. A test can replace it.</summary>
    internal DebugFrameLog DebugFrameLog { get; set; } = new(AppLogger.Instance, TimeProvider.System);

    // Protocol handler for automatic message routing
    private ProtobufProtocolHandler? _protocolHandler;

    /// <summary>
    /// The Core channels whose decoded samples this device publishes, each with the handler it
    /// subscribed. Rebuilt by <see cref="SubscribeToCoreSamples"/> whenever the channel list is
    /// synchronized from Core, and emptied when Core's events are unsubscribed.
    /// </summary>
    /// <remarks>
    /// Core decodes every stream frame once, on its consumer thread, and raises
    /// <c>SampleReceived</c> on each enabled channel (issue #440). This device used to run its own
    /// copy of that decode on the same frame. Locked on itself: the channel list is synchronized
    /// from Core's <c>ChannelsPopulated</c>, which Core can raise off the UI thread, and the
    /// subscriptions are dropped on disconnect.
    /// </remarks>
    private readonly List<(Daqifi.Core.Channel.IChannel Channel, EventHandler<Daqifi.Core.Channel.SampleReceivedEventArgs> Handler)>
        _coreSampleSubscriptions = [];

    // The host timestamp of the frame Core is decoding, when that frame follows a gap Core found in
    // the stream (issue #629); otherwise null. Every sample of one frame carries the same timestamp,
    // so a sample whose timestamp is this one follows the gap. Written and read only on Core's
    // consumer thread: Core raises GapDetected on that thread, inside the decode of the frame and
    // before the frame's samples. Cleared at the start of the next frame, and before each session
    // starts. Core starts each frame with one of two events, before it decodes the frame: the raw
    // frame (OnStreamMessageReceived), or StreamFrameDiscarded when it holds back the raw frame,
    // as for the firmware's short warm-up frame (issue #351). Both events clear it. A repeated
    // device counter gives the next frame the same timestamp, so the timestamp alone cannot end
    // the mark; the comparison only keeps the mark on one timestamp if Core ever starts a frame
    // with neither event.
    private DateTime? _gapFrameTimestamp;

    // The device counter of the frame Core is decoding, when that frame is a digital-only time
    // point in a session with analog channels (issue #817); otherwise null. The digital samples
    // of such a frame are not published, so every channel has one sample per analog time point.
    // This is the rule the SD import applies (#800). Set at the start of each frame, by the same
    // two events that clear _gapFrameTimestamp, and read on Core's consumer thread. Core 2.1.0
    // publishes no sample of the firmware's short warm-up frame (daqifi-core#1093), so only a raw
    // frame with digital data and no analog values sets it.
    private uint? _digitalOnlyFrameCounter;

    // True when Core found a gap on a digital-only time point, whose samples are not published
    // (issue #817, review of PR #823). The first sample published after it moves the gap mark to
    // its own frame, so the plot still breaks the line. Not set before the first raw frame of the
    // session: the warm-up frames come before it, and no line is drawn yet that a break could split.
    private bool _gapMarkCarried;

    // The device counter on the last stream frame of this session, for DeviceMessage.Rollover.
    private bool _hasSeenStreamFrameCounter;
    private uint _lastStreamFrameCounter;

    // Every raw stream frame, never reset: a cursor for the stall watch (#1152). Written on the
    // receive thread, read on the UI thread.
    private long _receivedStreamFrameCount;

    /// <inheritdoc />
    public long ReceivedStreamFrameCount => Interlocked.Read(ref _receivedStreamFrameCount);

    // The levels of the last frame that had them (32 bits), how late it came in ms (16 bits), and above them the number of
    // these frames (1 to 65535, then 1 again). One number, so that the UI thread never reads half of a change.
    private long _streamedLevels;

    // When each pin changed in the stream, in ticks of the samples. 0 is not in this stream.
    private readonly long[] _levelSince = new long[32];

    /// <inheritdoc />
    // Downstream-only: no upstream counterpart.
    public virtual DateTime? StreamedLevelSince(int pin) =>
        pin >= 0 && pin < _levelSince.Length && Interlocked.Read(ref _levelSince[pin]) is var ticks and not 0 ? new DateTime(ticks) : null;

    // The shortest way of a frame of this stream: its arrival on StreamTicks less its time on the board, in ms. The two clocks
    // have different starts, so only the difference to the way of another frame has a meaning.
    private long _shortestWay = long.MaxValue;
    private long _shortestWayAt;
    private DateTime _lastOnBoard;

    /// <inheritdoc />
    // Downstream-only: no upstream counterpart.
    public virtual BoardLevels? StreamedLevels =>
        Interlocked.Read(ref _streamedLevels) is var levels and not 0
            ? new BoardLevels((uint)levels, levels >>> 48, TimeSpan.FromMilliseconds((ushort)(levels >>> 32))) : null;

    /// <summary>A good link has shorter pauses than this nearly always. At a slow rate it is some sample periods.</summary>
    private const int SilentAfterMs = 1000;
    private const int SilentAfterSamplePeriods = 4;

    // When this stream started and when it was told to stop, on the clock of _ownFrameSeenAt. 0 is never.
    private long _streamStartedAt;
    private long _streamStoppedAt;
    private long _silentAfterMs = SilentAfterMs;

    /// <summary>The clock of the times here, in milliseconds. The tests replace it.</summary>
    internal Func<long> StreamTicks { get; set; } = static () => Environment.TickCount64;

    /// <inheritdoc />
    public virtual bool IsStreamSilent
    {
        get
        {
            var started = Interlocked.Read(ref _streamStartedAt);
            if (started == 0 || !DataChannels.ToList().Exists(c => c.IsActive)) { return false; }
            var stopped = Interlocked.Read(ref _streamStoppedAt);
            var heard = Math.Max(started, Interlocked.Read(ref _ownFrameSeenAt));
            return (stopped == 0 ? StreamTicks() : stopped) - heard > Interlocked.Read(ref _silentAfterMs);
        }
    }

    // The last raw stream frame of this session and whether the device counter wrapped on it. Core
    // raises the raw frame before it decodes the frame, and StreamFrameDecoded after, on the same
    // thread, so OnCoreStreamFrameDecoded finds the raw frame of the frame it completes here.
    private (DaqifiOutMessage Message, bool Rollover)? _lastRawStreamFrame;

    /// <summary>
    /// The Core streaming device created by the shared <see cref="Connect"/> template,
    /// or null while disconnected.
    /// </summary>
    protected CoreStreamingDevice? CoreDevice { get; set; }

    /// <summary>
    /// Core streaming device used for SD card operations (USB devices only).
    /// </summary>
    protected virtual CoreStreamingDevice? CoreDeviceForSd => null;

    /// <summary>
    /// Core streaming device used for live stream start/stop operations.
    /// </summary>
    protected virtual CoreStreamingDevice? CoreDeviceForStreaming => CoreDevice;

    /// <summary>
    /// Core streaming device used for network configuration orchestration.
    /// </summary>
    protected virtual CoreStreamingDevice? CoreDeviceForNetworkConfiguration => CoreDevice;

    #region Properties

    protected readonly AppLogger AppLogger = AppLogger.Instance;

    /// <summary>
    /// Gets the device metadata from Core library
    /// </summary>
    public DeviceMetadata Metadata { get; protected internal set; } = new DeviceMetadata();

    /// <summary>
    /// Gets the device capabilities from Core's metadata
    /// </summary>
    public DeviceCapabilities Capabilities => Metadata.Capabilities;

    public DeviceMode Mode { get; private set; } = DeviceMode.StreamToApp;

    public SdCardLogFormat SdCardLogFormat { get; set; } = SdCardLogFormat.Protobuf;

    public bool IsLoggingToSdCard { get; private set; }

    public IReadOnlyList<SdCardFile> SdCardFiles => _sdCardFiles.AsReadOnly();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayIdentifier))]
    private string _name = string.Empty;

    /// <summary>Gets or sets the device MAC address. Backed by <see cref="Metadata"/>.</summary>
    public string MacAddress
    {
        get => Metadata.MacAddress;
        set { if (Metadata.MacAddress != value) { Metadata = Metadata with { MacAddress = value }; OnPropertyChanged(); } }
    }

    /// <summary>Gets the device part number. Backed by <see cref="Metadata"/>.</summary>
    public string DevicePartNumber => Metadata.PartNumber;

    /// <inheritdoc />
    // Downstream-only: no upstream counterpart.
    // The type from the property: a found device has one before it has metadata.
    public string ProductName =>
        Metadata.CapabilityDocument?.Identity?.ProductName ?? DeviceType.GetProductName() ?? DevicePartNumber;

    /// <inheritdoc />
    // Downstream-only: no upstream counterpart.
    public CapabilityChannel? DescriptionOf(ChannelType type, int index)
    {
        // Each kind has numbers of its own, from 0.
        var kind = type switch
        {
            ChannelType.Digital => CapabilityChannelKind.DigitalIo,
            ChannelType.AnalogOutput => CapabilityChannelKind.AnalogOutput,
            _ => CapabilityChannelKind.AnalogInput,
        };
        return Metadata.CapabilityDocument?.Channels.FirstOrDefault(c => c.Kind == kind && c.Id == index);
    }

    /// <summary>Gets or sets the device serial number. Backed by <see cref="Metadata"/>.</summary>
    public string DeviceSerialNo
    {
        get => Metadata.SerialNumber;
        set { if (Metadata.SerialNumber != value) { Metadata = Metadata with { SerialNumber = value }; OnPropertyChanged(); } }
    }

    /// <summary>Gets or sets the firmware version. Backed by <see cref="Metadata"/>.</summary>
    public string DeviceVersion
    {
        get => Metadata.FirmwareVersion;
        set { if (Metadata.FirmwareVersion != value) { Metadata = Metadata with { FirmwareVersion = value }; OnPropertyChanged(); } }
    }

    /// <summary>Gets or sets the IP address. Backed by <see cref="Metadata"/>.</summary>
    public string IpAddress
    {
        get => Metadata.IpAddress;
        set
        {
            if (Metadata.IpAddress != value)
            {
                Metadata = Metadata with { IpAddress = value };
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayIdentifier));
            }
        }
    }

    /// <summary>
    /// Gets the appropriate display identifier for this device based on connection type.
    /// Returns COM port for USB devices, IP address for WiFi devices.
    /// </summary>
    public virtual string DisplayIdentifier => ConnectionType switch
    {
        ConnectionType.Usb => GetUsbDisplayIdentifier(),
        ConnectionType.Wifi => IpAddress,
        _ => "Unknown"
    };

    /// <summary>
    /// Gets the device's user-defined friendly name, or an empty string when none is set.
    /// Read from Core's metadata on each status reply — see <see cref="OnStatusMessageReceived"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceDisplayName))]
    private string _friendlyName = string.Empty;

    /// <summary>
    /// Gets the best available human-readable name for this device.
    /// Returns the friendly name when set, then the serial number when populated,
    /// otherwise falls back to DisplayIdentifier.
    /// </summary>
    /// <remarks>
    /// The serial is shown in its display form (<see cref="DeviceSerials.ToDisplay"/>, the hex that
    /// <c>*IDN?</c> reports, issue #493). The friendly name is shown exactly as the owner set it,
    /// even when it is only digits, so the display rule is applied to the serial branch alone and
    /// never to this property's result.
    /// </remarks>
    public string DeviceDisplayName =>
        !string.IsNullOrWhiteSpace(FriendlyName) ? FriendlyName :
        !string.IsNullOrWhiteSpace(DeviceSerialNo) ? DeviceSerials.ToDisplay(DeviceSerialNo) : DisplayIdentifier;

    /// <inheritdoc />
    // Downstream-only: no upstream counterpart.
    // Kept, because the Log Summary reads it for each frame. The parts are compared, so it is never old.
    public string ShortLabel
    {
        get
        {
            var label = _shortLabel;
            if (label is null || label.FriendlyName != FriendlyName || label.ProductName != ProductName
                || label.Serial != DeviceSerialNo || label.Suffix != LabelSuffix)
            {
                label = new LabelParts(FriendlyName, ProductName, DeviceSerialNo, LabelSuffix,
                    DeviceLabels.InPieces(this).Text);

                // With none of the parts, the label is the port or the address, which can change.
                if (!string.IsNullOrWhiteSpace(FriendlyName) || !string.IsNullOrWhiteSpace(DeviceSerialNo))
                {
                    _shortLabel = label;
                }
            }

            return label.Text;
        }
    }

    private sealed record LabelParts(
        string? FriendlyName, string ProductName, string? Serial, string Suffix, string Text);

    private LabelParts? _shortLabel;

    /// <summary>
    /// The part of the serial that <see cref="ShortLabel"/> ends with while another connected device
    /// has the same name ("(E898)"), else empty. <see cref="ConnectionManager"/> sets it.
    /// </summary>
    internal string LabelSuffix
    {
        get => _labelSuffix;
        set
        {
            if (value == _labelSuffix) { return; }
            _labelSuffix = value;
            OnPropertyChanged(nameof(LabelSuffix));
        }
    }

    private string _labelSuffix = string.Empty;

    /// <inheritdoc />
    // Downstream-only: no upstream counterpart.
    public string PickerLabel => DeviceLabels.WithConnection(this);

    /// <summary>
    /// <see cref="PickerLabel"/>, because a screen reader gets this text for the device that a closed
    /// picker shows: the value of a ComboBox is the item's ToString(), not the text of its template.
    /// </summary>
    // Upstream has it for WiFi only, and it gives Name (the host name).
    public override string ToString() => PickerLabel;

    /// <summary>
    /// The name the connect dialog lists this device by while it is a discovery result
    /// (<see cref="DeviceLabels.ForDiscovery"/>, issue #816).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string DiscoveryLabel => DeviceLabels.ForDiscovery(this);

    /// <summary>
    /// The accessible name of this device's row in the connect dialog
    /// (<see cref="DeviceLabels.ForDiscoveryRow"/>, issue #1253).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string DiscoveryAutomationName => DeviceLabels.ForDiscoveryRow(this);

    /// <summary>
    /// Raises <see cref="ShortLabel"/>, <see cref="PickerLabel"/>, <see cref="DiscoveryLabel"/> and
    /// <see cref="DiscoveryAutomationName"/> with any property they are made from, so a rename
    /// reaches the legend and the Device Logs picker without a reconnect (issue #776). One place, so
    /// a new path that changes a part cannot forget the labels.
    /// </summary>
    /// <remarks>
    /// <see cref="DiscoveryLabel"/> goes through this virtual method, so a derived class can react
    /// to it (the WiFi row's secondary line does).
    /// </remarks>
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // Before the first message about this device can go into an error report.
        if (e.PropertyName is nameof(DeviceSerialNo)) { PrivateDetails.Hide(DeviceSerialNo, "<serial>"); }
        if (e.PropertyName is nameof(FriendlyName)) { PrivateDetails.Hide(FriendlyName, "<device>"); }
        // The name or the model, with the end of the serial number.
        if (e.PropertyName is nameof(ShortLabel) && !string.IsNullOrEmpty(DeviceSerialNo)) { PrivateDetails.Hide(ShortLabel, "<device>"); }

        if (e.PropertyName is nameof(FriendlyName) or nameof(DeviceType) or nameof(DevicePartNumber)
            or nameof(ProductName) or nameof(DeviceSerialNo) or nameof(DisplayIdentifier) or nameof(DeviceDisplayName) or nameof(Name)
            or nameof(LabelSuffix))
        {
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(ShortLabel)));
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(PickerLabel)));
            OnPropertyChanged(nameof(DiscoveryLabel));
        }

        // DisplayIdentifier is in it through DiscoveryLabel, which the block above raises for it.
        if (e.PropertyName is nameof(DiscoveryLabel) or nameof(DeviceVersion))
        {
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(DiscoveryAutomationName)));
        }
    }

    /// <summary>
    /// Gets the COM port identifier for USB devices. Override in derived classes.
    /// </summary>
    /// <returns>COM port name for USB devices</returns>
    protected virtual string GetUsbDisplayIdentifier()
    {
        return "USB";
    }

    /// <summary>
    /// The WiFi settings the NETWORK section of the device drawer edits and
    /// <see cref="UpdateNetworkConfiguration"/> sends. Raises <c>PropertyChanged</c> when it is
    /// replaced.
    /// </summary>
    /// <remarks>
    /// <see cref="NetworkConfiguration"/> is a plain Daqifi.Core class with no change notification,
    /// so the drawer can only see new values when this property gets a NEW instance. A notification
    /// with the same instance is not enough: Avalonia does not read a nested binding path again when
    /// its parent reports the same reference. <c>HydrateDeviceMetadata</c> therefore replaces the
    /// instance (issue #565).
    /// </remarks>
    [ObservableProperty]
    private NetworkConfiguration _networkConfiguration = new();

    /// <inheritdoc cref="IStreamingDevice.WifiLinkState"/>
    // Downstream-only: no upstream counterpart.
    [ObservableProperty]
    private WifiLinkState? _wifiLinkState;

    /// <summary>
    /// Reads <see cref="WifiLinkState"/> from the device again (issue #775). When the device has an
    /// address on the network, this also reads that address again, so that
    /// <see cref="IpAddress"/> is the address it has now and not the one it had at connect.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only a device on USB is asked. Over WiFi the answer would travel on the link it describes,
    /// so the connection itself is the answer. A device that streams or logs to its SD card is not
    /// asked either: each query is a text exchange, which pauses the stream decoding.
    /// </para>
    /// <para>
    /// A device that cannot answer gets <c>null</c>, which hides the status line: firmware older
    /// than 3.9.0, a refused or unanswered query, or a disconnect during the query. This is a
    /// status read, so it must not stop the drawer or the apply command that started it.
    /// </para>
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public async Task RefreshWifiLinkStateAsync(CancellationToken cancellationToken = default)
    {
        if (ConnectionType != ConnectionType.Usb || IsStreaming || IsLoggingToSdCard)
        {
            WifiLinkState = null;
            return;
        }

        try
        {
            WifiLinkState = await ReadWifiLinkStateAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warning(ex, $"Could not read the WiFi state of device {this.LogName()}.");
            WifiLinkState = null;
        }
    }

    /// <summary>
    /// Asks the Core device for its live WiFi link state and, when the device has an address on the
    /// network, for that address (<c>SYSTem:COMMunicate:LAN:ADDRess?</c>, daqifi-core#1087).
    /// </summary>
    /// <remarks>
    /// Virtual only so that tests can supply the answer without a transport. The address query reads
    /// only the address: no full status, so the channels and the drawer's WiFi fields stay as they
    /// are. A device that joins a new network has no address for some seconds (<c>null</c>). The one it
    /// had is then not its address, so it goes to <c>0.0.0.0</c>, as in a status of a device with no link.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    protected virtual async Task<WifiLinkState?> ReadWifiLinkStateAsync(CancellationToken cancellationToken)
    {
        var coreDevice = CoreDevice;
        if (coreDevice is not { IsConnected: true } || !coreDevice.Supports(DeviceFeature.WifiLinkStatus))
        {
            return null;
        }

        var state = await coreDevice.GetWifiLinkStateAsync(cancellationToken);
        if (state is CoreWifiLinkState.Connected or CoreWifiLinkState.AccessPointIdle)
        {
            IpAddress = (await coreDevice.GetActiveIpAddressAsync(cancellationToken) ?? System.Net.IPAddress.Any).ToString();
        }

        return state;
    }

    public List<IChannel> DataChannels { get; set; } = [];

    /// <summary>
    /// Gets whether the device is currently connected via its Core device.
    /// </summary>
    public virtual bool IsConnected => CoreDevice?.IsConnected == true;

    public bool IsStreaming { get; set; }

    /// <summary>
    /// Keeps the computer awake while this device streams. Tests replace it with a recording fake.
    /// </summary>
    // Downstream-only: upstream calls SetThreadExecutionState inline, on the caller's thread.
    internal IKeepAwake KeepAwake { get; set; } = KeepAwakeOwner.ForThisProcess;

    /// <summary>
    /// Whether this device holds a <see cref="KeepAwake"/> request. Read and written only under
    /// <see cref="_keepAwakeGate"/>.
    /// </summary>
    /// <remarks>
    /// Several paths end a stream, and they overlap: a drop releases on Core's transport thread,
    /// and then the teardown <see cref="Disconnect"/> releases again on the UI thread. Only the
    /// first of them releases. A second release would end the request of a different device that
    /// still streams (issue #696).
    /// </remarks>
    private bool _holdsKeepAwake;

    /// <summary>
    /// Makes each change of <see cref="_holdsKeepAwake"/> and its request to
    /// <see cref="KeepAwake"/> one step, so the owner gets the requests in the order the flag
    /// changed.
    /// </summary>
    /// <remarks>
    /// Without it, a drop could occur after a start set the flag and before the start sent its
    /// request. The drop then sent its release first, the owner ignored it because nothing was
    /// held yet, and the late request stayed held for good (review on PR #697). Only the flag and
    /// the request run under the gate: the request only queues work for the owner's thread, so
    /// Core's transport thread never waits long here.
    /// </remarks>
    private readonly Lock _keepAwakeGate = new();

    private void AcquireKeepAwake()
    {
        lock (_keepAwakeGate)
        {
            if (_holdsKeepAwake)
            {
                return;
            }

            _holdsKeepAwake = true;
            KeepAwake.Acquire();
        }
    }

    private void ReleaseKeepAwake()
    {
        lock (_keepAwakeGate)
        {
            if (!_holdsKeepAwake)
            {
                return;
            }

            _holdsKeepAwake = false;
            KeepAwake.Release();
        }
    }

    /// <summary>
    /// Gets or sets whether a newer firmware release exists for this device. Observable because
    /// the release check sets it after the device tile exists, and the tile's UPDATE badge only
    /// reads it again on <c>PropertyChanged</c> (#568).
    /// </summary>
    [ObservableProperty]
    private bool _isFirmwareOutdated;

    /// <summary>
    /// True only for boards that carry a separately-flashable WINC1500 WiFi module. ESP32-based
    /// and unrecognized devices integrate WiFi into the SoC and expose no WINC firmware version —
    /// for those, <c>SYSTem:COMMunicate:LAN:GETChipInfo?</c> returns non-version data (e.g. the IP
    /// address), so the WiFi-firmware check must not run.
    /// </summary>
    /// <remarks>
    /// Reads Core's <see cref="DeviceCapabilities.HasWincWifiModule"/>, which exists (in Core's own
    /// words) to let consumers "ask Core whether WINC-specific handling … applies to a device
    /// instead of pattern-matching <c>DeviceType</c> themselves". The app previously kept its own
    /// copy of that board list; Core's is the one that gets updated when a board is added.
    /// </remarks>
    public bool HasWincWifiModule => Metadata.Capabilities.HasWincWifiModule;

    /// <summary>
    /// Gets or sets whether the device's WiFi module firmware needs flashing (below the minimum
    /// supported version or unreadable). Only meaningful when <see cref="HasWincWifiModule"/> is true.
    /// </summary>
    [ObservableProperty]
    private bool _isWifiFirmwareOutdated;

    /// <summary>
    /// Gets or sets the WiFi module firmware version reported by the device, or <c>"Unknown"</c>
    /// when the chip-info query could not be completed.
    /// </summary>
    [ObservableProperty]
    private string _wifiFirmwareVersion = "Unknown";

    /// <summary>
    /// Gets the device's hardware timestamp clock frequency in Hz.
    /// Sourced from the underlying Core device, which populates it from the
    /// <c>TimestampFreq</c> field in received status messages. The SD card parser gets the
    /// same clock through <see cref="GetSdCardParseConfiguration"/>.
    /// </summary>
    public uint TimestampFrequency => (CoreDeviceForSd ?? CoreDeviceForStreaming)?.TimestampFrequencyHz ?? 0;

    // Debug mode properties
    public bool IsDebugModeEnabled { get; private set; }
    public event Action<DebugDataModel>? DebugDataReceived;
    #endregion

    #region Device Messaging
    /// <summary>
    /// Sends a SCPI message to the device through Core, doing nothing but logging when the
    /// device is unavailable.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Checking <see cref="DaqifiDevice.IsConnected"/> and then calling <c>Send</c> is a race, not
    /// a guard: Core documents that <see cref="DaqifiDevice.Send{T}"/> throws
    /// <see cref="DeviceNotConnectedException"/> "with <c>IsShuttingDown</c> set, when a disconnect,
    /// dispose or auto-reconnect on another thread tears the send path down after this call has
    /// passed its connectivity guard — an ordinary race a long-lived sender should expect, not a
    /// defect". Every caller of this method is a UI command or property setter
    /// (<see cref="AddChannel"/>, <see cref="RemoveChannel"/>, <see cref="AddChannels"/>,
    /// <see cref="RemoveAllChannels"/>, <see cref="SetFriendlyNameAsync"/>, the mode switches), so an
    /// escaping throw reaches <c>Dispatcher.UIThread.UnhandledException</c> and ends the process
    /// (issue #291). Core 1.7.0 offers no try/no-throw <c>Send</c> overload, so the app owns this.
    /// </para>
    /// <para>
    /// Routed through <see cref="ExecuteDeviceCommand(string, Action{CoreStreamingDevice})"/> so
    /// unavailability behaves the same here as it already does for the DIO and PWM commands, and
    /// so all three transports answer the question once instead of three times over. Swallowing is
    /// right rather than merely convenient: <see cref="DaqifiDevice.Send{T}"/> is documented
    /// fire-and-forget — it returns before the write happens and reports delivery failures only via
    /// <c>SendFailed</c> — so a caller never had a synchronous success signal to lose.
    /// </para>
    /// <para>
    /// Virtual only so test doubles can capture traffic without a transport; the three real
    /// transports share this implementation. The command text is logged because a swallowed command
    /// is otherwise undiagnosable; nothing sensitive travels this path (Wi-Fi credentials go
    /// through Core's <c>UpdateNetworkConfigurationAsync</c>, never <c>SendMessage</c>).
    /// </para>
    /// </remarks>
    /// <param name="message">The SCPI message to send.</param>
    protected virtual void SendMessage(IOutboundMessage<string> message)
    {
        ExecuteDeviceCommand($"send '{message.Data}'", coreDevice => coreDevice.Send(message));
    }
    #endregion

    #region Core Connection Template
    /// <summary>
    /// Connects to the device using the shared Core connect/wire/initialize skeleton:
    /// tear down any previous connection, create the transport-specific Core device
    /// (<see cref="CreateCoreDevice"/>), subscribe Core events, initialize desktop state, then
    /// run Core's async initialization, which also waits for the device's first status message.
    /// On any failure the attempt is logged (<see cref="LogConnectFailure"/>) and fully cleaned
    /// up (<see cref="CleanupConnection"/>).
    /// </summary>
    /// <remarks>
    /// Synchronous by contract: <see cref="ConnectionManager"/> invokes <c>Connect()</c> from
    /// <c>Task.Run</c>, which is what makes blocking on <c>InitializeAsync()</c> safe here.
    /// Do not call this from the UI thread.
    /// </remarks>
    /// <returns><c>true</c> when the device connected and initialized; otherwise <c>false</c>.</returns>
    public virtual bool Connect()
    {
        LastConnectError = null;
        LastConnectOpenedLink = false;
        // Now, and not at the question: that can come later, and the status of the board can change its name.
        var boardName = TakeOverQuestion.NameOf(this);

        // A new session: its cleanup releases on the calling thread again (#890). And it must not
        // open the link while a release of the same endpoint still runs on the pool, from this
        // wrapper or from the dropped wrapper of an earlier connect. If that release does not end
        // in time, fail with a reason the user can retry rather than race the closing port.
        _connectionLost = false;
        LostToOtherProgram = OtherProgramUse.None;
        WasTakeOverDeclined = false;
        MayRetrySdCardLog = true;
        if (!PendingReleaseOfThisEndpoint().Wait(ReleaseWaitBeforeConnect))
        {
            LastConnectError = new TimeoutException(
                $"The previous connection to {DisplayIdentifier} is still closing. Try again in a moment.");
            LogConnectFailure(LastConnectError);
            return false;
        }

        // Ensure any previous connection state is cleaned up first
        CleanupConnection();
        _connectionEnd = new CancellationTokenSource();

        try
        {
            var coreDevice = CreateCoreDevice();
            if (coreDevice == null)
            {
                return false;
            }

            CoreDevice = coreDevice;
            LastConnectOpenedLink = true;

            // Point any already-attached diagnostics subscriber at THIS session's Core device.
            // Connect() is a template that can run again on the same wrapper (reconnect), and the
            // ErrorOccurred/SendFailed bridge binds lazily on first subscribe — see RebindDiagnostics.
            RebindDiagnostics();

            SubscribeCoreDeviceEvents(coreDevice);

            InitializeProtocolHandler();

            // Nothing before this line changes the board. The initialization below stops any stream.
            TakeBoardWithConsent(coreDevice, boardName);

            // Blocking on Core's async initialization is safe because Connect() is invoked
            // from Task.Run by ConnectionManager (see remarks).
            coreDevice.InitializeAsync(ChannelPopulationTimeout).GetAwaiter().GetResult();

            // Re-read Core's metadata now that initialization is complete. The only other hydrate
            // runs from ChannelsPopulated, which Core raises while waiting for the device's first
            // status message — i.e. BEFORE it asks the device to describe itself
            // (DaqifiDevice.InitializeAsync: WaitForChannelsPopulatedAsync, then
            // ReadCapabilityDocumentAsync). What that later step brings back is the capability
            // document, and it is the only thing in Core that moves Capabilities off the board
            // table — including MaximumSampleRateHz, which this wrapper's rate guard clamps against.
            // Core re-raises ChannelsPopulated after applying a document only when the document
            // adds analog-output channels, so on a board without those this call is the wrapper's
            // one chance to see it; drop it and the wrapper keeps the board-table defaults and a
            // null CapabilityDocument for the whole session. The ceiling itself is the device's to
            // state, never a figure worth writing down here — read Capabilities.MaximumSampleRateHz.
            // Pinned by AbstractStreamingDeviceMetadataHydrationTests.
            HydrateDeviceMetadata(coreDevice.Metadata);

            // Take ownership of the enabled-channel set before anything can render it. Must run
            // before RaiseIsConnectedChanged() below: that is what puts the device in front of the
            // UI, and the channel tiles read IsActive straight through to Core's IsEnabled.
            AdoptDeviceChannelSet(coreDevice);

            ReadOutputLevels(coreDevice);

            // Notify IsConnected on connect. Core sets Status=Connected inside CreateCoreDevice/
            // InitializeAsync — the first (and possibly only) transition can fire before the
            // StatusChanged handler is attached above, so raise it explicitly here too (issue #3).
            RaiseIsConnectedChanged();

            // A quiet WiFi console that the board closes gets one reconnect the user does not
            // see (issue #843). Core keeps the console open (daqifi-core#1105).
            ArmSilentReconnect(coreDevice);
            return true;
        }
        catch (TakeOverDeclinedException)
        {
            WasTakeOverDeclined = true;
            AppLogger.Information($"DAQiFi device {DisplayIdentifier} was not connected: the user left it to its present use.");
            CleanupConnection();
            return false;
        }
        catch (BoardNotTakenException ex)
        {
            LastConnectError = ex;
            AppLogger.Warning($"DAQiFi device {DisplayIdentifier} was not connected: {ex.Message}");
            CleanupConnection();
            return false;
        }
        catch (Exception ex)
        {
            LastConnectError = ToConnectError(ex);
            LogConnectFailure(LastConnectError);
            CleanupConnection();
            return false;
        }
    }

    /// <summary>
    /// How long a connect waits for the first status of the device. <c>null</c>, the value in the
    /// app, is Core's default (8 s). A test of a device that never sends one sets a short time.
    /// </summary>
    internal TimeSpan? ChannelPopulationTimeout { get; set; }

    /// <summary>
    /// The error that <see cref="LastConnectError"/> keeps and <see cref="LogConnectFailure"/> logs
    /// for an exception that a connect caught. A transport can replace a Core exception with one
    /// that carries what its callers need.
    /// </summary>
    protected virtual Exception ToConnectError(Exception ex) => ex;

    /// <summary>
    /// Why the last <see cref="Connect"/> failed: the exception it caught, or <c>null</c> when it
    /// succeeded, has not run, or failed without an exception.
    /// </summary>
    /// <remarks>
    /// <see cref="Connect"/> returns only <c>false</c>, and the reason went only to the log. The
    /// phone has no screen that shows the log, so it could not tell the user why (#593).
    /// </remarks>
    // WPF divergence: upstream Connect() keeps the reason in the log only.
    public Exception? LastConnectError { get; private set; }

    /// <summary>
    /// Whether the last <see cref="Connect"/> opened the link (the TCP connection or the serial
    /// port) before it ended. With a timeout in <see cref="LastConnectError"/>, it tells a device
    /// that accepted the connection and then did not answer from one that could not be reached
    /// (#1262).
    /// </summary>
    public bool LastConnectOpenedLink { get; private set; }

    /// <summary>
    /// Disconnects from the device: stops streaming, unsubscribes Core events, clears
    /// channels, and tears down the connection via <see cref="CleanupConnection"/>.
    /// </summary>
    /// <returns><c>true</c> when the disconnect completed; otherwise <c>false</c>.</returns>
    public virtual bool Disconnect()
    {
        StopStreamingBeforeTeardown();

        try
        {
            // Unsubscribe before clearing channels so a late ChannelsPopulated event
            // cannot repopulate the list after the clear.
            if (CoreDevice != null)
            {
                UnsubscribeCoreDeviceEvents(CoreDevice);
            }

            // Clear channels to prevent ghost channels on reconnect (Issue #29)
            AppLogger.Information($"Cleared {DataChannels.Count} channels for device {DeviceSerialNo}");
            DataChannels = [];
            AnalogOutputs = [];

            CleanupConnection();
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, $"Error disconnecting from DAQiFi device {DisplayIdentifier}");
            return false;
        }
    }

    /// <summary>
    /// Set before <see cref="Disconnect"/>, when the user chose to let the device go on with its log on the SD card.
    /// Otherwise the disconnect ends the log, because Core ends it with the stream.
    /// </summary>
    internal bool KeepsSdCardLogOnDisconnect { get; set; }

    private void StopStreamingBeforeTeardown()
    {
        if (KeepsSdCardLogOnDisconnect && IsLoggingToSdCard)
        {
            AppLogger.Information($"Device {DeviceSerialNo} goes on with its SD card log after the disconnect.");
            return;
        }

        try
        {
            StopStreaming();
        }
        catch (Exception ex)
        {
            // A dead transport (e.g., USB unplugged mid-stream) must not abort teardown.
            AppLogger.Warning(ex, $"Error stopping streaming while disconnecting DAQiFi device {DisplayIdentifier}");
        }
    }

    /// <summary>
    /// Creates and connects the transport-specific Core streaming device for the shared
    /// <see cref="Connect"/> template. Return <c>null</c> (after logging) to fail without an
    /// exception, or throw to route the failure through <see cref="LogConnectFailure"/>.
    /// Intermediate state assigned before a throw (e.g., a transport, or
    /// <see cref="CoreDevice"/> itself) is torn down by <see cref="CleanupConnection"/>.
    /// The default returns <c>null</c>; devices using the shared template must override.
    /// </summary>
    protected virtual CoreStreamingDevice? CreateCoreDevice() => null;

    /// <summary>
    /// Brings the device's enabled-channel set in line with the app's, which starts empty: a
    /// freshly connected device has nothing active until the user picks channels.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Core sets analog <c>IsEnabled</c> from the device's own <c>analog_in_port_enabled</c> mask on
    /// every status message (daqifi-core#409). Firmware persists its enabled set, so from the first
    /// status message onward the app inherits an active set it never asked for.
    /// </para>
    /// <para>
    /// That broke channel activation outright (upstream issue #811, ported as #165).
    /// <see cref="AnalogChannel.IsActive"/> reads straight through to Core's flag, so every tile
    /// rendered active while nothing was subscribed to <c>LoggingManager</c>;
    /// <c>ChannelsPaneViewModel.SelectAll</c> skips tiles already reporting active, so it became a
    /// no-op, no channel was ever subscribed, and <c>DaqifiViewModel.CanToggleLogging</c> — which
    /// counts subscribed channels — left Start Logging disabled with no way for the user to enable
    /// it. The user could not log at all.
    /// </para>
    /// <para>
    /// Reconciling toward the app rather than the device matches what already happened before
    /// Core 1.4.0 made the device's view visible: the first enable sends a set-replace mask
    /// computed from the app's own state, so the app has always owned the enabled set. This just
    /// makes that ownership explicit at connect instead of implicit at first click.
    /// </para>
    /// <para>
    /// Best-effort: a device that refuses the command is logged and left alone rather than failing
    /// the connection, since the user can still pick channels by hand.
    /// </para>
    /// <para>
    /// Internal rather than private so <c>Daqifi.Avalonia.Tests</c> can drive it against a real
    /// Core device whose channels report themselves enabled — the device state that triggers this
    /// is one the bench hardware does not present (see the PR), so the test is the only place the
    /// original failure is reproduced.
    /// </para>
    /// </remarks>
    /// <param name="coreDevice">The freshly initialized Core device.</param>
    internal void AdoptDeviceChannelSet(CoreStreamingDevice coreDevice)
    {
        ArgumentNullException.ThrowIfNull(coreDevice);

        var deviceReportedActive = coreDevice.Channels.Count(channel => channel.IsEnabled);
        if (deviceReportedActive == 0)
        {
            return;
        }

        try
        {
            coreDevice.DisableAllChannels();
            AppLogger.Information(
                $"Cleared {deviceReportedActive} channel(s) the device reported as already enabled on " +
                $"{DisplayIdentifier}, so the app starts from its own empty active set (issue #165).");
        }
        catch (Exception ex) when (!IsConnectionFatal(coreDevice, ex))
        {
            AppLogger.Warning(ex,
                $"Could not clear the device-reported enabled channels on {DisplayIdentifier}. " +
                "Channel tiles may show as active before any channel has been selected.");
        }
    }

    /// <summary>
    /// Shows the level of each output that the board drives already. A board keeps its outputs on when a connection
    /// ends, and its status gives only their direction, so the app showed LOW for a pin that was HIGH.
    /// </summary>
    /// <remarks>With no answer the connection stays, and the pins say that their level is unknown.</remarks>
    private void ReadOutputLevels(CoreStreamingDevice coreDevice)
    {
        // The level of a PWM pin is the one of a moment.
        var outputs = DataChannels.OfType<DigitalChannel>()
            .Where(pin => pin.Direction == Core.Channel.ChannelDirection.Output && !pin.IsPwmEnabled).ToList();
        if (outputs.Count == 0) { return; }

        var high = AskForHighPins(coreDevice, outputs);
        foreach (var pin in outputs) { pin.ShowLevelOfBoard(high?.Contains(pin.Index)); }
    }

    /// <summary>The outputs that are HIGH, or null when the board does not say it, or not clearly.</summary>
    /// <remarks>
    /// Over WiFi an answer can come late, and Core then takes it as the answer to the next question. A plain "0" for
    /// another question would show each output as LOW. So two answers in a row must agree. Only the outputs count: an
    /// input can change in between.
    /// </remarks>
    /// <param name="answered">Gets the error of each question, or null for one that the board answered with levels.</param>
    private HashSet<int>? AskForHighPins(CoreStreamingDevice coreDevice, List<DigitalChannel> outputs, Action<Exception?>? answered = null)
    {
        HashSet<int>? last = null;
        var failures = 0;
        for (var i = 0; i < MostLevelQuestions && failures < 2; i++)
        {
            try
            {
                var high = coreDevice.GetHighDigitalChannelsAsync().GetAwaiter().GetResult();
                answered?.Invoke(null);
                var now = outputs.Select(pin => pin.Index).Where(high.Contains).ToHashSet();
                if (last is not null && last.SetEquals(now)) { return now; }
                last = now;
            }
            catch (Exception ex) when (!IsConnectionFatal(coreDevice, ex))
            {
                last = null;
                failures++;
                answered?.Invoke(ex);
                AppLogger.Warning(ex, $"Could not read the levels of the outputs of {DisplayIdentifier}.");
            }
        }

        AppLogger.Warning($"The levels of the outputs of {DisplayIdentifier} are unknown: no two answers in a row agreed.");
        return null;
    }

    /// <inheritdoc />
    // Downstream-only: no upstream counterpart.
    public virtual Task<bool?> AskForLevelAsync(DigitalChannel pin) => Task.Run<bool?>(() =>
    {
        if (IsStreaming || IsLoggingToSdCard || CoreDevice is not { IsConnected: true } coreDevice) { return null; }
        try
        {
            var answers = new List<Exception?>();
            var high = AskForHighPins(coreDevice, [pin], answers.Add);
            // One answer with levels shows that the board knows the question.
            var isRefused = answers.Count > 0 && answers.TrueForAll(a => a is not null && IsUnknownCommand(a));
            // A board that does not know the question is there, and it took the commands before the question in their order.
            return high?.Contains(pin.Index) ?? (isRefused ? pin.IsDigitalOn : null);
        }
        catch (Exception ex)
        {
            AppLogger.Warning($"Device {DisplayIdentifier} could not say the level of {PrivateDetails.InMessage(pin.Name)}: {ex.Message}");
            return null;
        }
    });

    /// <summary>The board said that it does not know the command, and nothing else. Any other text proves nothing.</summary>
    private static bool IsUnknownCommand(Exception ex) =>
        ex is Daqifi.Core.Device.DeviceCommandFailedException { RawDeviceResponse: var lines }
        && string.Join('\n', lines).Trim() is var text && UnknownCommand().IsMatch(text);

    [System.Text.RegularExpressions.GeneratedRegex("""^(\*\*ERROR: *)?-113 *, *"[^"\n]*"$""", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex UnknownCommand();

    private const int MostLevelQuestions = 4;

    /// <summary>
    /// Whether a failure raised while adopting the channel set means the connection itself is gone,
    /// rather than the device merely declining the command.
    /// </summary>
    /// <remarks>
    /// The distinction decides whether <see cref="Connect"/> can still return <c>true</c>. Adoption
    /// is best-effort — a device that refuses is survivable, because the user can still pick
    /// channels by hand — but a dropped transport is not: swallowing it would let
    /// <see cref="Connect"/> report success and <c>ConnectionManager</c> add a device that is
    /// already gone, skipping <see cref="LogConnectFailure"/> and <see cref="CleanupConnection"/>.
    /// Used as an exception filter so a fatal failure propagates to the connect template's own
    /// catch with its stack intact, instead of being rethrown from a nested frame.
    /// <para>
    /// Delegating to Core turned calls that used to no-op while disconnected into calls that throw
    /// (<see cref="DeviceNotConnectedException"/>, daqifi-core#395), so every such site has to
    /// decide explicitly what a disconnect means for it.
    /// </para>
    /// </remarks>
    /// <param name="coreDevice">The device the command was issued against.</param>
    /// <param name="ex">The failure raised by that command.</param>
    internal static bool IsConnectionFatal(CoreStreamingDevice coreDevice, Exception ex) =>
        !coreDevice.IsConnected
        || IsTransportDisconnectedError(ex);

    /// <summary>
    /// Logs a failure of the shared <see cref="Connect"/> template. Default logs an error;
    /// transports override to add context or downgrade user/environmental conditions
    /// (e.g., a COM port that disappeared) to warnings.
    /// </summary>
    /// <param name="ex">The exception that failed the connection attempt.</param>
    protected virtual void LogConnectFailure(Exception ex)
    {
        AppLogger.Error(ex, $"Problem connecting to DAQiFi device {DisplayIdentifier}");
    }

    // WPF divergence: the SCPI-init connect failure is classified by the typed
    // Daqifi.Core.Device.ScpiInitializationErrorException — see the `case ScpiInitializationErrorException`
    // arms in SerialStreamingDevice / DaqifiStreamingDevice — rather than by upstream's
    // `case InvalidOperationException when <message-match>`. Core's typed
    // exception derives from Exception, not InvalidOperationException, so the upstream type-pattern
    // would not match it; matching the type is both correct here and Core's intended classification
    // hook. Keep the typed match across Core bumps unless Core changes the exception's type. (Upstream
    // carries the same InvalidOperationException match: daqifi/daqifi-desktop#775.)

    /// <summary>
    /// True when <paramref name="ex"/> is Core's transport reporting that the connection dropped
    /// mid-initialization. Core's <see cref="TransportNotConnectedException"/> — the device unplugged,
    /// powered off, WiFi/AP dropped, or a DTR-triggered MCU reset closed the link while Core was still
    /// bringing the session up. Environmental, not an app bug, so the connect path downgrades it to a
    /// warning. Matched by TYPE, not message: Core throws this same exception with several wordings
    /// ("… is not connected.", "… is no longer connected.") from the serial/TCP transports AND from
    /// DaqifiDevice.ExecuteTextCommandAsync during the SCPI-init exchange, so a substring match would
    /// miss the common silent-drop-mid-init case (the exact #588/#740 scenario). Shared by both transports.
    /// A link that is already down when the initialization starts gives Core's
    /// <see cref="DeviceNotConnectedException"/> instead (#1648).
    /// </summary>
    internal static bool IsTransportDisconnectedError(Exception ex) =>
        ex is TransportNotConnectedException or DeviceNotConnectedException;

    /// <summary>
    /// Tears down the Core device created by <see cref="Connect"/>: unsubscribes Core
    /// events, disconnects, and disposes. Safe to call when no Core device is set.
    /// Transports override to also tear down transport-specific state and must call the
    /// base implementation.
    /// </summary>
    protected virtual void CleanupConnection()
    {
        // A stream does not outlive the Core device it runs on (#696).
        ReleaseKeepAwake();
        DebugFrameLog.Flush();
        ResetSilentReconnect();
        _connectionEnd.Cancel();

        var coreDevice = CoreDevice;
        if (coreDevice == null)
        {
            return;
        }

        UnsubscribeCoreDeviceEvents(coreDevice);

        ReleaseConnectionPart(() =>
        {
            try
            {
                coreDevice.Disconnect();
            }
            catch (Exception ex)
            {
                AppLogger.Warning(ex, "Error disconnecting Core device during cleanup");
            }

            try
            {
                coreDevice.Dispose();
            }
            catch (Exception ex)
            {
                AppLogger.Warning(ex, "Error disposing Core device during cleanup");
            }
        });

        CoreDevice = null;

        // Release the ErrorOccurred/SendFailed bridge to the Core device just disposed. Without
        // this, a wrapper whose subscriber is still attached keeps the disposed Core device — and
        // through it the transport — reachable for as long as the wrapper is.
        RebindDiagnostics();

        // CoreDevice is now null, so IsConnected reads false. The explicit-disconnect path
        // unsubscribes StatusChanged before cleanup, so notify here to cover teardown (issue #3).
        RaiseIsConnectedChanged();
    }

    /// <summary>
    /// Set when Core reports the connection lost, and cleared by the next <see cref="Connect"/>
    /// (#890).
    /// </summary>
    private volatile bool _connectionLost;

    /// <summary>
    /// Makes <see cref="Disconnect"/> release the connection on the pool, also on a live link. The
    /// caller limits its wait for <see cref="PendingRelease"/>. A quit does this: Core waits up to
    /// 10 s for an operation in progress, and a serial port on Windows closes with no limit.
    /// </summary>
    internal bool ReleaseInBackground { get; set; }

    /// <summary>Ends when the connection is released. Complete when no release runs on the pool.</summary>
    internal Task PendingRelease => _releaseQueue;

    /// <summary>The release steps that run off the calling thread, in order.</summary>
    private Task _releaseQueue = Task.CompletedTask;

    /// <summary>
    /// The release still running on the pool for each endpoint, across wrappers: a reconnect
    /// builds a new wrapper for the same port, and it must wait for the old one's release too.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> PendingReleases =
        new(StringComparer.Ordinal);

    /// <summary>
    /// What identifies the link this wrapper opens, so wrappers of the same port share one
    /// pending release (#890). <c>null</c> when it has no identity beyond this wrapper.
    /// </summary>
    protected virtual string? ReleaseEndpoint => null;

    /// <summary>The release that a connect of this wrapper must wait for.</summary>
    private Task PendingReleaseOfThisEndpoint() =>
        ReleaseEndpoint is { } endpoint && PendingReleases.TryGetValue(endpoint, out var shared)
            ? Task.WhenAll(_releaseQueue, shared)
            : _releaseQueue;

    /// <summary>
    /// How long <see cref="Connect"/> waits for a release still running on the pool. Longer than
    /// Core's own teardown waits, which are what such a release can be stuck in.
    /// </summary>
    private static readonly TimeSpan ReleaseWaitBeforeConnect = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Runs one step of releasing the Core device and its transport. Subclasses release their
    /// transport through this too, so it is closed after the Core device in every case.
    /// </summary>
    /// <remarks>
    /// After Core reports the connection lost, the steps run in order on the pool, not on the
    /// calling thread (#890). Core's <c>Disconnect</c> waits for the operation lock and joins its
    /// writer, and a dead link can hold either for seconds: a cancelled download's worker keeps
    /// the lock until its parked read returns, and a write queued just after a download (Core
    /// restores the LAN interface then) waits out its timeout. The drop teardown runs on the UI
    /// thread, so a USB unplug during or just after an SD import froze the app for about 2 s
    /// (18.5 s before the import cancelled its download). The link is gone, so nothing waits on
    /// this release except a new connect of the same endpoint, which waits for it (see
    /// <see cref="Connect"/>). A cleanup the app starts on a live link releases on the calling
    /// thread, except with <see cref="ReleaseInBackground"/>.
    /// </remarks>
    /// <param name="release">The step. It must catch its own exceptions.</param>
    protected void ReleaseConnectionPart(Action release)
    {
        if (!_connectionLost && !ReleaseInBackground)
        {
            release();
            return;
        }

        var tail = _releaseQueue.ContinueWith(
            _ => release(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        _releaseQueue = tail;

        if (ReleaseEndpoint is { } endpoint)
        {
            PendingReleases[endpoint] = tail;
            _ = tail.ContinueWith(
                _ => PendingReleases.TryRemove(new KeyValuePair<string, Task>(endpoint, tail)),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Subscribes this wrapper to the Core device events <see cref="Connect"/> relies on. The
    /// per-channel samples are subscribed separately, by <see cref="SubscribeToCoreSamples"/>,
    /// because the channel list is rebuilt on every status message.
    /// </summary>
    /// <param name="coreDevice">The Core device this wrapper now drives.</param>
    protected void SubscribeCoreDeviceEvents(CoreStreamingDevice coreDevice)
    {
        ArgumentNullException.ThrowIfNull(coreDevice);

        coreDevice.ChannelsPopulated += OnCoreChannelsPopulated;
        coreDevice.MessageReceived += OnCoreMessageReceived;
        coreDevice.StateChanged += OnCoreStatusChanged;
        coreDevice.Reconnected += OnCoreReconnected;
        coreDevice.GapDetected += OnCoreGapDetected;
        coreDevice.StreamFrameDiscarded += OnCoreStreamFrameDiscarded;
        coreDevice.StreamFrameDecoded += OnCoreStreamFrameDecoded;
    }

    private void UnsubscribeCoreDeviceEvents(CoreStreamingDevice coreDevice)
    {
        coreDevice.ChannelsPopulated -= OnCoreChannelsPopulated;
        coreDevice.MessageReceived -= OnCoreMessageReceived;
        coreDevice.StateChanged -= OnCoreStatusChanged;
        coreDevice.Reconnected -= OnCoreReconnected;
        coreDevice.GapDetected -= OnCoreGapDetected;
        coreDevice.StreamFrameDiscarded -= OnCoreStreamFrameDiscarded;
        coreDevice.StreamFrameDecoded -= OnCoreStreamFrameDecoded;
        UnsubscribeFromCoreSamples();
    }

    /// <summary>
    /// Records the frame that follows a gap Core found in the stream, so that
    /// <see cref="PublishToChannel"/> marks each sample of that frame with
    /// <see cref="DataSample.FollowsGap"/> (issue #629).
    /// </summary>
    /// <remarks>
    /// Core finds a gap once per frame, from the device-clock interval to the frame before it: a gap
    /// is an interval more than two times the running average. Core raises the event on its consumer
    /// thread, inside the decode of the frame and before it raises that frame's samples, so the
    /// samples that follow on the same thread find the timestamp already set. The live plot used to
    /// run its own copy of the same detector, once per sample of each channel.
    /// </remarks>
    private void OnCoreGapDetected(object? sender, TimestampGapEventArgs e)
    {
        // First: a subscriber to the notice below that throws must not cost the plot its line break.
        _gapFrameTimestamp = e.Timestamp;
        if (_hasSeenStreamFrameCounter && e.DeviceTimestamp == _digitalOnlyFrameCounter)
        {
            _gapMarkCarried = true;
        }

        // Counted and logged for a log to the SD card too, but with no notice: that data is on the card,
        // and frames that still reach the app say nothing about it (#1640).
        if (_losses.ReportGap(Name, e) && Mode == DeviceMode.StreamToApp)
        {
            StreamGapDetected?.Invoke(
                this, Notifications.ForDevice(DeviceSerialNo, StreamLossReport.DescribeGap(ShortLabel, e)));
        }
    }

    /// <summary>
    /// Raised, on Core's consumer thread, for the FIRST gap Core finds in a streaming session of a
    /// device (issue #595), with the notice to show: its text
    /// (<see cref="StreamLossReport.DescribeGap"/>) and the device's serial. Once per device per
    /// session, however many gaps follow. Not while the device logs to its SD card.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Static for the reason <see cref="AbstractChannel.ScaleResultsRejected"/> is: both shells'
    /// notification lists need it, and neither subscribes to each device. A subscriber must marshal
    /// to the UI thread, because a notification list is an <c>ObservableCollection</c>.
    /// </para>
    /// <para>
    /// This event is the "once" rule, so a subscriber adds every notice it gets. Two raises are two
    /// devices, or two sessions, even when their text is the same: two boards with one friendly name
    /// and a shared outage, say. A list that compared texts showed one of them (review of PR #663).
    /// </para>
    /// </remarks>
    public static event Action<AbstractStreamingDevice, Notifications>? StreamGapDetected;

    /// <summary>
    /// How many gaps Core found in this device's stream since streaming last started. Each one is a
    /// time the device sent no frames, so its samples are missing from the live graph and from the
    /// logged session. Read by HeadlessBench and the tests.
    /// </summary>
    public long StreamGapCount => _losses.GapCount;

    /// <summary>
    /// The sum of the gaps' lengths (Core's device-clock interval across each gap) since streaming
    /// last started: about how long this session has no samples for.
    /// </summary>
    public TimeSpan StreamGapTime => _losses.GapTime;

    /// <summary>The gaps since this object was made. A new stream does not reset them (<see cref="Logger.RecordingGaps"/>).</summary>
    internal (long Gaps, TimeSpan Time) TotalGaps => _losses.Total;

    /// <summary>
    /// Ends the gap mark of the frame before, when Core holds back a frame (second review of PR
    /// #651).
    /// </summary>
    /// <remarks>
    /// For the firmware's short warm-up frame (issue #351), Core raises this event in place of the
    /// raw frame. So <see cref="OnStreamMessageReceived"/> does not run for that frame, and this
    /// event is where the frame starts. Core raises it before that frame's own GapDetected. Core
    /// 2.1.0 publishes no sample of a warm-up frame, its digital samples included
    /// (daqifi-core#1093), so the frame is no digital-only time point (issue #817). A frame from
    /// the previous session is held back without a decode; it also starts a new frame, so every
    /// reason clears the mark.
    /// </remarks>
    private void OnCoreStreamFrameDiscarded(object? sender, StreamFrameDiscardedEventArgs e)
    {
        _gapFrameTimestamp = null;
        _digitalOnlyFrameCounter = null;
    }

    /// <summary>
    /// Handles non-status messages received from Core's DaqifiDevice and routes them
    /// to the protocol handler for streaming data processing.
    /// Status messages are handled via <see cref="OnCoreChannelsPopulated"/>.
    /// </summary>
    private void OnCoreMessageReceived(object? sender, MessageReceivedEventArgs e)
    {
        OnInboundMessageReceived(this, e);
    }

    /// <summary>
    /// Bridges Core's device <c>StateChanged</c> into an <see cref="IsConnected"/> change
    /// notification. Core maps its transport's status (connect, disconnect, and a transport-detected
    /// drop such as a silent WiFi/TCP link death) onto its <c>State</c>; <see cref="IsConnected"/>
    /// is a computed property that raises no change on its own, so without this bridge an
    /// IsConnected-derived binding or command would read stale until an unrelated signal (issue #3).
    /// Marshals through <see cref="RaiseIsConnectedChanged"/> because Core raises this from its
    /// transport thread.
    /// <para>
    /// It also clears <see cref="IsStreaming"/> when the connection is lost. Core sets
    /// <c>DeviceState.Lost</c> from its transport's status for an UNEXPECTED drop only — an
    /// intentional <c>Disconnect()</c> is suppressed on Core's side — so this is the authoritative
    /// signal that a stream has died underneath us. Without it the flag stays true forever and the
    /// app goes on claiming to stream from a dead socket (#99): the sample counter freezes while
    /// the UI still reads "Streaming N channel(s)", which is worse than an error because nothing
    /// tells the user to reconnect.
    /// </para>
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Which states count as a drop.</b> Upstream also treats <c>Disconnected</c> as one.
    /// This port deliberately does not. In Core 2.0 a drop reads <c>Lost</c>, and
    /// <c>Disconnected</c> follows <c>Disconnecting</c>, which only a caller-issued
    /// <c>Disconnect()</c> starts — a teardown the app asked for. (Up to Core 1.10.0 the method
    /// took the separate <c>ConnectionStatus</c>, with the same rule.) Every app-initiated teardown path here detaches this handler
    /// (<see cref="Disconnect"/> and <see cref="CleanupConnection"/> both call
    /// <c>UnsubscribeCoreDeviceEvents</c> before touching the Core device), so acting on
    /// <c>Disconnected</c> could only ever re-enter teardown on a device that is already being torn
    /// down. <c>Failed</c> IS included: Core reports it when automatic reconnect exhausts its
    /// attempts, and a WiFi device gets one silent attempt after a drop while it is quiet
    /// (issue #843). The states of that attempt are filtered first, by
    /// <see cref="IsPartOfSilentReconnect"/>, so a reconnect that works never reaches the user.
    /// </para>
    /// </remarks>
    protected virtual void OnCoreStatusChanged(object? sender, DeviceStateChangedEventArgs e)
    {
        if (_isRebooting)
        {
            // Core starts its reconnect after this returns.
            if (e.CurrentState == DeviceState.Lost && sender is CoreStreamingDevice rebooting)
            {
                rebooting.ReconnectOptions.Enabled = false;
                _wasLostInReboot = true;
            }

            return;
        }

        if (IsPartOfSilentReconnect(sender as CoreStreamingDevice, e.CurrentState))
        {
            return;
        }

        if (e.CurrentState is not (DeviceState.Lost or DeviceState.Failed))
        {
            RaiseIsConnectedChanged();
            return;
        }

        ReportConnectionLost(e.CurrentState == DeviceState.Lost ? "connection lost" : "connection failed");
    }

    /// <summary>Marks the connection as gone and tells the app why.</summary>
    private void ReportConnectionLost(string reason)
    {
        // Before ConnectionLost below: the teardown that event starts releases off the UI thread
        // (#890, see ReleaseConnectionPart).
        _connectionLost = true;

        OnConnectionLost();

        RaiseIsConnectedChanged();

        AppLogger.Instance.Warning($"DAQiFi device {DisplayIdentifier} disconnected unexpectedly ({reason}).");

        // Raised last, and OUTSIDE the UI-thread marshal, on purpose. The subscriber that matters
        // (ConnectionManager) disposes this device's Core device and its transport, and it does its
        // own marshalling; running that teardown inline on Core's transport thread is what the
        // handler is written for. Raising it after the notifications above also means a subscriber
        // that reads IsConnected/IsStreaming during teardown sees the settled values.
        ConnectionLost?.Invoke(this, new ConnectionLostEventArgs(reason));
    }

    /// <summary>
    /// Raised when Core reports that this device's transport dropped underneath it, rather than
    /// through an app-initiated <see cref="Disconnect"/>. See <see cref="OnCoreStatusChanged"/>
    /// for which Core statuses count.
    /// </summary>
    /// <inheritdoc cref="IStreamingDevice.ConnectionLost" />
    public event EventHandler<ConnectionLostEventArgs>? ConnectionLost;

    /// <summary>
    /// Marks the device as no longer streaming after the transport dropped underneath it.
    /// </summary>
    /// <remarks>
    /// Deliberately does NOT call <see cref="StopStreaming"/>. That sends a stop command down the
    /// very transport that has just died, and on a wedged socket the write can block — this runs on
    /// Core's transport thread, so blocking here stalls Core. The flag and its notification are all
    /// that is needed; the transport is already gone, and teardown belongs to whoever owns the
    /// device lifetime.
    /// <para>
    /// At Core 2.0 a real drop would not reach the wire anyway: Core leaves Connected before it
    /// reports <see cref="DeviceState.Lost"/>, so its <c>StopStreaming</c> refuses the write. The
    /// app does not rely on that order. <c>ConnectionLostSendsNoStopTests</c> replays the report
    /// while Core still reads connected, and fails if this method writes a stop command (#690).
    /// </para>
    /// </remarks>
    private void OnConnectionLost()
    {
        // The stream is over, so the computer can sleep again (#696). This runs on Core's
        // transport thread; KeepAwake only queues the release, so it never blocks Core.
        ReleaseKeepAwake();

        if (!IsStreaming) { return; }

        IsStreaming = false;
        DebugFrameLog.Flush();

        AppLogger.Instance.Warning(
            $"Connection to {Name} was lost while streaming. The device stopped sending data " +
            "and the stream has been marked inactive.");

        // Same marshalling rationale as RaiseIsConnectedChanged: raised from Core's transport
        // thread, and consumed by bindings.
        RaisePropertyChangedOnUiThread(nameof(IsStreaming));
        RaisePropertyChangedOnUiThread(nameof(RunningStreamingFrequency));
    }

    /// <summary>
    /// Raises the <see cref="IsConnected"/> change notification on the UI thread.
    /// </summary>
    /// <remarks>
    /// Every producer of this notification can run off the UI thread: Core raises
    /// <c>StatusChanged</c> from its transport thread (including a transport-detected silent drop),
    /// and <see cref="Connect"/> / <see cref="CleanupConnection"/> run on whatever thread drives
    /// connect and teardown. The notification does not stop at a bool — <c>DeviceTileViewModel</c>
    /// re-raises <c>TileBorderBrush</c> off it, which is a <c>Brush</c>, so an unmarshalled raise
    /// pushes UI-valued state to bindings from a worker thread.
    /// <para>
    /// <see cref="UiThread.RunOrPost"/> does not wait, so a Core callback is never held while the UI
    /// thread catches up, and it cannot deadlock if the UI thread waits on Core. It also does not
    /// throw at shutdown, when a close of the app disconnects its devices: an exception there would go
    /// into Core's callback or stop the teardown.
    /// </para>
    /// </remarks>
    private void RaiseIsConnectedChanged() => RaisePropertyChangedOnUiThread(nameof(IsConnected));

    /// <summary>
    /// Raises a property-change notification on the UI thread. See <see cref="RaiseIsConnectedChanged"/>
    /// for the reason, which applies to every property raised from a Core transport callback.
    /// </summary>
    private void RaisePropertyChangedOnUiThread(string propertyName) =>
        UiThread.RunOrPost(() => OnPropertyChanged(propertyName));
    #endregion

    #region Message Handlers
    /// <summary>
    /// Initializes the protocol handler for automatic message routing.
    /// Uses Core's ProtobufProtocolHandler to route streaming protobuf messages while Core
    /// itself owns status parsing and channel population.
    /// </summary>
    /// <remarks>
    /// Protected so a test double can wire the real handler without a transport. Upstream's
    /// public <c>InitializeDeviceState</c> only forwarded here and was folded in (issue #448).
    /// </remarks>
    protected void InitializeProtocolHandler()
    {
        _protocolHandler = new ProtobufProtocolHandler(
            statusMessageHandler: OnStatusMessageReceived,
            streamMessageHandler: OnStreamMessageReceived);

        AppLogger.Information("Protocol handler initialized with automatic message routing");
    }

    /// <summary>
    /// Routes incoming messages through the protocol handler.
    /// This method is called by the message consumer for each received message.
    /// </summary>
    private void OnInboundMessageReceived(object sender, MessageReceivedEventArgs e)
    {
        // Core 2.0 types the message as DaqifiOutMessage and its handler routes it synchronously:
        // status, stream or error by shape, and nothing for an unknown shape.
        _protocolHandler?.Handle(e.Message);
    }

    /// <summary>
    /// Handles status/info messages received from the device (e.g. the <c>SYSTem:SYSInfoPB?</c>
    /// response Core sends during <c>InitializeAsync</c>). Called automatically by
    /// ProtobufProtocolHandler when a status-shaped message is detected.
    /// </summary>
    /// <remarks>
    /// The name is Core's <see cref="DeviceMetadata.FriendlyName"/>, which Core updates from the
    /// message before it raises it. Core 2.1.0 takes an empty name in a full status reply as "no
    /// name" and keeps the last name for messages that do not report it, such as stream frames
    /// (daqifi-core#1108). So a name the user cleared, or one left over from another device on a
    /// reused <c>SerialStreamingDevice</c>, is cleared here. Up to Core 2.0 the app read the
    /// message's <c>friendly_device_name</c> field itself, because Core kept the old name.
    /// </remarks>
    private void OnStatusMessageReceived(DaqifiOutMessage message)
    {
        FriendlyName = CoreDevice?.Metadata.FriendlyName ?? string.Empty;
    }

    /// <summary>
    /// Handles a raw stream frame that Core re-raised after its own frame guards passed it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The frame is not decoded here. Core decodes every frame once and publishes the result per
    /// channel, and <see cref="PublishCoreSample"/> takes each sample from there (issue #440). Until
    /// #440 this method ran a second copy of Core's pipeline on the same frame: a timestamp
    /// processor, a leftover-frame gate, a first-frame hold, and the analog and digital unpacking.
    /// That copy cost a LINQ sort per frame, and its gate used a 2.5 s window where Core's uses
    /// 2.5 sample periods, so it discarded the first 5 genuine frames of a quick restart.
    /// </para>
    /// <para>
    /// What stays is what needs the raw frame: the start of the per-frame bookkeeping, the counter
    /// wrap, and the raw analog values of the debug-mode capture. Core raises the raw frame before
    /// it decodes the frame, and <see cref="DaqifiStreamingDevice.StreamFrameDecoded"/> once the
    /// frame's samples are published (daqifi-core#1107), so the frame's device message and debug
    /// capture are sent from <see cref="OnCoreStreamFrameDecoded"/>.
    /// </para>
    /// </remarks>
    private void OnStreamMessageReceived(DaqifiOutMessage message)
    {
        // A new frame starts, so the gap mark of the frame before it stops here (review of PR
        // #651). Core raises this raw frame before it decodes the frame, so before GapDetected for
        // it. The timestamp alone cannot do this: a repeated device counter gives the next frame
        // the same timestamp as the gap frame. For a frame that Core holds back,
        // OnCoreStreamFrameDiscarded does this.
        _gapFrameTimestamp = null;
        _digitalOnlyFrameCounter = IsDigitalOnlyTimePoint(message) ? message.MsgTimeStamp : null;

        if (!IsStreaming || Mode != DeviceMode.StreamToApp)
        {
            return;
        }

        Interlocked.Increment(ref _receivedStreamFrameCount);
        Interlocked.Exchange(ref _ownFrameSeenAt, StreamTicks());
        var rollover = _hasSeenStreamFrameCounter && message.MsgTimeStamp < _lastStreamFrameCounter;
        _lastStreamFrameCounter = message.MsgTimeStamp;
        _hasSeenStreamFrameCounter = true;
        _lastRawStreamFrame = (message, rollover);
    }

    /// <summary>
    /// Whether a raw frame is a digital-only time point in a session with analog channels
    /// (issue #817): it carries digital data and no analog values, and an analog channel is
    /// enabled. Its digital samples are not published.
    /// </summary>
    /// <remarks>
    /// A session with no enabled analog channel is a digital-only session, and every frame is a
    /// time point. The channel list is read only for a frame with no analog values, so a
    /// frame with analog values costs nothing more.
    /// </remarks>
    /// <param name="message">The frame that just arrived.</param>
    private bool IsDigitalOnlyTimePoint(DaqifiOutMessage message)
    {
        if (message.DigitalData.Length == 0
            || message.AnalogInData.Count > 0
            || message.AnalogInDataFloat.Count > 0)
        {
            return false;
        }

        lock (_coreSampleSubscriptions)
        {
            return _coreSampleSubscriptions.Any(
                subscription => subscription.Channel.IsEnabled && subscription.Channel.Type == ChannelType.Analog);
        }
    }

    /// <summary>
    /// Sends a frame's debug capture and its <see cref="DeviceMessage"/>, once Core has published
    /// every sample of the frame. Both carry the frame's decoded timestamp.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Core raises this on its consumer thread, after the last <c>SampleReceived</c> of the frame
    /// and with no lock held (daqifi-core#1107), so the Log Summary, which refreshes on the device
    /// message, finds every channel's sample of the frame already published. Up to Core 2.0 the
    /// app predicted how many samples Core would decode from each frame, with a copy of Core's
    /// decode rule, and completed the frame at its last sample, at the next frame, or at a stop.
    /// </para>
    /// <para>
    /// The device status codes are Core's <see cref="DeviceMetadata.Health"/>, from the last
    /// status reply: a stream frame does not carry them. The frame fields the app read before were
    /// always 0, because the firmware builds a stream frame from four fields only.
    /// </para>
    /// </remarks>
    private void OnCoreStreamFrameDecoded(object? sender, StreamFrameDecodedEventArgs e)
    {
        if (!IsStreaming || Mode != DeviceMode.StreamToApp)
        {
            return;
        }

        var raw = _lastRawStreamFrame;
        if (raw?.Message.MsgTimeStamp != e.DeviceTimestamp)
        {
            raw = null;
        }

        NoteLevels(raw?.Message, e.Timestamp);

        if (raw is { } frame && (frame.Message.AnalogInData.Count > 0 || frame.Message.AnalogInDataFloat.Count > 0))
        {
            SendDebugData(frame.Message, e.Timestamp);
        }

        try
        {
            var losses = _losses.TakeUnreported();
            DispatchDeviceMessage(new DeviceMessage
            {
                DeviceName = Name,
                DeviceLabel = ShortLabel,
                // The device's own serial, not the frame's DeviceSn: streaming frames leave it out
                // (it decodes to 0), and the channel samples carry this one, so the two agree on
                // which device they came from (#955).
                DeviceSerialNo = DeviceSerialNo,
                DeviceVersion = DeviceVersion,
                TimestampTicks = e.Timestamp.Ticks,
                AppTicks = DateTime.Now.Ticks,
                DeviceStatus = (int)e.Health.DeviceStatus,
                BatteryStatus = e.Health.BatteryPercent ?? 0,
                PowerStatus = (int)e.Health.PowerStatus,
                TempStatus = e.Health.BoardTemperatureCelsius ?? 0,
                Rollover = raw?.Rollover ?? false,
                StreamGaps = losses.Gaps,
                StreamGapTicks = losses.GapTicks,
                RefusedReadings = losses.RefusedReadings,
            });
        }
        catch (Exception ex)
        {
            // Core catches and traces a subscriber's exception, but only in its own trace. This
            // reports it, throttled, in the app's log.
            ReportStreamProcessingFailure(
                ref _deviceMessageFailureCount, ex, "Error dispatching a stream frame's device message");
        }
    }

    /// <summary>Keeps the levels of a frame, and how much longer than the quickest frame it was on its way.</summary>
    // Downstream-only: no upstream counterpart.
    private void NoteLevels(DaqifiOutMessage? frame, DateTime onBoard)
    {
        var now = StreamTicks();
        var way = now - onBoard.Ticks / TimeSpan.TicksPerMillisecond;
        var shortest = Interlocked.Read(ref _shortestWay);
        // The clock of the board can go slower than this one. In a stream of days each frame would look late, so the shortest
        // way gets longer by 1 ms in each second: more than any clock is off, and nothing in a pause of the WiFi.
        if (shortest != long.MaxValue) { shortest += (now - Interlocked.Read(ref _shortestWayAt)) / 1000; }
        // A time that goes back is a new count, after a pause in which the counter of the board wrapped.
        if (way <= shortest || onBoard < _lastOnBoard)
        {
            shortest = way;
            Interlocked.Exchange(ref _shortestWay, way);
            Interlocked.Exchange(ref _shortestWayAt, now);
        }

        _lastOnBoard = onBoard;

        if (frame?.DigitalData is not { Length: > 0 } levels) { return; }
        uint high = 0;
        for (var i = 0; i < Math.Min(levels.Length, sizeof(uint)); i++) { high |= (uint)levels[i] << (8 * i); }
        var late = Math.Min(way - shortest, ushort.MaxValue);
        var before = Interlocked.Read(ref _streamedLevels);
        var changed = (uint)before ^ high;
        for (var pin = 0; pin < _levelSince.Length; pin++)
        {
            if ((changed >> pin & 1) != 0 || _levelSince[pin] == 0) { Interlocked.Exchange(ref _levelSince[pin], onBoard.Ticks); }
        }

        var frames = (before >>> 48) % ushort.MaxValue + 1;
        Interlocked.Exchange(ref _streamedLevels, frames << 48 | late << 32 | high);
    }

    /// <summary>
    /// Forwards a parsed streaming frame's device message to the logging pipeline.
    /// Virtual so tests can intercept the dispatch without the application service provider.
    /// </summary>
    /// <param name="deviceMessage">The device message built from the streaming frame.</param>
    protected virtual void DispatchDeviceMessage(DeviceMessage deviceMessage)
    {
        Logger.LoggingManager.Instance.HandleDeviceMessage(this, deviceMessage);
    }

    /// <summary>
    /// Subscribes to the decoded samples of every Core channel that <paramref name="channels"/>
    /// wraps, after dropping the subscriptions to the previous set.
    /// </summary>
    /// <remarks>
    /// Called each time the channel list is synchronized from Core. Core replaces its channel
    /// objects on every status message, and an app channel can be handed a new Core channel
    /// (<c>ReplaceCoreChannel</c>), so the subscriptions follow the list rather than the wrappers.
    /// </remarks>
    /// <param name="channels">The app channels, as just synchronized from Core.</param>
    private void SubscribeToCoreSamples(IEnumerable<IChannel> channels)
    {
        lock (_coreSampleSubscriptions)
        {
            UnsubscribeFromCoreSamples();

            foreach (var channel in channels)
            {
                Daqifi.Core.Channel.IChannel? coreChannel = channel switch
                {
                    AnalogChannel analog => analog.CoreChannel,
                    DigitalChannel digital => digital.CoreChannel,
                    _ => null
                };

                if (coreChannel == null)
                {
                    continue;
                }

                EventHandler<Daqifi.Core.Channel.SampleReceivedEventArgs> handler =
                    (_, e) => PublishCoreSample(channel, e.Sample);
                coreChannel.SampleReceived += handler;
                _coreSampleSubscriptions.Add((coreChannel, handler));
            }
        }
    }

    /// <summary>Drops every subscription <see cref="SubscribeToCoreSamples"/> made.</summary>
    private void UnsubscribeFromCoreSamples()
    {
        lock (_coreSampleSubscriptions)
        {
            foreach (var (coreChannel, handler) in _coreSampleSubscriptions)
            {
                coreChannel.SampleReceived -= handler;
            }

            _coreSampleSubscriptions.Clear();
        }
    }

    /// <summary>
    /// Publishes one sample that Core decoded onto <paramref name="channel"/>'s Core channel as the
    /// app channel's <see cref="IChannel.ActiveSample"/>, which is what feeds the tiles, the plot,
    /// the summary and the session writer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Runs on Core's consumer thread, inside Core's decode of the frame. Nothing may escape from
    /// here: an exception would stop Core's decode of the rest of the frame, and the other channels
    /// would lose their samples. So a failure is caught and reported, throttled, as before.
    /// </para>
    /// <para>
    /// The app adds three things to Core's sample. It refuses a non-finite analog reading
    /// (issue #295), because Core passes NaN and infinity through. It publishes a digital sample
    /// only on an input-direction channel, because an output channel shows the commanded state;
    /// Core 1.9.1 already skips output channels, and Core 1.10.0 stops doing so. And it wraps the
    /// value with the device and channel identity the loggers key on. It also publishes no digital
    /// sample of a time point that has no analog sample, in a session with analog channels
    /// (issue #817; see <see cref="IsDigitalOnlyTimePoint"/>).
    /// </para>
    /// </remarks>
    /// <param name="channel">The app channel that wraps the Core channel the sample came from.</param>
    /// <param name="coreSample">The sample Core decoded.</param>
    private void PublishCoreSample(IChannel channel, Daqifi.Core.Channel.IDataSample coreSample)
    {
        if (!IsStreaming || Mode != DeviceMode.StreamToApp)
        {
            return;
        }

        var isAnalog = channel.Type == ChannelType.Analog;
        try
        {
            PublishToChannel(channel, coreSample, isAnalog);
        }
        catch (Exception ex)
        {
            if (isAnalog)
            {
                ReportStreamProcessingFailure(
                    ref _analogProcessingFailureCount, ex, "[CHANNEL_MAPPING] Error processing analog channel data");
            }
            else
            {
                ReportStreamProcessingFailure(
                    ref _digitalProcessingFailureCount, ex, "Error processing digital channel data");
            }
        }
    }

    /// <summary>
    /// The body of <see cref="PublishCoreSample"/>: the app's rules, then the publish.
    /// </summary>
    private void PublishToChannel(IChannel channel, Daqifi.Core.Channel.IDataSample coreSample, bool isAnalog)
    {
        var value = coreSample.Value;

        if (isAnalog)
        {
            // A reading that is not a finite number is not a measurement, and it costs far
            // more than the one sample it arrived on. Up to Core 2.0 a single NaN made the
            // Summary flyout's Average read NaN for the rest of the session (issue #295); Core
            // 2.1.0 keeps it out of the mean (daqifi-core#1109), but it still publishes it. The
            // plot takes it as a series point and the exporter writes it out. Refusing it here,
            // at the one place a streamed analog value enters the app, is what stops it being
            // every consumer's problem to solve separately.
            //
            // IsFinite, not IsNaN: an infinity poisons a running sum exactly as thoroughly
            // and is no more a voltage. That is a different question from the one
            // SessionSampleWriter answers at the database door, where the constraint is
            // what SQLite can store — and SQLite stores infinities fine.
            //
            // Core passes a non-finite value through on both payloads. The float payload is a
            // protobuf float straight off the wire, checked by nobody; the integer payload is
            // scaled by Core, which sanitizes its calibration coefficients, so there this is
            // defence in depth against a Core regression.
            if (!double.IsFinite(value))
            {
                _losses.ReportRefusedReading(Name, channel, value);
                return;
            }
        }
        else if (channel.Direction != ChannelDirection.Input)
        {
            // Output-direction channels display the commanded state, not streamed data.
            return;
        }
        else if (coreSample.DeviceTimestamp == _digitalOnlyFrameCounter)
        {
            // A time point with no analog sample (issue #817). In a session with analog channels
            // it gave each digital channel one row more than each analog channel, and the CSV a
            // first row with empty analog cells. The SD import applies the same rule (#800).
            return;
        }

        if (_gapMarkCarried)
        {
            // The gap frame published nothing (issue #817), so its mark moves to this frame. The
            // other samples of this frame have the same timestamp and get the mark too.
            _gapFrameTimestamp = coreSample.Timestamp;
            _gapMarkCarried = false;
        }

        channel.ActiveSample = new DataSample(this, channel, coreSample.Timestamp, value)
        {
            FollowsGap = _gapFrameTimestamp == coreSample.Timestamp
        };
    }
    #endregion

    #region Streaming Methods
    public void SwitchMode(DeviceMode newMode)
    {
        if (newMode == DeviceMode.LogToDevice && ConnectionType != ConnectionType.Usb)
        {
            throw new SdCardRequiresUsbException("SD Card logging is only available when connected via USB");
        }

        if (Mode == newMode)
        {
            return;
        }

        // Stop any current activity
        if (IsStreaming)
        {
            StopStreaming();
        }
        if (IsLoggingToSdCard)
        {
            StopSdCardLogging();
        }

        Mode = newMode;

        // Setup new mode
        switch (Mode)
        {
            case DeviceMode.StreamToApp:
                PrepareLanInterface();
                break;
            case DeviceMode.LogToDevice:
                // Core's StartSdCardLoggingAsync handles the SD interface setup
                // (DisableNetworkLan, EnableStorageSd, SetStreamInterface).
                break;
            default:
                throw new ArgumentOutOfRangeException();
        }

        OnPropertyChanged(nameof(Mode));
    }

    public void StartSdCardLogging()
    {
        if (ConnectionType != ConnectionType.Usb)
        {
            throw new SdCardRequiresUsbException("SD Card logging is only available when connected via USB");
        }

        if (Mode != DeviceMode.LogToDevice)
        {
            throw new InvalidOperationException("Cannot start SD card logging while in StreamToApp mode");
        }

        StartCapture(DeviceMode.LogToDevice, StartCardLog);
    }

    private void StartCardLog()
    {
        try
        {
            var coreDevice = GetConnectedCoreDevice(CoreDeviceForSd);
            var connectionEnd = _connectionEnd.Token;

            // Before the deadline: the time to wake is not a wait for another operation.
            var wasInStandby = WakeBoard(coreDevice) is DeviceWakeResult.Woken or DeviceWakeResult.StillInStandby;

            // One deadline for both waits below, because both are for the same thing: the device
            // coming free.
            using var busyDeadline = new CancellationTokenSource(StreamRate.BusyLimit);

            // Channel switches Core parked behind another operation go out first, so the log starts
            // with the channels the user selected (review of PR #706). Core's start logs the
            // channels the device has enabled and sends no selection of its own; the analog set is
            // Core's, kept in step by its enable commands, which go out in order. Core 2.1.0 also
            // sets the digital port enable from its digital set (daqifi-core#1100).
            SettleParkedCommands(coreDevice, busyDeadline);

            Rate.PrepareStart(coreDevice, busyDeadline);
            TurnDeviceOn();

            // The board writes raw counts and does not know the scaling, so the record of the log
            // keeps the expressions that are on now (#1345). An expression that is refused is not
            // on, as in a recording to the app.
            var channels = DataChannels.ToList();
            var scales = channels
                .Where(channel => channel is { IsAnalog: true, AppliesScaling: true })
                .ToDictionary(channel => channel.Index, channel => channel.ScaleExpression);

            // The names and the colours are copied here too: Core waits for the board to confirm the
            // start, and the user can change them in that time (#1355, #1378).
            var namesAtStart = channels.ToDictionary<IChannel, IChannel, string>(channel => channel, channel => channel.Name, ReferenceEqualityComparer.Instance);
            var colorsAtStart = channels.ToDictionary<IChannel, IChannel, string?>(channel => channel, channel => channel.ChannelColorText, ReferenceEqualityComparer.Instance);

            var askedAt = SdLogClock.GetTimestamp();
            SdCardRecording recording;
            try
            {
                recording = StartLogInCore(coreDevice);
            }
            catch (SdCardLogStartRefusedException ex) when (wasInStandby && MayRetrySdCardLog && !connectionEnd.IsCancellationRequested && coreDevice.IsConnected)
            {
                // Right after standby, the board often cannot open its card and refuses the log: 10 of 24
                // starts on an Nq1, firmware 3.10.0. The next start worked for 9 of those 10 (#1641). The
                // refusal does not say why, so a missing or full card gets this second start too, and then
                // its refusal goes to the user. Only after a refusal: then the board records nothing.
                AppLogger.Warning(ex, $"DAQiFi device {DisplayIdentifier} refused the SD card log right after standby; starting it once more.");
                IsRetryingSdCardLog = true;
                askedAt = SdLogClock.GetTimestamp();
                recording = StartLogInCore(coreDevice);
            }

            // The log does not say which channels it holds (daqifi-nyquist-firmware#1377), so the
            // import reads them back from here by the file name the device gave the log (#777).
            // Core reports the set the log started with (daqifi-core#1100). Each channel of the set gets
            // the name that a recording to the app gives it, so two equal names stay apart (#670).
            var names = LoggingManager.RecordedNamesFor(channels.Where(channel =>
                    (channel.IsAnalog ? recording.AnalogChannelNumbers : recording.DigitalChannelNumbers).Contains(channel.Index)),
                    channel => namesAtStart[channel])
                .ToDictionary(entry => entry.Key.PhysicalName, entry => entry.Value);
            var colors = channels
                .Where(channel => names.ContainsKey(channel.PhysicalName) && !string.IsNullOrEmpty(colorsAtStart[channel]))
                .ToDictionary(channel => channel.PhysicalName, channel => colorsAtStart[channel]!);
            SdCardLogChannelStore.Default.Record(
                DeviceSerialNo,
                recording.FileName,
                new SdCardLogChannels(recording.AnalogChannelNumbers, recording.DigitalChannelNumbers, scales, names, colors));

            IsLoggingToSdCard = coreDevice.IsLoggingToSdCard;
            IsStreaming = true; // We're streaming to SD card
            _sdLogStart = (askedAt, SdLogClock.GetTimestamp());
            _stoppedSdLog = null;
            AppLogger.Information($"Enabled SD card logging for device {DeviceSerialNo}");
            OnPropertyChanged(nameof(IsLoggingToSdCard));
            OnPropertyChanged(nameof(IsStreaming));
            OnPropertyChanged(nameof(RunningStreamingFrequency));
        }
        catch (SdCardLogStartRefusedException ex) when (MayRetrySdCardLog)
        {
            if (SaysThatCardIsNotReadable()) { throw new SdCardNotReadableException(ex); }

            throw;
        }
        catch (Exception ex) when (ex is not DeviceBusyException and not SdCardLogStartRefusedException)
        {
            // A busy device is an ordinary condition, not a defect: the caller reports and logs
            // it as a Warning, so it does not reach Sentry (#547). So is a start the device
            // refused (no card, a full card): Core 2.1.0 reads the refusal from the device's
            // error queue and throws SdCardLogStartRefusedException (daqifi-core#1131), where
            // before the start looked like a success.
            AppLogger.Error(ex, $"Failed to enable SD card logging for device {DeviceSerialNo}");
            throw;
        }
        finally
        {
            IsRetryingSdCardLog = false;
        }
    }

    /// <summary>
    /// After a refused start of a log: whether the device's own log says that it could not read an SD card (#1653).
    /// The refusal itself gives no reason. Never throws: without an answer, the user gets the general text.
    /// </summary>
    /// <remarks>The read empties the log of the device, so its entries about the card go to the log of the app.</remarks>
    private bool SaysThatCardIsNotReadable()
    {
        if (CoreDeviceForSd is not { IsConnected: true } coreDevice) { return false; }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_connectionEnd.Token);
            limit.CancelAfter(BoardQuestionLimit);
            var token = limit.Token;
            // Task.Run for the same reason as in StartLogInCore.
            var deviceLog = Task.Run(() => coreDevice.DrainSystemLogAsync(token)).GetAwaiter().GetResult()
                .Select(entry => entry.Message).ToList();
            var aboutCard = deviceLog.Where(SdCardNotReadableException.IsAboutCard).TakeLast(5).ToList();
            if (aboutCard.Count > 0)
            {
                AppLogger.Information($"DAQiFi device {DisplayIdentifier} says about its SD card: {string.Join(" | ", aboutCard)}");
            }

            return SdCardNotReadableException.IsReasonIn(deviceLog);
        }
        catch (Exception ex)
        {
            AppLogger.Information($"DAQiFi device {DisplayIdentifier} did not say why it refused the SD card log: {ex.Message}");
            return false;
        }
    }

    private volatile bool _mayRetrySdCardLog = true;

    /// <summary>
    /// Whether a refused start of a log may be sent a second time. False once the user leaves the device
    /// or the app: the disconnect waits for a start in progress, so the connection is still up then, and
    /// a second start would make a recording that nobody wants (review of PR #1646).
    /// </summary>
    internal bool MayRetrySdCardLog { get => _mayRetrySdCardLog; set => _mayRetrySdCardLog = value; }

    private volatile bool _isRetryingSdCardLog;

    /// <inheritdoc/>
    public bool IsRetryingSdCardLog { get => _isRetryingSdCardLog; internal set => _isRetryingSdCardLog = value; }

    /// <summary>What the user sees while <see cref="IsRetryingSdCardLog"/>, on the computer and on the phone.</summary>
    internal static string SdCardLogRetryText(IStreamingDevice device) =>
        $"{DeviceLabels.For(device)} refused the log right after standby. The app is trying once more. This can take 10 seconds.";

    /// <summary>
    /// Core's start of a log. Core resumes on the caller's synchronization context, so it runs on the
    /// thread pool. That prevents a deadlock of the UI thread.
    /// </summary>
    private SdCardRecording StartLogInCore(CoreStreamingDevice coreDevice) =>
        Task.Run(() => coreDevice.StartSdCardLoggingAsync(format: SdCardLogFormat)).GetAwaiter().GetResult();

    /// <summary>
    /// Waits until no other operation holds <paramref name="coreDevice"/>, so every command Core
    /// parked behind one has gone out.
    /// </summary>
    /// <remarks>
    /// An empty exclusive operation: Core sends the commands it parked when the operation holding
    /// the device ends, before the next one may take it. Run on the thread pool, as the start
    /// itself is, because Core resumes on the caller's context.
    /// </remarks>
    /// <param name="coreDevice">The device to wait for.</param>
    /// <param name="busyDeadline">The start's busy-device deadline, shared with the cap read.</param>
    /// <exception cref="DeviceBusyException">The device stayed held past <paramref name="busyDeadline"/>.</exception>
    private static void SettleParkedCommands(CoreStreamingDevice coreDevice, CancellationTokenSource busyDeadline)
    {
        var token = busyDeadline.Token;
        try
        {
            Task.Run(() => coreDevice.RunExclusiveAsync(_ => Task.CompletedTask, token))
                .GetAwaiter().GetResult();
        }
        catch (OperationCanceledException ex) when (busyDeadline.IsCancellationRequested)
        {
            throw new DeviceBusyException(StreamRate.BusyLimit, ex);
        }
    }

    public void StopSdCardLogging()
    {
        if (ConnectionType != ConnectionType.Usb)
        {
            throw new SdCardRequiresUsbException("SD Card logging is only available when connected via USB");
        }

        try
        {
            var coreDevice = GetConnectedCoreDevice(CoreDeviceForSd);
            var run = _sdLogStart is { } start
                ? new SdLogRun(start.AskedAt, SdLogClock.GetElapsedTime(start.RunsSince), RunningStreamingFrequency)
                : (SdLogRun?)null;
            coreDevice.StopSdCardLoggingAsync().GetAwaiter().GetResult();
            _stoppedSdLog = run;
            _sdLogStart = null;

            IsLoggingToSdCard = false;
            IsStreaming = false;
            AppLogger.Information($"Disabled SD card logging for device {DeviceSerialNo}");
            OnPropertyChanged(nameof(IsLoggingToSdCard));
            OnPropertyChanged(nameof(IsStreaming));
            OnPropertyChanged(nameof(RunningStreamingFrequency));
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, $"Failed to disable SD card logging for device {DeviceSerialNo}");
            throw;
        }
    }

    /// <summary>
    /// The longest wait for <see cref="ConfirmSdCardLoggingStoppedAsync"/>. The firmware waits up to
    /// 5 s for the card to close the log before it reads the next command, and an answer then takes
    /// up to approximately 2 s.
    /// </summary>
    private static readonly TimeSpan SdStopConfirmationLimit = TimeSpan.FromSeconds(8);

    /// <inheritdoc/>
    /// <remarks>
    /// Core only queues the stop: a write that fails later (an unplugged cable) does not throw from
    /// <see cref="StopSdCardLogging"/>. The device handles its commands in order, and it closes the
    /// log on the card before it reads the next command, so an answer to a query sent after the stop
    /// says that the log is closed. The query is the count of the error queue. Core empties that
    /// queue when a log starts, so a count above zero means that the device refused something since,
    /// for example "SD off" because the card was still busy.
    /// </remarks>
    public async Task<bool> ConfirmSdCardLoggingStoppedAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(SdStopConfirmationLimit);
        try
        {
            var coreDevice = GetConnectedCoreDevice(CoreDeviceForSd);
            while (true)
            {
                try
                {
                    var errors = await coreDevice.GetSystemErrorCountAsync(limit.Token).ConfigureAwait(false);
                    if (errors > 0)
                    {
                        AppLogger.Warning($"Device {DeviceSerialNo} reports {errors} error(s) after its SD card log.");
                    }

                    return errors == 0;
                }
                catch (DeviceDiagnosticsException)
                {
                    // No answer yet: the device can still be closing the log. Ask again.
                    await Task.Delay(200, limit.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                AppLogger.Warning(ex, $"Device {DeviceSerialNo} did not confirm the end of its SD card log.");
            }

            return false;
        }
    }

    /// <summary>The clock of <see cref="SdLogRun.Elapsed"/>.</summary>
    internal TimeProvider SdLogClock { get; set; } = ClockThroughSleep.Default;

    /// <summary>
    /// When this app sent the start of the log that runs now, and when the device had accepted it.
    /// Null for a log that ran already.
    /// </summary>
    private (long AskedAt, long RunsSince)? _sdLogStart;

    /// <summary>The last log that this app started and stopped.</summary>
    private SdLogRun? _stoppedSdLog;

    /// <inheritdoc/>
    /// <remarks>
    /// Asked after the stop, so it cannot disturb the log: the device keeps its counters until the
    /// next start. Firmware before 3.5.0 does not have them, and it does not end a log by itself.
    /// </remarks>
    public async Task<ShortSdLog?> FindShortSdLogAsync(CancellationToken cancellationToken)
    {
        if (_stoppedSdLog is not { } run) { return null; }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(SdStopConfirmationLimit);
            var stats = await GetConnectedCoreDevice(CoreDeviceForSd).GetStreamStatsAsync(limit.Token).ConfigureAwait(false);
            ulong? cardBytes = stats.Values.TryGetValue("SdBytesWritten", out var bytes) ? bytes : null;
            var shortLog = run.FindShortLog(
                stats.TimerIsrCalls, cardBytes, stats.SdDroppedBytes, stats.TotalBytesStreamed, SdLogClock.GetElapsedTime(run.AskedAt));
            if (shortLog is not null)
            {
                AppLogger.Warning(
                    $"The SD card log of device {DeviceSerialNo} can be shorter than its recording, or have gaps: {run.Elapsed} at {run.RateHz} Hz, " +
                    $"but since its last start the device counted {stats.TimerIsrCalls} sample times and wrote {cardBytes} bytes to the card. " +
                    $"It lost {stats.SdDroppedBytes} of {stats.TotalBytesStreamed} bytes, with {stats.SdWriteErrors} write errors.");
            }

            return shortLog;
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                AppLogger.Information($"Device {DeviceSerialNo} did not say how long it logged to its SD card: {ex.Message}");
            }

            return null;
        }
    }

    /// <summary>
    /// Refreshes the list of SD card log files from the connected device.
    /// </summary>
    /// <remarks>
    /// Transport-agnostic (issue #1): SD file access works over USB and WiFi/TCP alike — the
    /// firmware serves the SD reply on whichever link issued the request. Not gated by connection
    /// type; <see cref="CoreDeviceForSd"/> is null only while disconnected. Whether the connected
    /// device can actually serve SD is Core's call, and it says so with
    /// <see cref="FeatureNotSupportedException"/>.
    /// </remarks>
    /// <exception cref="DeviceNotConnectedException">Thrown when no device is connected.</exception>
    /// <exception cref="SdCardListIncompleteException">
    /// Thrown by Core when the listing did not arrive in full, which is what makes an EMPTY result
    /// here trustworthy: it now means the device answered and had nothing to report, rather than
    /// "the reply may simply never have come". This method used to corroborate every empty listing
    /// with a second round-trip (<c>GetSdCardStorageAsync</c>), because Core's list parser read "no
    /// error lines and no content lines" as an empty directory and so could not tell an unreachable
    /// device from a card with nothing on it — a distinction that stopped being cosmetic once SD
    /// moved onto WiFi (issue #1), where a dead or congested link produces exactly that shape. That
    /// only narrowed the ambiguity, since a later reply says nothing about whether the listing
    /// itself was complete. Core 1.7.0 closed it properly with an end-of-listing terminator
    /// (daqifi-core#396), so the round-trip is gone and this exception is the answer instead;
    /// <see cref="ViewModels.SdCardFailureClassifier"/> reports it as reconnect guidance.
    /// </exception>
    public void RefreshSdCardFiles()
    {
        using var sdOperation = TrackSdOperation();

        var coreDevice = GetConnectedCoreDevice(CoreDeviceForSd);
        SdCardListIncompleteException incomplete;
        try
        {
            UpdateSdCardFiles(ListFiles());
            return;
        }
        catch (SdCardListIncompleteException ex) when (SdCardPartialListing.Read(ex.RawDeviceResponse) is not null)
        {
            incomplete = ex;
        }

        // The board had to skip a part of the card. A second reading shows that it skips the same part
        // each time, and that no line was lost on the way.
        try
        {
            UpdateSdCardFiles(ListFiles());
        }
        catch (SdCardListIncompleteException ex)
        {
            if (SdCardPartialListing.Read(incomplete.RawDeviceResponse) is not { } first
                || SdCardPartialListing.Read(ex.RawDeviceResponse) is not { } second
                || !SdCardPartialListing.IsSame(first, second))
            {
                throw;
            }

            AppLogger.Warning($"The SD card list of device {DeviceSerialNo} is incomplete: the device skipped a part of the card.");
            UpdateSdCardFiles([.. second], isPartial: true);
        }

        List<SdCardFile> ListFiles() =>
            MapSdCardFiles(Task.Run(() => coreDevice.GetSdCardFilesAsync()).GetAwaiter().GetResult());
    }

    /// <summary>
    /// Replaces the current SD card file list and raises a property change notification.
    /// </summary>
    public void UpdateSdCardFiles(List<SdCardFile> files) => UpdateSdCardFiles(files, isPartial: false);

    /// <inheritdoc />
    public bool IsSdCardListPartial { get; private set; }

    private void UpdateSdCardFiles(List<SdCardFile> files, bool isPartial)
    {
        IsSdCardListPartial = isPartial;
        _sdCardFiles = files;
        OnPropertyChanged(nameof(SdCardFiles));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Core's <see cref="SdCardDeviceConfiguration.FromDevice"/> builds it from the Core device. It
    /// reads the channels from one snapshot, so a status message that arrives during the read
    /// cannot change the list under it, and it reads the identity from Core's metadata, which
    /// <see cref="Metadata"/> copies. The importer used to keep its own copy of that method, and
    /// the copy drifted from Core two times (#464, #671).
    /// </remarks>
    // WPF divergence: upstream returns null when the device is not on USB. SD works over WiFi
    // here too (#1), so only a missing Core device returns null.
    public SdCardDeviceConfiguration? GetSdCardParseConfiguration() =>
        CoreDeviceForSd is { } coreDevice ? SdCardDeviceConfiguration.FromDevice(coreDevice) : null;

    /// <summary>
    /// The core device for an operation that requires a live connection, or
    /// <see cref="DeviceNotConnectedException"/> if there is none.
    /// </summary>
    /// <remarks>
    /// "There is no connected device" is an ordinary, expected condition — the user pressed
    /// Disconnect, or unplugged the board — and <see cref="ViewModels.SdCardFailureClassifier"/>
    /// must be able to tell it apart from a defect so it reports a Warning rather than an Error and
    /// a Sentry issue. It used to tell them apart by matching the message as a STRING; Core 1.7.0
    /// gave its own guards <see cref="DeviceNotConnectedException"/> (daqifi-core#395), so throwing
    /// the same type from the app's guards let that matching be deleted outright.
    /// <para>
    /// This is the ONLY guard over the <c>CoreDeviceFor…</c> properties, because a null there has
    /// only ever had one meaning: <see cref="CoreDevice"/> is null, i.e. nothing is connected.
    /// A sibling helper used to throw "Core SD card / live streaming operations are not available
    /// for this device" instead, on the theory that some device type would leave
    /// <see cref="CoreDeviceForSd"/> at its <c>null</c> base default — but every concrete device
    /// (USB, serial, WiFi) overrides it to <see cref="CoreDevice"/>, so that branch was
    /// unreachable and the message it carried was always wrong. Reporting it told a user with a
    /// perfectly capable board that their hardware lacked the feature, and — being untyped — it
    /// reached the classifier's default arm and filed a Sentry issue for pressing Disconnect
    /// (issue #134).
    /// </para>
    /// <para>
    /// A device that genuinely cannot do SD is a real condition, but it is not this one and it is
    /// not decided here: Core merges the connected device's own capability report and throws
    /// <see cref="FeatureNotSupportedException"/>, which the classifier already handles with
    /// firmware-specific guidance. That answer needs a connected device to come from, which is
    /// exactly what this guard has established by the time it returns.
    /// </para>
    /// </remarks>
    private static CoreStreamingDevice GetConnectedCoreDevice(CoreStreamingDevice? coreDevice)
    {
        // Message omitted deliberately: the type's own default is "Device is not connected.",
        // so there is one copy of that sentence and it lives in Core.
        return coreDevice ?? throw new DeviceNotConnectedException();
    }

    /// <summary>
    /// Downloads an SD card log file from the connected device to a local temp path.
    /// </summary>
    /// <param name="fileName">The name of the file on the SD card.</param>
    /// <param name="progress">Optional progress reporter for transfer updates.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">Thrown when streaming or SD logging is active.</exception>
    /// <exception cref="NoSpaceForSdCardLogException">The log is larger than the free space.</exception>
    public async Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        IProgress<SdCardTransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        using var sdOperation = TrackSdOperation();

        var coreDevice = GetConnectedCoreDevice(CoreDeviceForSd);
        SdCardTempFiles.EnsureSpaceFor(_sdCardFiles.FirstOrDefault(file =>
            string.Equals(file.RelativePath, fileName, StringComparison.OrdinalIgnoreCase))?.SizeInBytes);

        var path = SdCardTempFiles.NewLogPath(fileName);
        try
        {
            SdCardDownloadResult download;
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                download = await coreDevice.DownloadSdCardFileAsync(fileName, file, progress, ct) with { FilePath = path };
            }

            if (IsSdCardListPartial)
            {
                SdCardPartialListing.EnsureComplete(_sdCardFiles, fileName, download);
            }

            return download;
        }
        catch
        {
            // The caller gets no result, so nothing else deletes the file.
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLogger.Warning($"Could not delete the temporary file '{path}': {ex.Message}");
            }

            throw;
        }
    }

    /// <summary>
    /// Deletes an SD card log file from the connected device.
    /// </summary>
    /// <param name="fileName">The name of the file to delete.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">Thrown when streaming or SD logging is active.</exception>
    public async Task DeleteSdCardFileAsync(string fileName, CancellationToken ct = default)
    {
        using var sdOperation = TrackSdOperation();

        var coreDevice = GetConnectedCoreDevice(CoreDeviceForSd);
        await coreDevice.DeleteSdCardFileAsync(fileName, ct);
    }

    /// <remarks>
    /// Visible to <c>Daqifi.Avalonia.Tests</c> only, via InternalsVisibleTo in
    /// Daqifi.Avalonia.csproj. The live path through it, <see cref="RefreshSdCardFiles"/>, needs a
    /// connected Core device, so the one thing this mapper decides on its own — which fields of a
    /// listing entry survive into the listing the user reads — is otherwise unreachable. Dropping
    /// the reported size here is what issue #521's second half was.
    /// </remarks>
    internal static List<SdCardFile> MapSdCardFiles(IEnumerable<CoreSdCardFileInfo> files)
    {
        return files.Select(file => new SdCardFile
            {
                FileName = file.FileName,
                // The path the device opens the file by. Core 2.2.0 keeps the bucket folder in it
                // (daqifi-core#1185); the bare name alone is "File name not found" for a file in
                // P001/ (#1085), and is ambiguous when two folders hold it.
                RelativePath = file.RelativePath,
                // Core reads no time from the name of a later part of a recording (#1638).
                CreatedDate = file.CreatedDate ?? SdCardLogPart.Of(file.FileName)?.RecordingStart ?? DateTime.MinValue,
                // Carried through, not dropped: a zero-byte log is the one file on a card that
                // cannot import, and without the size the list gave no sign of which one that was
                // (issue #521). Core's null (no size token in the listing entry) stays null rather
                // than becoming 0 — see SdCardFile.SizeInBytes.
                SizeInBytes = file.SizeInBytes
            })
            // Only the log formats Core can import: Core decides which extensions those are
            // (issue #923). Its check throws on a null name, so a missing name is filtered first.
            .Where(file => file.FileName is not null && SdCardLogFile.TryDetectFormat(file.FileName, out _))
            .ToList();
    }

    /// <summary>
    /// Refuses an SD card file operation while the device is busy streaming or logging to its card.
    /// </summary>
    /// <remarks>
    /// Throws <see cref="SdOperationBlockedException"/> rather than a bare
    /// <see cref="InvalidOperationException"/> so
    /// <see cref="ViewModels.SdCardFailureClassifier"/> can recognise this for what it is. Being
    /// busy is an ordinary condition with an obvious remedy, but untyped it reached the
    /// classifier's default arm and was reported as an app defect — an Error and a Sentry issue,
    /// advising the user to check a connection that was never the problem (issue #146). The new
    /// type still derives from <see cref="InvalidOperationException"/>, so the exception contract
    /// documented on the three guarded operations is unchanged.
    /// </remarks>
    private void EnsureSdOperationsQuiesced()
    {
        if (IsLoggingToSdCard || _startingCapture == DeviceMode.LogToDevice)
        {
            throw new SdOperationBlockedException(SdOperationBlockedReason.SdCardLogging);
        }

        if (IsStreaming || _startingCapture == DeviceMode.StreamToApp)
        {
            throw new SdOperationBlockedException(SdOperationBlockedReason.Streaming);
        }
    }

    public void InitializeStreaming() => InitializeStreaming(static () => false);

    /// <inheritdoc />
    public void InitializeStreaming(Func<bool> waitForOthers) => StartCapture(DeviceMode.StreamToApp, () =>
    {
        RefuseStartInReconnect();
        try
        {
            if (Mode == DeviceMode.StreamToApp) { TakeFreeBoard(); }
            StartLiveStream(waitForOthers);
        }
        catch (DeviceNotConnectedException ex)
        {
            RefuseStartInReconnect(ex);
            throw;
        }
    });

    private bool _startsHeld;

    /// <summary>
    /// Refuses each new stream and each new recording until the result is disposed. Null when one runs or starts
    /// now, or when the starts are held already.
    /// </summary>
    internal IDisposable? TryHoldStarts()
    {
        lock (_sdAndStreamGate)
        {
            if (IsStreaming || IsLoggingToSdCard || _startingCapture != null || _startsHeld) { return null; }

            _startsHeld = true;
            return new HeldStarts(this);
        }
    }

    private sealed class HeldStarts(AbstractStreamingDevice device) : IDisposable
    {
        public void Dispose()
        {
            lock (device._sdAndStreamGate) { device._startsHeld = false; }
        }
    }

    private void StartCapture(DeviceMode target, Action start)
    {
        // A user can leave Device Logs and click Start before a listing has finished.
        // A retry would divert live frames to the text reader or tear down the SD write
        // session (#1077, daqifi-core#851). Do not block the UI waiting for card I/O.
        lock (_sdAndStreamGate)
        {
            if (target == DeviceMode.StreamToApp && IsStreaming) return;
            if (_startsHeld)
            {
                throw new CaptureStartBlockedException("The connection of the device is being changed. Try again in a moment.");
            }

            if (_startingCapture != null)
            {
                throw new CaptureStartBlockedException("The device is already starting a recording or stream. Try again.");
            }

            if (Volatile.Read(ref _sdOperationsInFlight) != 0)
            {
                throw new CaptureStartBlockedException("Wait for the SD card operation to finish, then try again.");
            }

            _startingCapture = target;
        }

        try
        {
            start();
        }
        finally
        {
            lock (_sdAndStreamGate)
            {
                _startingCapture = null;
            }
        }
    }

    private void StartLiveStream(Func<bool> waitForOthers)
    {
        if (Mode != DeviceMode.StreamToApp)
        {
            throw new InvalidOperationException("Cannot initialize streaming while in LogToDevice mode");
        }

        var coreStreamingDevice = GetConnectedCoreDevice(CoreDeviceForStreaming);

        using (var busyDeadline = new CancellationTokenSource(StreamRate.BusyLimit))
        {
            Rate.PrepareStart(coreStreamingDevice, busyDeadline);
        }
        TurnDeviceOn();

        // A session must never anchor its time axis on prior-session data (issue #573). Core owns
        // that now: StartStreaming below re-anchors its timestamp reconstruction and re-arms its
        // leftover-frame gate and first-frame hold before it sends the start (issue #440). The
        // per-frame bookkeeping kept here starts afresh too, before Core can decode a frame.
        _gapFrameTimestamp = null;
        _digitalOnlyFrameCounter = null;
        _gapMarkCarried = false;
        _hasSeenStreamFrameCounter = false;
        _lastRawStreamFrame = null;
        // Interlocked, because a 64-bit assignment is not guaranteed atomic on a 32-bit
        // runtime and these are written here while a stream handler may still be incrementing.
        Interlocked.Exchange(ref _analogProcessingFailureCount, 0);
        Interlocked.Exchange(ref _digitalProcessingFailureCount, 0);
        Interlocked.Exchange(ref _debugDataFailureCount, 0);
        Interlocked.Exchange(ref _deviceMessageFailureCount, 0);
        // Each session gets its own gap count, and with it its own notification (#595).
        _losses.Reset();

        // Each session gets its own count of samples the scale expression dropped, and with it its
        // own first-occurrence notification (#540). ToList: the channel list is replaced wholesale
        // on a metadata refresh, so iterate a copy rather than the live list.
        foreach (var channel in DataChannels.OfType<AbstractChannel>().ToList())
        {
            channel.ResetRejectedScaleResults();
        }

        if (waitForOthers())
        {
            // A drop during the wait ends the start before a question that can get no answer.
            RefuseStartInReconnect();
            // Nothing may wait between this and the start command.
            TakeFreeBoardAgain();
        }

        // Again, because a drop during the preparation starts a reconnect too.
        RefuseStartInReconnect();
        Interlocked.Exchange(ref _streamStoppedAt, 0);
        Interlocked.Exchange(ref _silentAfterMs, Math.Max(SilentAfterMs, SilentAfterSamplePeriods * 1000 / Math.Max(1, StreamingFrequency)));
        Interlocked.Exchange(ref _streamStartedAt, StreamTicks());
        Interlocked.Exchange(ref _shortestWay, long.MaxValue);
        Array.Clear(_levelSince);
        var framesBefore = ReceivedStreamFrameCount;
        coreStreamingDevice.StartStreaming();
        RefuseStartInReconnect();
        // Before the wait for the first frame, which is not recorded without it.
        IsStreaming = coreStreamingDevice.IsStreaming;
        try
        {
            MakeSureStreamStarted(coreStreamingDevice, framesBefore);
        }
        catch (CaptureStartBlockedException)
        {
            IsStreaming = false;
            Interlocked.Exchange(ref _streamStartedAt, 0);
            throw;
        }
        OnPropertyChanged(nameof(RunningStreamingFrequency));
        AppLogger.AddBreadcrumb("streaming", $"Streaming started at {RunningStreamingFrequency} Hz");

        // Keep the computer awake once streaming has started, not before: a start refused above
        // (wrong mode, or a busy device, #547) holds nothing. Every path that ends the stream
        // releases it — StopStreaming, OnConnectionLost and CleanupConnection (#696).
        if (IsStreaming)
        {
            AcquireKeepAwake();
        }
    }

    /// <summary>
    /// Reports a failure raised inside a per-message path, which runs once per streamed message
    /// and so cannot report every occurrence.
    /// </summary>
    /// <remarks>
    /// All three call sites previously did <c>AppLogger.Error($"...: {ex.Message}")</c>, which
    /// was wrong twice over.
    /// <list type="number">
    ///   <item><description>
    ///     It passed only <c>ex.Message</c>, so the exception object — type, stack trace, inner
    ///     exception — was discarded at the one place it was needed. What reached Sentry was a
    ///     sentence, and the attached stack trace pointed at the catch block, which is the same
    ///     for every possible decode fault. Passing <c>ex</c> means the report names the step
    ///     that actually threw.
    ///   </description></item>
    ///   <item><description>
    ///     It reported unconditionally from a per-message handler. A persistent fault — a
    ///     payload shape the decode does not expect, a channel list that no longer matches the
    ///     stream — therefore raises one event per message. At the 1 kHz this app streams at,
    ///     that is a thousand events a second: it buries every other issue in the project and
    ///     spends the quota that would have carried them.
    ///   </description></item>
    /// </list>
    /// <para>
    /// So Sentry gets the 1st, 10th, 100th… occurrence, with the full exception and the running
    /// count in the message. Powers of ten because the facts worth an event are "it happened at
    /// all" and "it is still happening two orders of magnitude later"; every occurrence in
    /// between is the same event again. The count travels in the message, so a single report
    /// still says how bad it is — which a suppressed-and-forgotten scheme cannot.
    /// </para>
    /// <para>
    /// The occurrences in between are not all logged locally either, and the reason is the same
    /// arithmetic one level down. <see cref="AppLogger.Warning(Exception, string)"/> raises no
    /// Sentry event, but it does write the log file and leave a breadcrumb, and the breadcrumb
    /// ring is bounded (SDK default 100) — so logging every occurrence of a 1 kHz fault would
    /// flush the ring ten times a second and throw away the connect / streaming-start trail that
    /// makes the eventual report readable, plus turn the log file into a write storm that rolls
    /// its own archives away. The first <see cref="FullyLoggedFailureCount"/> occurrences are
    /// logged in full, which covers a transient fault completely; past that only the reported
    /// ones are, and the count in the next report is what conveys the true frequency.
    /// </para>
    /// <para>
    /// The per-session reset races, and that is accepted rather than overlooked. Samples and
    /// frames arrive on Core's consumer thread, so a handler already past the
    /// IsStreaming guard when a restart resets the counters can increment afterwards, numbering
    /// a stale failure as occurrence 1 or pushing the session's real first failure to 2 — where
    /// it is logged locally but not sent until occurrence 10. Closing it properly needs a
    /// stream generation threaded through every dispatched message and checked before
    /// reporting: real work in the per-message path, to make a log line's ordinal exact. The
    /// counters gate only when to log, never device behaviour or data.
    /// </para>
    /// </remarks>
    private void ReportStreamProcessingFailure(ref long failureCount, Exception ex, string what)
    {
        var occurrence = Interlocked.Increment(ref failureCount);
        var message = $"{what} (occurrence {occurrence.ToString(CultureInfo.InvariantCulture)})";

        if (IsPowerOfTen(occurrence))
        {
            AppLogger.Error(ex, message);
        }
        else if (occurrence < FullyLoggedFailureCount)
        {
            // Local log and breadcrumb only — Warning deliberately does not capture to Sentry.
            AppLogger.Warning(ex, message);
        }

        // Otherwise silent: the next power-of-ten report carries the count.
    }

    /// <summary>
    /// How many occurrences of a per-message fault are logged in full before the report thins
    /// out to powers of ten — a decode failure (<see cref="ReportStreamProcessingFailure"/>) or a
    /// discarded sample (<see cref="IsReportedDiscardOccurrence"/>). Ten is enough to capture a
    /// transient fault end to end while staying a small fraction of the bounded breadcrumb ring.
    /// </summary>
    private const int FullyLoggedFailureCount = 10;

    /// <summary>
    /// Whether the <paramref name="occurrence"/>-th lost sample or stream gap gets a log line: the
    /// first <see cref="FullyLoggedFailureCount"/> in full, then powers of ten. For the reason of the
    /// first ones, see <see cref="StreamLossReport"/>.
    /// </summary>
    internal static bool IsReportedDiscardOccurrence(long occurrence) =>
        occurrence < FullyLoggedFailureCount || IsPowerOfTen(occurrence);

    /// <summary>
    /// How many non-finite readings this device has discarded on the analog channel with
    /// <paramref name="channelIndex"/> since streaming last started. Read by the tests.
    /// </summary>
    internal long DiscardedNonFiniteReadings(int channelIndex) => _losses.RefusedReadings(channelIndex);

    /// <summary>Whether <paramref name="value"/> is 1, 10, 100, 1000, …</summary>
    private static bool IsPowerOfTen(long value)
    {
        if (value < 1) { return false; }

        while (value % 10 == 0) { value /= 10; }

        return value == 1;
    }

    public void StopStreaming()
    {
        if (!IsStreaming) return;

        // First: the stop itself can take a while, and no frame comes after it.
        Interlocked.Exchange(ref _streamStoppedAt, StreamTicks());

        // Allow computer sleep again. A drop does not get here, because it has already set
        // IsStreaming to false; OnConnectionLost releases for it (#696).
        ReleaseKeepAwake();

        var coreStreamingDevice = GetConnectedCoreDevice(CoreDeviceForStreaming);
        coreStreamingDevice.StopStreaming();
        IsStreaming = coreStreamingDevice.IsStreaming;
        OnPropertyChanged(nameof(RunningStreamingFrequency));
        AppLogger.AddBreadcrumb("streaming", "Streaming stopped");

        // The totals, which the throttled per-gap lines can leave out (#595).
        _losses.LogTotals(Name);
        DebugFrameLog.Flush();

        foreach (var channel in DataChannels)
        {
            // Also when it is null: a channel whose scaling refused each sample still has their voltage.
            channel.ActiveSample = null;
        }
    }

    #endregion

    #region Channel Methods
    public void AddChannel(IChannel channelToAdd)
    {
        var channel = DataChannels.FirstOrDefault(c => Equals(c, channelToAdd));
        if (channel == null)
        {
            AppLogger.Error($"There was a problem adding channel: {PrivateDetails.InMessage(channelToAdd.Name)}.  " +
                            $"Trying to add a channel that does not belong to the device: {this.LogName()}");
            return;
        }

        SetChannelsEnabled([channel], enabled: true);
    }

    public void RemoveChannel(IChannel channelToRemove)
    {
        var channel = DataChannels.FirstOrDefault(c => Equals(c, channelToRemove));
        if (channel == null)
        {
            AppLogger.Error($"There was a problem removing channel: {PrivateDetails.InMessage(channelToRemove.Name)}");
            return;
        }

        SetChannelsEnabled([channel], enabled: false);
    }

    /// <summary>
    /// Enables multiple channels on the device with one Core command.
    /// </summary>
    public void AddChannels(IEnumerable<IChannel> channelsToAdd)
    {
        var channels = channelsToAdd
            .Select(channelToAdd => DataChannels.FirstOrDefault(c => Equals(c, channelToAdd)))
            .OfType<IChannel>()
            .ToList();

        SetChannelsEnabled(channels, enabled: true);
    }

    /// <summary>
    /// Enables or disables channels through Core, which sends the analog enable mask and the
    /// digital port enable and records the new state when they go out.
    /// </summary>
    /// <remarks>
    /// Core 2.0 makes channel state read-only and owns the commands that change it (the app used
    /// to send its own masks and write the state itself). Core's decoder maps each stream frame
    /// onto the channels it has recorded as enabled, so recording the state anywhere else would
    /// put samples on the wrong channel. Core refuses a change while the device streams or logs to
    /// its SD card, because the firmware refuses it then too; that refusal, like a disconnected
    /// device, is logged and leaves the state unchanged.
    /// </remarks>
    private void SetChannelsEnabled(IReadOnlyList<IChannel> channels, bool enabled)
    {
        var coreChannels = channels.Select(ToCoreChannel).OfType<Daqifi.Core.Channel.IChannel>().ToList();
        if (coreChannels.Count == 0)
        {
            return;
        }

        if (KeepForAfterReconnect(channels, enabled))
        {
            return;
        }

        // An expected device condition, not a defect, so a Warning rather than the Error (and Sentry
        // event) a refused command would otherwise raise. The Channels and Profiles panes refuse a
        // change while logging, so this is reached only by a race with a start.
        if (CoreDevice is { IsStreaming: true })
        {
            AppLogger.Warning(
                $"Ignored a channel change on device {this.LogName()}: it is streaming, and the device " +
                "refuses a channel change until the stream stops.");
            return;
        }

        var sent = ExecuteDeviceCommand(enabled ? "enable channels" : "disable channels", coreDevice =>
        {
            if (enabled)
            {
                coreDevice.EnableChannels(coreChannels);
            }
            else
            {
                foreach (var coreChannel in coreChannels)
                {
                    coreDevice.DisableChannel(coreChannel);
                }
            }
        });

        // Core parks a command while another operation holds the device: right after a connect it
        // goes out about 1 s after the click (bench Nq1, fw 3.9.1). Core then announces a real
        // change, but nothing for a parked command that it drops, that the device refuses or that
        // changes nothing. So follow the command, not the event. A command
        // that failed is not parked. Follow BEFORE the first announcement: a command that lands
        // while a handler of that announcement runs must still get the follow-up's.
        if (sent)
        {
            _parkedCommands.Follow(channels, ActiveProperty, RaiseIsActiveChangedNow);
        }

        RaiseIsActiveChangedOnUiThread(channels);
    }

    /// <summary>The property a channel enable or disable changes, for <see cref="ParkedCommandFollower.Follow{T}"/>.</summary>
    private const string ActiveProperty = nameof(IChannel.IsActive);

    /// <summary>
    /// Completes when every parked channel enable or disable has gone out, or its follow-up gave up
    /// (<see cref="ParkedCommandFollower.WhenSentAsync"/>).
    /// </summary>
    /// <remarks>
    /// The phone restarts a stream around a channel change (#898). The restart must stream the new
    /// set, so it waits for this before it reads which channels are active.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public Task WhenChannelChangesSentAsync() => _parkedCommands.WhenSentAsync(ActiveProperty);

    /// <summary>
    /// Raises <see cref="IChannel.IsActive"/> for <paramref name="channels"/> on the UI thread,
    /// the way <see cref="RaisePropertyChangedOnUiThread"/> raises this device's own properties.
    /// </summary>
    private void RaiseIsActiveChangedOnUiThread(IReadOnlyList<IChannel> channels) =>
        UiThread.RunOrPost(() => RaiseIsActiveChangedNow(channels));

    private static void RaiseIsActiveChangedNow(IReadOnlyList<IChannel> channels)
    {
        foreach (var channel in channels)
        {
            (channel as AbstractChannel)?.RaiseIsActiveChanged();
        }
    }

    /// <summary>The Core channel a wrapper drives, or null for a channel this device did not wrap.</summary>
    private static Daqifi.Core.Channel.IChannel? ToCoreChannel(IChannel channel) => channel switch
    {
        AnalogChannel analog => analog.CoreChannel,
        DigitalChannel digital => digital.CoreChannel,
        _ => null,
    };

    /// <inheritdoc />
    public async Task SetFriendlyNameAsync(string name)
    {
        // Ahead of Core's validator, which treats null as merely invalid.
        ArgumentNullException.ThrowIfNull(name);
        if (!ScpiMessageProducer.IsFriendlyNameValid(name))
        {
            throw new ArgumentException("The device does not accept this name.", nameof(name));
        }

        var coreDevice = CoreDevice ?? throw new DeviceNotConnectedException();
        using var limit = new CancellationTokenSource(NameLimit);
        await coreDevice.SetFriendlyNameAsync(name, limit.Token).ConfigureAwait(false);

        // The device sends the new name with its next status message, which can take a while.
        FriendlyName = name;
    }

    /// <summary>How long a new name can take, with the wait for another operation on the device.</summary>
    private static readonly TimeSpan NameLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Disables all channels on the device.
    /// </summary>
    public void RemoveAllChannels()
    {
        if (KeepForAfterReconnect(DataChannels, enabled: false))
        {
            return;
        }

        // Core throws for this while the device streams. That is an expected condition, so it is
        // refused with a Warning, as SetChannelsEnabled does, not logged as an Error (#898).
        if (CoreDevice is { IsStreaming: true })
        {
            AppLogger.Warning(
                $"Ignored disabling every channel on device {this.LogName()}: it is streaming, and the " +
                "device refuses a channel change until the stream stops.");
            return;
        }

        var sent =ExecuteDeviceCommand("disable all channels", coreDevice => coreDevice.DisableAllChannels());

        // A parked disable is followed until it lands; see SetChannelsEnabled. Read before the
        // first announcement, for the same reason.
        var channels = DataChannels.ToList();
        if (sent)
        {
            _parkedCommands.Follow(channels, ActiveProperty, RaiseIsActiveChangedNow);
        }

        RaiseIsActiveChangedOnUiThread(channels);
    }

    /// <inheritdoc />
    public void SetChannelOutputValue(IChannel channel, double value) => _digitalOutputs.SetOutputValue(channel, value);

    /// <inheritdoc />
    public void SetChannelDirection(IChannel channel, ChannelDirection direction) =>
        _digitalOutputs.SetDirection(channel, direction);

    /// <inheritdoc />
    public void SetChannelPwmEnabled(IChannel channel, bool enabled) => _digitalOutputs.SetPwmEnabled(channel, enabled);

    /// <inheritdoc />
    public void SetChannelPwmDutyCycle(IChannel channel, int dutyCyclePercent) =>
        _digitalOutputs.SetPwmDutyCycle(channel, dutyCyclePercent);

    /// <inheritdoc />
    public IReadOnlyList<Daqifi.Core.Channel.IAnalogOutputChannel> AnalogOutputs { get; private set; } = [];

    /// <inheritdoc />
    public bool SetAnalogOutput(Daqifi.Core.Channel.IAnalogOutputChannel output, double voltage) =>
        ExecuteDeviceCommand("set analog output", output.PhysicalName, coreDevice => coreDevice.SetAnalogOutput(output, voltage));

    /// <inheritdoc />
    public int PwmFrequencyHz
    {
        get => _digitalOutputs.PwmFrequencyHz;
        set => _digitalOutputs.PwmFrequencyHz = value;
    }

    /// <inheritdoc />
    // Downstream-only: no upstream counterpart.
    public int PwmFrequencyFloorHz => _digitalOutputs.PwmFrequencyFloorHz;

    /// <inheritdoc />
    /// <remarks>
    /// Core's own gate, the one its SD operations enforce: with the same answer, the pane offers
    /// over WiFi exactly what Core will run. Core reads the firmware version from the same
    /// metadata as <see cref="DeviceVersion"/>, so a change raises that property.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public bool SupportsSdOverWifi => CoreDevice?.Supports(DeviceFeature.SdFileTransferOverWifi) == true;

    /// <summary>
    /// Runs a Core device command. Core throws when the device is disconnected, but these
    /// calls originate from UI property setters that can race a disconnect — so
    /// unavailability is logged and swallowed to preserve the pre-delegation no-op
    /// semantics instead of surfacing an exception through a WPF binding.
    /// </summary>
    /// <returns>
    /// Whether the command was handed to Core without an error. Core may still be holding it behind
    /// another operation; see <see cref="ParkedCommandFollower.Follow{T}"/>.
    /// </returns>
    private bool ExecuteDeviceCommand(string operation, string target, Action<CoreStreamingDevice> command)
    {
        var coreDevice = CoreDevice;
        if (coreDevice == null || !coreDevice.IsConnected)
        {
            AppLogger.Warning($"Ignored {operation} for {target}: device is not connected.");
            return false;
        }

        try
        {
            command(coreDevice);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, $"Failed to {operation} for {target}");
            return false;
        }
    }

    /// <summary>
    /// Runs a device-level Core command (no channel involved), logging against this
    /// device's display name.
    /// </summary>
    private bool ExecuteDeviceCommand(string operation, Action<CoreStreamingDevice> command) =>
        ExecuteDeviceCommand(operation, $"device {this.LogName()}", command);

    /// <summary>
    /// Handles the <see cref="DaqifiDevice.ChannelsPopulated"/> event from Core.
    /// Syncs metadata and channel wrappers from the already-populated Core device.
    /// </summary>
    private void OnCoreChannelsPopulated(object? sender, ChannelsPopulatedEventArgs e)
    {
        if (sender is not DaqifiDevice coreDevice)
        {
            return;
        }

        try
        {
            SyncFromCoreDevice(coreDevice);
        }
        catch (Exception)
        {
            // SyncFromCoreDevice has already logged it. This runs on Core's status thread, and an
            // exception that escapes here stops Core's own status handling after this event.
        }
    }

    /// <summary>
    /// Applies the current Core device metadata and channel state to the desktop wrapper.
    /// Core remains the source of truth for status parsing and channel creation; desktop keeps
    /// its richer channel objects for WPF-only concerns.
    /// </summary>
    /// <param name="coreDevice">The already-populated Core device.</param>
    protected void SyncFromCoreDevice(DaqifiDevice coreDevice)
    {
        ArgumentNullException.ThrowIfNull(coreDevice);

        try
        {
            // A copy taken under Core's channel lock. Channels is a live view of Core's list,
            // and Core rebuilds that list on its consumer thread (status) and on the thread that
            // reads the capability document (analog outputs). Reading the live view while either
            // runs throws "Collection was modified" or gives a torn list.
            var channels = coreDevice.GetChannelsSnapshot();

            HydrateDeviceMetadata(coreDevice.Metadata);
            SyncChannelsFromCore(channels);

            AppLogger.Information(
                $"Synchronized {channels.Count} channels from Core " +
                $"({channels.Count(c => c.Type == ChannelType.Analog)} analog, " +
                $"{channels.Count(c => c.Type == ChannelType.Digital)} digital)");
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, $"Failed to synchronize Core device state for {DisplayIdentifier}");
            throw;
        }
    }

    /// <summary>Set after the first warning about a channel that Core gave more than once.</summary>
    private bool _duplicateChannelLogged;

    /// <summary>
    /// Makes <see cref="DataChannels"/> the app channels for <paramref name="coreChannels"/>, in
    /// the same order. An app channel whose (type, index) is still present is kept, so tiles and
    /// plots that hold it stay connected to it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// (Type, index) must be unique in <see cref="DataChannels"/>. Core 2.0.0 gives each one only
    /// once, but nothing makes that true here, and a list with a duplicate made the next sync
    /// throw from <c>ToDictionary</c> on Core's status thread. So the first channel for each
    /// (type, index) is used, the others are dropped, and a warning is logged the first time.
    /// </para>
    /// <para>
    /// Visible to <c>Daqifi.Avalonia.Tests</c> only, via InternalsVisibleTo in
    /// Daqifi.Avalonia.csproj. A real Core device cannot give a list with a duplicate, so the tests
    /// give one here.
    /// </para>
    /// </remarks>
    internal void SyncChannelsFromCore(IReadOnlyList<Daqifi.Core.Channel.IChannel> coreChannels)
    {
        var existingChannels = new Dictionary<string, IChannel>(DataChannels.Count);
        foreach (var channel in DataChannels)
        {
            existingChannels.TryAdd(GetChannelKey(channel), channel);
        }

        var updatedChannels = new List<IChannel>(coreChannels.Count);
        var seenKeys = new HashSet<string>(coreChannels.Count);

        foreach (var coreChannel in coreChannels)
        {
            var channelKey = GetChannelKey(coreChannel);

            if (!seenKeys.Add(channelKey))
            {
                if (!_duplicateChannelLogged)
                {
                    _duplicateChannelLogged = true;
                    AppLogger.Warning(
                        $"Core gave channel {channelKey} more than once for {DisplayIdentifier}; " +
                        "using the first one. Later duplicates are dropped without a warning.");
                }

                continue;
            }

            if (existingChannels.TryGetValue(channelKey, out var existingChannel))
            {
                switch (existingChannel)
                {
                    case AnalogChannel desktopAnalogChannel
                        when coreChannel is Daqifi.Core.Channel.IAnalogChannel coreAnalogChannel:
                        desktopAnalogChannel.ReplaceCoreChannel(coreAnalogChannel);
                        desktopAnalogChannel.DeviceName = DevicePartNumber;
                        desktopAnalogChannel.DeviceSerialNo = DeviceSerialNo;
                        updatedChannels.Add(desktopAnalogChannel);
                        continue;

                    case DigitalChannel desktopDigitalChannel
                        when coreChannel is Daqifi.Core.Channel.IDigitalChannel coreDigitalChannel:
                        desktopDigitalChannel.ReplaceCoreChannel(coreDigitalChannel);
                        desktopDigitalChannel.DeviceName = DevicePartNumber;
                        desktopDigitalChannel.DeviceSerialNo = DeviceSerialNo;
                        updatedChannels.Add(desktopDigitalChannel);
                        continue;
                }
            }

            var desktopChannel = CreateDesktopChannel(coreChannel);
            if (desktopChannel != null)
            {
                updatedChannels.Add(desktopChannel);
            }
        }

        // A new list, not Clear and AddRange: this is Core's thread, and the UI thread reads the
        // list with no lock. A read during a rebuild in place gave an empty list or a null entry.
        DataChannels = updatedChannels;
        AnalogOutputs = coreChannels.OfType<Daqifi.Core.Channel.IAnalogOutputChannel>()
            .OrderBy(output => output.ChannelNumber).ToList();
        SubscribeToCoreSamples(updatedChannels);
    }

    private IChannel? CreateDesktopChannel(Daqifi.Core.Channel.IChannel coreChannel)
    {
        return coreChannel switch
        {
            Daqifi.Core.Channel.IAnalogChannel coreAnalogChannel => new AnalogChannel(this, coreAnalogChannel),
            Daqifi.Core.Channel.IDigitalChannel coreDigitalChannel => new DigitalChannel(this, coreDigitalChannel),
            _ => null
        };
    }

    private static string GetChannelKey(IChannel channel)
    {
        return $"{channel.Type}:{channel.Index}";
    }

    private static string GetChannelKey(Daqifi.Core.Channel.IChannel channel)
    {
        return $"{channel.Type}:{channel.ChannelNumber}";
    }

    /// <summary>
    /// Copies Core's device description onto this wrapper's <see cref="Metadata"/> and raises the
    /// bindings that read through it.
    /// </summary>
    /// <remarks>
    /// The copy itself is <see cref="DeviceMetadata.CopyFrom"/> — Core's own, because a field-by-
    /// field copy written here cannot stay correct. Two of the fields
    /// (<c>CapabilityDocument</c> and the board the capabilities were derived from) have no public
    /// setter, so an external copy cannot reach them at all; and the hand-written one this replaces
    /// had already fallen behind on three more it could reach
    /// (<see cref="DeviceCapabilities.HasWincWifiModule"/>, <c>FriendlyName</c> and <c>Health</c>),
    /// each of which was silently dropped on every hydrate.
    /// </remarks>
    private void HydrateDeviceMetadata(DeviceMetadata coreMetadata)
    {
        ArgumentNullException.ThrowIfNull(coreMetadata);

        // What the device reported before this status, to tell its changed WiFi settings from the
        // ones it reports again (see the NetworkConfiguration step below).
        var previous = Metadata;

        // Core 2.0 makes DeviceMetadata an immutable record that Core replaces, so the snapshot is
        // taken whole rather than copied field by field.
        Metadata = coreMetadata;

        // DeviceType is an [ObservableProperty] and not backed by Metadata, so set it explicitly.
        DeviceType = Metadata.DeviceType;

        // All other identity properties delegate directly to Metadata — just notify bindings.
        OnPropertyChanged(nameof(DevicePartNumber));
        OnPropertyChanged(nameof(ProductName));
        OnPropertyChanged(nameof(DeviceSerialNo));
        OnPropertyChanged(nameof(DeviceVersion));
        OnPropertyChanged(nameof(IpAddress));
        OnPropertyChanged(nameof(MacAddress));
        OnPropertyChanged(nameof(DisplayIdentifier));

        // HasWincWifiModule reads Metadata.Capabilities, which is replaced above. DeviceType's
        // generated setter also notifies it, but only when the board's *value* changes — a
        // re-derived capability set on an unchanged board would otherwise go unannounced.
        OnPropertyChanged(nameof(HasWincWifiModule));

        // The PWM floor reads the capability document and the firmware version, both copied above
        // (issue #584).
        OnPropertyChanged(nameof(PwmFrequencyFloorHz));

        // Capabilities was replaced above, so the ceiling the stored rate was clamped against may
        // just have moved.
        Rate.HoldToCeiling();

        // Put the device's network settings into a NEW instance and assign it, so the drawer reads
        // them again (#565). Writing into the bound instance changed the values but told no
        // binding, and a firmware update — which erases the WiFi settings — then left the drawer
        // showing settings the device no longer had. Clone() keeps every field the device does not
        // report: a password the user typed but has not applied, and the static IP fields.
        //
        // Only a value the device reports DIFFERENTLY from its previous status replaces the drawer's
        // field. A status that reports the same stored settings again (the WiFi status line asks
        // for one to read the address, issue #775) must not revert what the user is typing: the
        // next APPLY would send the old network name with the new password (review of PR #786).
        // That holds whenever the status arrives, also after its request timed out.
        var networkConfiguration = NetworkConfiguration.Clone();
        var changed = false;

        if (!string.IsNullOrWhiteSpace(Metadata.Ssid) && Metadata.Ssid != previous.Ssid)
        {
            networkConfiguration.Ssid = Metadata.Ssid;
            changed = true;
        }

        // Core 2.0 reports "not reported" as null and an open network as WifiSecurityType.None,
        // where 1.x gave 0 for both. Only a reported value replaces what the drawer holds; an
        // open network is reported, so it is applied.
        if (Metadata.WifiSecurityMode is { } securityType && securityType != previous.WifiSecurityMode)
        {
            networkConfiguration.SecurityType = securityType;
            changed = true;
        }

        if (Metadata.WifiInfrastructureMode is { } mode && mode != previous.WifiInfrastructureMode)
        {
            networkConfiguration.Mode = mode;
            changed = true;
        }

        // The answer to an apply. The name, the security and the password in the boxes must stay values
        // of one network, because the next APPLY sends them together. So when the user edited a box
        // since the apply, the answer changes none. With no edit, the boxes take what the device uses,
        // and the password goes when that is not what the apply sent.
        if (_unansweredApply is { } sent)
        {
            _unansweredApply = null;
            if (!HasSameSettings(NetworkConfiguration, sent))
            {
                changed = false;
            }
            else if (networkConfiguration.Mode != sent.Mode
                     || networkConfiguration.SecurityType != sent.SecurityType
                     || !WifiSettingsRule.IsSameNetwork(sent.Ssid, networkConfiguration.Ssid, MacAddress))
            {
                networkConfiguration.Password = string.Empty;
            }
        }

        if (changed)
        {
            NetworkConfiguration = networkConfiguration;
        }

        AppLogger.Information($"Detected device type: {DeviceType} from part number: {Metadata.PartNumber}");
    }

    /// <summary>
    /// Replaces the WiFi settings that this device and its Core device hold with the values that the
    /// device reported after a firmware update (issue #642), and puts them in the drawer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A null field in <paramref name="reported"/> is not known and keeps its value. The password
    /// and the static IP fields are not in a status reply and also keep their values.
    /// </para>
    /// <para>
    /// Only this wrapper's metadata is written. Up to Core 1.10.0 Core's metadata was written too,
    /// because Core kept a security mode from before the update when the device reported 0
    /// (daqifi/daqifi-core#986), and the next status reply copied that over this wrapper. Core 2.0
    /// applies the 0 itself (daqifi/daqifi-core#1021) and no longer lets its metadata be written
    /// from outside. A status reply carries the WiFi settings the device holds, so the next one
    /// gives Core the same values.
    /// </para>
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public void ApplyReportedNetworkSettings(ReportedNetworkSettings reported)
    {
        ArgumentNullException.ThrowIfNull(reported);

        WriteReportedNetworkSettings(reported);

        // A new instance, for the same reason as in HydrateDeviceMetadata (#565).
        var networkConfiguration = NetworkConfiguration.Clone();
        if (reported.Ssid != null) networkConfiguration.Ssid = reported.Ssid;
        if (reported.Mode is { } newMode) networkConfiguration.Mode = newMode;
        if (reported.SecurityType is { } newSecurity) networkConfiguration.SecurityType = newSecurity;
        NetworkConfiguration = networkConfiguration;
    }

    /// <summary>
    /// Writes WiFi settings that the device holds into this device's metadata. A null field is not
    /// known and keeps its value.
    /// </summary>
    /// <remarks>
    /// Core 2.0's metadata is an immutable snapshot that only Core replaces, so its copy changes
    /// with the next status reply, which carries the settings the device holds.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    private void WriteReportedNetworkSettings(ReportedNetworkSettings reported)
    {
        Metadata = Metadata with
        {
            Ssid = reported.Ssid ?? Metadata.Ssid,
            WifiInfrastructureMode = reported.Mode ?? Metadata.WifiInfrastructureMode,
            WifiSecurityMode = reported.SecurityType ?? Metadata.WifiSecurityMode,
        };
    }

    #endregion

    /// <summary>
    /// The settings that the last apply sent, until the next status reply. In that time
    /// <see cref="Metadata"/> has them too, but the device did not say yet that it uses them.
    /// </summary>
    private NetworkConfiguration? _unansweredApply;

    private static bool HasSameSettings(NetworkConfiguration one, NetworkConfiguration other) =>
        (one.Mode, one.SecurityType, one.Ssid, one.Password) == (other.Mode, other.SecurityType, other.Ssid, other.Password);

    /// <summary>
    /// Ends the 2 s that Core waits at the end of an apply, while the WiFi module restarts. For tests;
    /// the app never cancels it. Cancel it only after <c>LAN:APPLY</c> is sent: before that, Core stops
    /// the apply.
    /// </summary>
    internal CancellationToken NetworkRestartWaitEnd { get; set; }

    /// <summary>
    /// How long a USB device gets to answer <c>ReadNetworkSettingsAsync</c>. Settable only so that a
    /// test of a device that does not answer is short.
    /// </summary>
    internal TimeSpan NetworkSettingsReplyTimeout { get; set; } = PostRestartNetworkSettings.DefaultTimeout;

    public async Task UpdateNetworkConfiguration()
    {
        var coreDevice = GetConnectedCoreDevice(CoreDeviceForNetworkConfiguration);

        var restoreSdInterface = ConnectionType == ConnectionType.Usb && Mode == DeviceMode.LogToDevice;

        if (IsStreaming)
        {
            StopStreaming();
        }

        try
        {
            var sent = NetworkConfiguration.Clone();
            await coreDevice.UpdateNetworkConfigurationAsync(NetworkConfiguration, NetworkRestartWaitEnd);

            // The device now holds these settings, and no status reply follows an apply (issue
            // #644, review of PR #646). A firmware update compares what the device reports after
            // it with this metadata. Without this copy, it compared with the reply read at
            // connect: an update that erased settings applied in this session said nothing, and
            // one that kept them said the settings had changed. Core 2.1.0 sets its metadata to the
            // applied SSID, mode and security as the apply goes out (daqifi-core#1108), with the
            // SSID as sent, untrimmed (issue #700).
            //
            // The three values come from the apply and not from Core: Core waits two seconds after it,
            // and a late status in that time puts the old ones back in Core's metadata. The answer to
            // the apply would then look the same as the status before it, and a refusal was not seen.
            Metadata = coreDevice.Metadata with
            {
                Ssid = sent.Ssid,
                WifiSecurityMode = sent.SecurityType,
                WifiInfrastructureMode = sent.Mode,
            };
            _unansweredApply = sent;
        }
        finally
        {
            // Core always restores LAN after applying settings. USB devices that are currently
            // logging to the SD card need the desktop wrapper to switch the shared SPI bus back,
            // even if the Core update fails after toggling the shared SPI bus to LAN.
            //
            // This restore is best-effort: PrepareSdInterface delegates to the Core device and
            // throws when it is gone (e.g. a mid-update disconnect nulls CoreDevice). Inside a
            // finally that would mask the original UpdateNetworkConfigurationAsync failure, so
            // swallow-and-log here — the SPI bus is moot once the device is disconnected anyway.
            if (restoreSdInterface)
            {
                try
                {
                    PrepareSdInterface();
                }
                catch (Exception restoreException)
                {
                    AppLogger.Warning(
                        restoreException,
                        "Failed to restore the SD interface for device " +
                        $"{DeviceSerialNo} after a network configuration update.");
                }
            }
        }
    }

    /// <inheritdoc />
    public virtual async Task RebootAsync()
    {
        // Firmware 3.10.0 and later refuse a reboot while the device streams.
        StopStreamingBeforeTeardown();
        if (CoreDevice is not { IsConnected: true } coreDevice)
        {
            throw new DeviceNotConnectedException();
        }

        (_wasLostInReboot, _isRebooting) = (false, true);
        using var limit = new CancellationTokenSource(RebootLimit);
        try
        {
            await Task.Run(() => coreDevice.RebootAsync(limit.Token)).ConfigureAwait(false);
        }
        catch
        {
            // Core returns without an error when the link drops behind the command. So this link went down
            // before the command, or nothing says that the device restarts. That is a lost connection like
            // any other, and nobody heard of it yet. A disconnect by the user is not one.
            _isRebooting = false;
            if (_wasLostInReboot) { ReportConnectionLost("connection lost before the reboot"); }
            else { RaiseIsConnectedChanged(); }

            throw;
        }
    }

    /// <summary>
    /// True from the reboot command on. The link that ends then is no lost connection: it needs no
    /// message and no reconnect. Stays true after a reboot, because nothing uses this object again.
    /// </summary>
    private volatile bool _isRebooting;

    /// <summary>Whether the link went down since then.</summary>
    private volatile bool _wasLostInReboot;

    /// <summary>
    /// How long a reboot can take, with the wait for another operation on the device. Core itself waits
    /// for an operation without a limit.
    /// </summary>
    private static readonly TimeSpan RebootLimit = TimeSpan.FromSeconds(20);

    /// <summary>What the user reads when the device refused to restart, or was busy.</summary>
    internal const string RebootRefused =
        "The device did not reboot. Try again. If that does not help, restart it by hand. " + DeviceRestart.Steps;

    /// <summary>
    /// Powers the device's acquisition subsystem on. Each start sends it, on the desktop and on the
    /// phone. A device that is on already ignores it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The button of the board puts it in standby. Over USB it stays connected then, so the app does
    /// not notice, and the board refuses each start until something powers it on. A device that was
    /// connected with Core's <c>InitializeDevice=false</c> can be off too: that skips the power-on.
    /// </para>
    /// <para>
    /// The board needs up to about 1.3 s to wake up (firmware 3.5.0 to 3.10.0), and refuses a start until
    /// then. <see cref="WakeBoard"/> waits for that. This command does not.
    /// </para>
    /// </remarks>
    public void TurnDeviceOn()
    {
        SendMessage(ScpiMessageProducer.TurnDeviceOn);
    }

    // SD and LAN share one SPI bus and can't both be enabled (hardware limitation).
    // Core owns the LAN-disable/SD-enable SCPI pair; the desktop only adds the USB-only
    // stream-interface switch (Core's base method omits it by design).
    private void PrepareSdInterface()
    {
        var coreDevice = GetConnectedCoreDevice(CoreDeviceForNetworkConfiguration);
        coreDevice.PrepareSdInterface();

        if (ConnectionType == ConnectionType.Usb)
        {
            SendMessage(ScpiMessageProducer.SetStreamInterface(StreamInterface.SdCard));
        }
    }

    // SD and LAN share one SPI bus and can't both be enabled (hardware limitation).
    // Core owns the SD-disable/LAN-enable SCPI pair; the desktop only adds the USB-only
    // stream-interface switch (Core's base method omits it by design).
    private void PrepareLanInterface()
    {
        var coreDevice = GetConnectedCoreDevice(CoreDeviceForNetworkConfiguration);
        coreDevice.PrepareWifiInterface();

        if (ConnectionType == ConnectionType.Usb)
        {
            SendMessage(ScpiMessageProducer.SetStreamInterface(StreamInterface.Usb));
        }
    }

    #region Debug Mode Methods
    /// <summary>
    /// Sets the debug mode for this device
    /// </summary>
    public void SetDebugMode(bool enabled)
    {
        IsDebugModeEnabled = enabled;
        if (!enabled) { DebugFrameLog.Flush(); }
        AppLogger.Information($"[DEBUG_MODE] Device {DeviceSerialNo}: Debug mode {(enabled ? "enabled" : "disabled")}");
    }

    /// <summary>
    /// Creates and sends debug data when in debug mode
    /// </summary>
    private void SendDebugData(DaqifiOutMessage message, DateTime timestamp)
    {
        if (!IsDebugModeEnabled) return;

        try
        {
            // The device sends analog values in channel-number order, not activation order.
            var activeChannels = DataChannels.Where(c => c.IsActive && c.Type == ChannelType.Analog)
                                             .Cast<AnalogChannel>()
                                             .OrderBy(c => c.Index)
                                             .ToList();
            var debugData = new DebugDataModel
            {
                Timestamp = timestamp,
                DeviceId = DeviceSerialNo,
                AnalogDataCount = message.AnalogInData.Count,
                RawAnalogValues = message.AnalogInData.ToList(),
                ActiveChannelNames = activeChannels.Select(c => c.Name).ToList(),
                ActiveChannelIndices = activeChannels.Select(c => c.Index).ToList()
            };

            // Calculate current channel enable mask
            var enableMask = 0;
            foreach (var channel in DataChannels.Where(c => c.IsActive && c.Type == ChannelType.Analog))
            {
                enableMask |= (1 << channel.Index);
            }
            debugData.ChannelEnableMask = enableMask.ToString(CultureInfo.InvariantCulture);
            debugData.ChannelEnableBinary = Convert.ToString(enableMask, 2);

            // Calculate scaled values
            debugData.ScaledAnalogValues = [];
            for (var i = 0; i < Math.Min(message.AnalogInData.Count, activeChannels.Count); i++)
            {
                var channel = activeChannels[i];
                var rawValue = message.AnalogInData[i];
                // Use core's scaling implementation for correct formula and thread-safety
                var scaledValue = channel.GetScaledValue((int)rawValue);
                debugData.ScaledAnalogValues.Add(scaledValue);
            }

            // Log the debug information
            DebugFrameLog.Add(debugData);

            // Notify subscribers
            DebugDataReceived?.Invoke(debugData);
        }
        catch (Exception ex)
        {
            // Same shape as the two decode paths: reached once per streamed message whenever
            // debug mode is on, so it gets the same exception-preserving, throttled report.
            ReportStreamProcessingFailure(
                ref _debugDataFailureCount, ex, "[DEBUG_MODE] Error creating debug data");
        }
    }
    #endregion
}
