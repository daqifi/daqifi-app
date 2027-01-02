using System.ComponentModel;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Channel;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using Daqifi.Core.Device.Network;
using static Daqifi.Core.Device.DeviceTypeExtensions;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Models;
using DeviceType = Daqifi.Core.Device.DeviceType;
using CoreDeviceErrorEventArgs = Daqifi.Core.Device.DeviceErrorEventArgs;
using CoreSendFailedEventArgs = Daqifi.Core.Communication.Producers.MessageSendFailedEventArgs<string>;

namespace Daqifi.Desktop.Device;

public enum DeviceMode
{
    StreamToApp,
    LogToDevice
}

// Each Description is the name the user reads ("WiFi", not "Wifi"); the EnumDescription converter
// shows it in a binding (#850).
public enum ConnectionType
{
    /// <summary>
    /// Device is connected via USB
    /// </summary>
    [Description("USB")]
    Usb,

    /// <summary>
    /// Device is connected via WiFi
    /// </summary>
    [Description("WiFi")]
    Wifi
}

public interface IStreamingDevice : INotifyPropertyChanged
{
    string Name { get; set; }

    /// <summary>
    /// Connects to the device.
    /// </summary>
    /// <returns>True if successfully connected</returns>
    bool Connect();

    /// <summary>
    /// Disconnects from the device.
    /// </summary>
    /// <returns>True if successfully disconnected</returns>
    bool Disconnect();

    /// <summary>
    /// Restarts the device and waits for its answer. The connection is over when this ends without an
    /// exception. The caller then disconnects and releases the device.
    /// </summary>
    /// <exception cref="Exception">The device did not restart, and it is still connected.</exception>
    Task RebootAsync();

    /// <summary>
    /// Raised when the device's connection drops unexpectedly (not via an explicit
    /// <see cref="Disconnect"/> call) — e.g. reboot, unplug, WiFi/TCP drop, or
    /// firmware-flash re-enumeration. Subscribers should tear down their reference to this
    /// device and inform the user; the wrapper's own state is already updated by the time
    /// this fires.
    /// </summary>
    event EventHandler<ConnectionLostEventArgs>? ConnectionLost;

    /// <summary>
    /// Raised when Core reports a failure on one of the device's background threads — a read
    /// from the transport stream, a parse, a dispatch to a subscriber, the decode of a single
    /// streaming frame, or a status-transition subscriber that threw. Purely observational:
    /// Core does not tear the connection down, change status, or stop the stream because of
    /// it, and a genuinely dead link still arrives separately as <see cref="ConnectionLost"/>.
    /// </summary>
    /// <remarks>
    /// Core throttles raises per (source, exception type) and reports how many like failures it
    /// collapsed in <c>SuppressedCount</c>, so subscribers must not add a throttle of their own.
    /// Raised on a Core background thread, so handlers must be thread-safe and cheap.
    /// Subscriptions are only meaningful while the device is connected: subscribe after a
    /// successful <see cref="Connect"/> and unsubscribe before <see cref="Disconnect"/>, exactly
    /// as <see cref="ConnectionLost"/> is handled in <c>ConnectionManager</c>.
    /// </remarks>
    event EventHandler<CoreDeviceErrorEventArgs>? ErrorOccurred;

    /// <summary>
    /// Raised when a message queued for this device fails to write to it. Sending is
    /// fire-and-forget, so without this event a SCPI command could fail to reach the device
    /// with no error and no log, leaving the app's idea of device state silently diverging
    /// from the device's.
    /// </summary>
    /// <remarks>
    /// Purely observational — the producer keeps draining its remaining queue. Raised on the
    /// producer's background thread, and subject to the same subscribe-after-connect /
    /// unsubscribe-before-disconnect lifetime as <see cref="ErrorOccurred"/>.
    /// </remarks>
    event EventHandler<CoreSendFailedEventArgs>? SendFailed;

    DeviceMode Mode { get; }
    ConnectionType ConnectionType { get; }
    bool IsConnected { get; }
    bool IsLoggingToSdCard { get; }

    /// <summary>
    /// Whether the device gets the start of its SD card log a second time, because it refused the first
    /// one right after standby (#1641). The start runs on another thread, and this raises no event.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    bool IsRetryingSdCardLog => false;

    IReadOnlyList<SdCardFile> SdCardFiles { get; }

    /// <summary>
    /// Whether the device had to skip a part of its card, so that <see cref="SdCardFiles"/> does not
    /// hold all of it. A file that is not in the list can then still be on the card.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    bool IsSdCardListPartial => false;

    /// <summary>
    /// Gets or sets the SD card logging format used when starting SD card logging.
    /// </summary>
    SdCardLogFormat SdCardLogFormat { get; set; }

    void SwitchMode(DeviceMode newMode);
    void StartSdCardLogging();
    void StopSdCardLogging();

    /// <summary>
    /// Asks the device for an answer after <see cref="StopSdCardLogging"/>, which only queues the
    /// stop. True when the device answered and refused nothing, so the log on the card is closed; the
    /// device does not say if a write to the file failed. False when that is not known. Never throws. Downstream addition (#1318).
    /// </summary>
    Task<bool> ConfirmSdCardLoggingStoppedAsync(CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>
    /// After <see cref="ConfirmSdCardLoggingStoppedAsync"/>: asks the device if the log is, or can be,
    /// shorter than the recording, or has gaps. The device ends a log by itself (a full card, or a card that failed
    /// or was taken out), and another program that connects ends it too. Null when nothing shows that,
    /// or when the device does not say. Never throws. Downstream addition.
    /// </summary>
    Task<ShortSdLog?> FindShortSdLogAsync(CancellationToken cancellationToken) => Task.FromResult<ShortSdLog?>(null);

    void RefreshSdCardFiles();
    void UpdateSdCardFiles(List<SdCardFile> files);
    string DevicePartNumber { get; }

    /// <summary>
    /// What kind of board this is, to show: the name that a custom board states, else "Nyquist 1", else the part
    /// number. Empty before the board reported any of them.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    string ProductName => DeviceType.GetProductName() ?? DevicePartNumber ?? string.Empty;

    /// <summary>What the board states about one of its inputs, lines or outputs in its capability document, or null.</summary>
    // Downstream-only: no upstream counterpart.
    Daqifi.Core.Device.Capabilities.CapabilityChannel? DescriptionOf(Daqifi.Core.Channel.ChannelType type, int index) => null;

    // Through this interface, TimestampFrequency had one reader: the SD importer's copy of the
    // parse configuration. GetSdCardParseConfiguration now carries the clock, from Core (#671).
    // AbstractStreamingDevice keeps the property.

    NetworkConfiguration NetworkConfiguration { get; }
    string MacAddress { get; set; }
    string DeviceSerialNo { get; set; }
    string DeviceVersion { get; set; }
    bool IsFirmwareOutdated { get; set; }

    /// <summary>
    /// Gets the detected device type (e.g. Nyquist 1/2/3), or <see cref="DeviceType.Unknown"/>
    /// when the device has not yet been identified.
    /// </summary>
    DeviceType DeviceType { get; }

    /// <summary>
    /// Gets whether this device has a separately-flashable WINC1500 WiFi module, as reported by
    /// Core's device capabilities rather than inferred from <see cref="DeviceType"/> here.
    /// ESP32-based and unrecognized devices integrate WiFi into the SoC and have no WINC firmware
    /// to query or flash, so the WiFi-firmware check is skipped for them.
    /// </summary>
    bool HasWincWifiModule { get; }

    /// <summary>
    /// Gets or sets whether the device's WiFi module firmware needs to be flashed —
    /// either because the reported version is below the minimum supported version or
    /// because the WiFi chip-info query failed. Only meaningful for USB-connected
    /// devices with a WINC1500 module (see <see cref="HasWincWifiModule"/>).
    /// </summary>
    bool IsWifiFirmwareOutdated { get; set; }

    /// <summary>
    /// Gets or sets the WiFi module firmware version reported by the device, or
    /// <c>"Unknown"</c> when the chip-info query could not be completed.
    /// </summary>
    string WifiFirmwareVersion { get; set; }
    string IpAddress { get; set; }
    /// <summary>
    /// Gets or sets the rate in Hz that the user or a profile set: the rate every start asks for.
    /// A start can run at less (<see cref="RunningStreamingFrequency"/>), but it does not change
    /// this value (#1254).
    /// </summary>
    int StreamingFrequency { get; set; }

    /// <summary>
    /// Gets the rate in Hz the device runs at: while it streams or logs, the rate its start sent,
    /// which is less than <see cref="StreamingFrequency"/> when the enabled channels cannot
    /// sustain that (#980); otherwise <see cref="StreamingFrequency"/>.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    int RunningStreamingFrequency { get; }

    /// <summary>
    /// Gets the highest rate in Hz <see cref="StreamingFrequency"/> will hold — the device's own
    /// advertised maximum, read from its capability document once it has described itself. The
    /// rate controls read their upper bound from here so they can never offer a rate the device
    /// would refuse, nor withhold one it supports.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    int MaxStreamingFrequency { get; }


    /// <summary>
    /// Gets the appropriate display identifier for this device based on connection type.
    /// Returns COM port for USB devices, IP address for WiFi devices.
    /// </summary>
    string DisplayIdentifier { get; }

    /// <summary>
    /// Gets the best available human-readable name for this device.
    /// Returns the user-defined friendly name when set, then the serial number,
    /// otherwise falls back to DisplayIdentifier.
    /// </summary>
    string DeviceDisplayName { get; }

    /// <summary>
    /// The short name the Live Graph legend shows (<see cref="DeviceLabels.For"/>): the friendly
    /// name, else the device type and the last four characters of the serial (issue #776). An
    /// implementation raises <c>PropertyChanged</c> for it when one of its parts changes.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    string ShortLabel { get; }

    /// <summary>
    /// <see cref="ShortLabel"/> and the connection, as the Device Logs picker shows it
    /// (<see cref="DeviceLabels.WithConnection"/>): "Nyquist 1 E898 · USB". Raised with
    /// <see cref="ShortLabel"/>.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    string PickerLabel { get; }

    /// <summary>
    /// Gets the device's user-defined friendly name (<c>friendly_device_name</c> in the
    /// protobuf message), or an empty string when none is set. Populated from the device's
    /// <c>SYSTem:SYSInfoPB?</c> info response, which Core requests once during connect — not
    /// available until shortly after the device connects.
    /// </summary>
    string FriendlyName { get; }

    /// <summary>
    /// Sets and persists a user-defined friendly name to the device's NVM. <see cref="FriendlyName"/>
    /// changes only when this ends without an exception.
    /// </summary>
    /// <param name="name">
    /// 1-31 printable ASCII characters (0x20-0x7E); cannot contain <c>"</c> or <c>\</c>.
    /// </param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> fails validation.</exception>
    /// <exception cref="Exception">The device is not connected, is busy, or did not take the name.</exception>
    Task SetFriendlyNameAsync(string name);

    /// <summary>
    /// The channels of the device. Core changes them on its own thread, and other threads read them
    /// with no lock. So a change assigns a new, complete list, and never changes the list in place.
    /// Read the property once and use that list.
    /// </summary>
    List<IChannel> DataChannels { get; set; }

    void InitializeStreaming();

    /// <summary>As <see cref="InitializeStreaming()"/>, and calls <paramref name="waitForOthers"/> when only the start command
    /// is left to send (<see cref="StartTogether"/>). If that returns true, it makes sure again that the device is free.</summary>
    void InitializeStreaming(Func<bool> waitForOthers)
    {
        waitForOthers();
        InitializeStreaming();
    }

    void StopStreaming();

    // Upstream's InitializeDeviceState was never called through this interface; the device wires
    // its protocol handler itself (AbstractStreamingDevice.InitializeProtocolHandler, #448).

    /// <summary>
    /// Sends a command to activate a channel on the streamingDevice
    /// </summary>
    void AddChannel(IChannel channel);

    /// <summary>
    /// Sends a command to deactivate a channel on the streamingDevice
    /// </summary>
    void RemoveChannel(IChannel channel);

    /// <summary>
    /// Enables multiple channels on the device with a single SCPI command per channel type.
    /// </summary>
    void AddChannels(IEnumerable<IChannel> channels);

    /// <summary>
    /// Disables all channels on the device.
    /// </summary>
    void RemoveAllChannels();

    /// <summary>
    /// Drives a digital output channel's state through the Core device (values >= 0.5 drive
    /// high). Non-digital channels are ignored. When the device is missing or disconnected the
    /// call logs and no-ops instead of throwing — it can originate from UI property setters
    /// racing a disconnect.
    /// </summary>
    void SetChannelOutputValue(IChannel channel, double value);

    /// <summary>
    /// Sets a digital channel's I/O direction through the Core device. Non-digital channels
    /// are ignored, and a missing or disconnected device logs and no-ops rather than throwing
    /// (same rationale as <see cref="SetChannelOutputValue"/>).
    /// </summary>
    void SetChannelDirection(IChannel channel, ChannelDirection direction);

    /// <summary>
    /// Starts or stops PWM output on a digital channel through the Core device. Enabling
    /// resends the channel's duty cycle and the device-wide frequency first (Core's
    /// documented duty → frequency → enable order), so the device always runs exactly what
    /// the UI shows. Non-digital channels are ignored, and a missing or disconnected device
    /// logs and no-ops rather than throwing (same rationale as
    /// <see cref="SetChannelOutputValue"/>).
    /// </summary>
    void SetChannelPwmEnabled(IChannel channel, bool enabled);

    /// <summary>
    /// Sets a digital channel's PWM duty cycle (1-100 percent) through the Core device;
    /// takes effect immediately while the channel's PWM output is enabled. Non-digital
    /// channels are ignored, and a missing or disconnected device logs and no-ops rather
    /// than throwing (same rationale as <see cref="SetChannelOutputValue"/>).
    /// </summary>
    void SetChannelPwmDutyCycle(IChannel channel, int dutyCyclePercent);

    /// <summary>
    /// Gets or sets the device-wide PWM frequency in hertz (6-50000, coerced). All PWM
    /// channels share one hardware timer, so there is exactly one frequency per device.
    /// Setting it commands the device immediately (a live change rescales every enabled
    /// PWM channel), and the value is also resent whenever a channel's PWM output is
    /// enabled.
    /// </summary>
    int PwmFrequencyHz { get; set; }

    /// <summary>
    /// The lowest PWM frequency, in hertz, that this device accepts. <see cref="PwmFrequencyHz"/>
    /// is held to it, and the channel drawer states it.
    /// </summary>
    /// <remarks>
    /// Core's <c>DaqifiStreamingDevice.PwmFrequencyFloorHz</c>: the floor the device advertises on
    /// firmware 3.9.0 and later, and <c>MinimumPwmFrequencyHz</c> (6 Hz) otherwise. Core 1.10.0 refuses
    /// a frequency below it (daqifi-core#963, issue #584).
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    int PwmFrequencyFloorHz { get; }

    /// <summary>
    /// The analog outputs of the board, in the order of their numbers. Empty for a board that has
    /// none, such as the Nyquist 1. They are not in <see cref="DataChannels"/>, because they give no
    /// samples to plot or record.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    IReadOnlyList<Daqifi.Core.Channel.IAnalogOutputChannel> AnalogOutputs => [];

    /// <summary>
    /// Sets the voltage of an analog output. Returns false, and logs why, when the device is not
    /// connected or refuses the voltage. True does not mean that the command has gone out: Core can
    /// hold it until another operation ends, and then updates
    /// <see cref="Daqifi.Core.Channel.IAnalogOutputChannel.OutputVoltage"/>.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    bool SetAnalogOutput(Daqifi.Core.Channel.IAnalogOutputChannel output, double voltage) => false;

    Task UpdateNetworkConfiguration();

    /// <summary>
    /// The WiFi settings that the device itself reports now, or <c>null</c> when they are not known.
    /// </summary>
    /// <remarks>
    /// <see cref="UpdateNetworkConfiguration"/> gets no answer: it completes also when the device
    /// refuses the settings. Firmware 3.9.1 refuses an apply for up to 30 s after another one, and
    /// keeps its old settings; its status reply gives the settings in use. Only a USB device can
    /// answer: an apply ends a WiFi connection.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    Task<ReportedNetworkSettings?> ReadNetworkSettingsAsync() => Task.FromResult<ReportedNetworkSettings?>(null);

    /// <summary>
    /// What the device's WiFi is doing now, as last read by <see cref="RefreshWifiLinkStateAsync"/>,
    /// or <c>null</c> when that is not known (issue #775).
    /// </summary>
    /// <remarks>
    /// The default is for test doubles and the bench rig, which have no WiFi to read.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    WifiLinkState? WifiLinkState => null;

    /// <summary>
    /// True while an SD card file operation (list, download, delete) or the start of a stream or log
    /// uses the connection. A read that can wait must wait then.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    bool IsConnectionBusy => false;

    /// <summary>
    /// Reads <see cref="WifiLinkState"/> from the device again. It never throws for a device that
    /// cannot answer; the state then becomes <c>null</c>.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    Task RefreshWifiLinkStateAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Whether Core lets SD file operations (list, download, delete) run over WiFi on this device:
    /// Core's <c>DeviceFeature.SdFileTransferOverWifi</c>, which needs firmware newer than 3.10.0
    /// (daqifi-core#1101, app #857). Says nothing about USB, where they always run.
    /// </summary>
    /// <remarks>
    /// The default is for test doubles and the bench rig, which have no Core device to ask.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    bool SupportsSdOverWifi => false;

    /// <summary>
    /// How many stream frames this device received while it streamed to the app, since it was made.
    /// Only a change of the value has a meaning: <see cref="StreamStallWatch"/> reads it to find a
    /// device that stopped sending data while its connection stays open (#1152).
    /// </summary>
    /// <remarks>
    /// The default is for test doubles and the bench rig, which never send a frame.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    long ReceivedStreamFrameCount => 0;

    /// <summary>
    /// The levels in the last stream frame that had them, outputs too. Null before the first one. A board sends them only
    /// while one of its digital channels is on.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    BoardLevels? StreamedLevels => null;

    /// <summary>
    /// The time of the frame in which this digital pin changed to the level that it has in <see cref="StreamedLevels"/>, or of
    /// the first frame of the stream. On the clock of the samples. Null without a frame.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    DateTime? StreamedLevelSince(int pin) => null;

    /// <summary>
    /// True when this device sends nothing although it must: a channel is on in this stream, an input or an output, and no
    /// frame came for 1 s (longer at a slow rate). A dead link takes commands without an error, so nobody knows if the board gets one now.
    /// After a stop it stays as it was at the stop.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    bool IsStreamSilent => false;

    /// <summary>
    /// Asks the board which level it drives on <paramref name="pin"/>. Null when it gives no clear answer. A board that
    /// streams or logs takes no question, so the caller waits for the end of that.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    Task<bool?> AskForLevelAsync(DigitalChannel pin) => Task.FromResult<bool?>(pin.IsDigitalOn);

    /// <summary>
    /// Downloads a file from the device's SD card over USB to a temporary file.
    /// </summary>
    /// <param name="fileName">
    /// The file's <see cref="Models.SdCardFile.RelativePath"/>, such as <c>P001/log_….bin</c> for a
    /// file in a bucket folder. Not its display name (#1085).
    /// </param>
    /// <param name="progress">Optional transfer progress.</param>
    /// <param name="ct">Cancels the download.</param>
    Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        IProgress<SdCardTransferProgress>? progress = null,
        CancellationToken ct = default);

    /// <summary>
    /// Deletes a file from the device's SD card.
    /// </summary>
    /// <param name="fileName">The file's <see cref="Models.SdCardFile.RelativePath"/>, as for a download.</param>
    /// <param name="ct">Cancels the delete.</param>
    Task DeleteSdCardFileAsync(string fileName, CancellationToken ct = default);

    /// <summary>
    /// Gets the device configuration that the SD card parser needs to read a log from this device:
    /// the channel counts, the timestamp clock, the identity, and the calibration, resolution, port
    /// range and internal scale of each analog channel. Returns <c>null</c> when no Core device is
    /// connected, or when the device reports no analog channels.
    /// </summary>
    SdCardDeviceConfiguration? GetSdCardParseConfiguration();
}
