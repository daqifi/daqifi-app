namespace Daqifi.Desktop.Device;

public class DeviceMessage
{
    public int LoggingSessionID { get; set; }
    public long TimestampTicks { get; init; }
    public long AppTicks { get; init; }
    public string DeviceName { get; set; }
    /// <summary>The device's short label (<see cref="IStreamingDevice.ShortLabel"/>), which the Log Summary shows (#816).</summary>
    public string? DeviceLabel { get; init; }
    // The sending device's known serial, the same one its channel samples carry (#955). Not the
    // frame's DeviceSn, which streaming frames leave out. Downstream divergence.
    public string DeviceSerialNo { get; set; }

    public string DeviceVersion { get; set; }

    public int DeviceStatus { get; set; }
    public int PowerStatus { get; set; }
    public int BatteryStatus { get; set; }
    public int TempStatus { get; set; }
    public bool Rollover { get; set; }

    // The live path's loss counters (#334), each counted since the device's previous message, so a
    // sum over the messages of a window is that window's figure. Not stored: DatabaseLogger ignores
    // device messages. Downstream additions.

    /// <summary>Gaps Core found in the device's stream: times the device sent no frames.</summary>
    public int StreamGaps { get; init; }

    /// <summary>The length of those gaps, in ticks (Core's device-clock interval across each).</summary>
    public long StreamGapTicks { get; init; }

    /// <summary>Analog readings refused because they were not finite (NaN or infinity, #295).</summary>
    public int RefusedReadings { get; init; }

}