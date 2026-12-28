using System.Text.Json;
using System.Text.Json.Serialization;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Per-device metadata captured at the start of a logging session.
/// Stores the configured sampling frequency and device identification so
/// that the session UI can display this information without re-deriving
/// it from sample timestamps.
/// </summary>
/// <remarks>
/// One row is created per (session, device) at logging start. Rows are
/// removed via cascade delete when the parent <see cref="LoggingSession"/>
/// is deleted.
/// </remarks>
public class SessionDeviceMetadata
{
    #region Properties
    /// <summary>
    /// Foreign key to the parent <see cref="LoggingSession"/>. Part of the composite primary key.
    /// </summary>
    public int LoggingSessionID { get; set; }

    /// <summary>
    /// Device serial number. Part of the composite primary key so that
    /// multi-device sessions get one row per device.
    /// </summary>
    public string DeviceSerialNo { get; set; }

    /// <summary>
    /// Friendly device name captured at log start (e.g., "Nyquist 1").
    /// </summary>
    public string DeviceName { get; set; }

    /// <summary>
    /// Configured sampling frequency in Hz at the time logging started.
    /// </summary>
    public int SamplingFrequencyHz { get; set; }

    /// <summary>
    /// The device's short label when the session started (<c>IStreamingDevice.ShortLabel</c>: the
    /// friendly name, else "Nyquist 1 E898"), so Logged Data names the device as the live screens
    /// did, also for a WiFi device, whose <see cref="DeviceName"/> is its host name (issue #836).
    /// An SD import stores it too when the app knows the device of the log (issue #1424), and a CSV
    /// import stores the label of the column header. Null for a session recorded before this column
    /// existed, and for an import from a device the app does not know; Logged Data then makes the label
    /// from the stored name and serial (<c>DeviceLabels.ForStored</c>).
    /// </summary>
    /// <remarks>Downstream addition (issue #836), no upstream counterpart.</remarks>
    public string? DeviceLabel { get; set; }

    /// <summary>
    /// The label Logged Data shows for this device: <see cref="DeviceLabel"/>, or for an older
    /// session the label made from the stored name and serial.
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string ShownLabel => string.IsNullOrWhiteSpace(DeviceLabel)
        ? Daqifi.Desktop.Device.DeviceLabels.ForStored(DeviceName, DeviceSerialNo)
        : DeviceLabel;

    /// <summary>
    /// The channels this device recorded, as JSON written by <see cref="SerializeChannels"/>: each
    /// channel's recorded name, its input ("AI5") and whether a scale expression was on when the
    /// session started. Null for a session recorded before this column existed, and for an import
    /// made before #1158. An import writes the channels it wrote rows for. An
    /// SD import takes the names from the app's record of the log (#1355), or else from the inputs.
    /// </summary>
    /// <remarks>
    /// Downstream addition (issue #805), no upstream counterpart. The samples store only the
    /// channel's name, so after a rename ("Light sensor") the CSV export could not say which input
    /// the column came from, or whether its values are volts.
    /// <para>
    /// Two forms. The first builds wrote a bare list. Since #938 it is an object with a
    /// <see cref="RecordedChannelList.Version"/>; see <see cref="ListsEveryDevice"/>.
    /// </para>
    /// </remarks>
    public string? Channels { get; set; }

    /// <summary>
    /// The <see cref="RecordedChannelList.Version"/> from which the session start writes a row for
    /// every device that records, a device with a blank serial too (#938). The first builds wrote no
    /// row for a blank-serial device, so their lists can leave one out.
    /// </summary>
    internal const int EVERY_DEVICE_VERSION = 2;

    /// <summary>
    /// Reads <see cref="Channels"/>. Empty when it is null or cannot be read: the export then labels
    /// the columns by name only, as it does for an older session.
    /// </summary>
    public IReadOnlyList<RecordedChannel> ReadChannels() => ReadList()?.Channels ?? [];

    /// <summary>
    /// True when <see cref="Channels"/> was written by a session start that writes a row for every
    /// device that records (<see cref="EVERY_DEVICE_VERSION"/>). Logged Data trusts the lists of a
    /// session only when this is true for each of them (#677, #938).
    /// </summary>
    public bool ListsEveryDevice() => ReadList()?.Version >= EVERY_DEVICE_VERSION;

    /// <summary>The text <see cref="Channels"/> stores for <paramref name="channels"/>.</summary>
    public static string SerializeChannels(IEnumerable<RecordedChannel> channels) =>
        JsonSerializer.Serialize(
            new RecordedChannelList(EVERY_DEVICE_VERSION, channels.ToList()),
            RecordedChannelJson.Default.RecordedChannelList);

    /// <summary>Reads either form of <see cref="Channels"/>; null when it is null or cannot be read.</summary>
    private RecordedChannelList? ReadList()
    {
        if (string.IsNullOrWhiteSpace(Channels))
        {
            return null;
        }

        try
        {
            // The bare list of the first builds is version 1.
            return Channels.TrimStart().StartsWith('[')
                ? new RecordedChannelList(1, JsonSerializer.Deserialize(Channels, RecordedChannelJson.Default.ListRecordedChannel))
                : JsonSerializer.Deserialize(Channels, RecordedChannelJson.Default.RecordedChannelList);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Navigation property to the parent session.
    /// </summary>
    public LoggingSession LoggingSession { get; set; }
    #endregion
}

/// <summary>One channel as a session recorded it; see <see cref="SessionDeviceMetadata.Channels"/>.</summary>
/// <param name="Name">The name the samples carry (<see cref="Daqifi.Desktop.Channel.IChannel.RecordedName"/>).</param>
/// <param name="Input">The input the channel reads, "AI5" or "DIO0".</param>
/// <param name="Scaled">True when a valid scale expression was on at the start, so the values are not volts.</param>
/// <param name="Unit">The unit of the scaled values, when the user gave one. Left out of the stored text when null, so
/// that text is the one of the versions before.</param>
public sealed record RecordedChannel(
    string Name, string Input, bool Scaled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Unit = null)
{
    /// <summary>The analog unit when the source states none: the app records analog values in volts.</summary>
    public const string VOLTS = "V";

    /// <summary>The unit of a digital channel, whose values are 0 or 1.</summary>
    public const string DIGITAL_UNIT = "0/1";

    /// <summary>
    /// The unit of a channel's recorded values, which the CSV export header and the Logged Data
    /// statistics both show (issues #805, #862). <see cref="DIGITAL_UNIT"/> for digital. For analog,
    /// <paramref name="analogUnit"/>, or <see cref="VOLTS"/> when that is null: a source names a unit
    /// when its analog values are not volts, as raw ADC counts from an uncalibrated SD import are.
    /// For an analog channel whose scale expression was on, the unit that the user gave, or null: the expression can
    /// make anything of volts (°C, psi, %), and the app does not know what. With no <paramref name="record"/> (an
    /// older session, or an import) the values are taken as volts, as the Logged Data plot takes them.
    /// Null too for an analog channel with no <paramref name="record"/> when
    /// <paramref name="deviceListsChannels"/>: the session lists its device's channels and this name
    /// is not in the list, so the app does not know whether its values are volts (#1003).
    /// </summary>
    public static string? UnitOf(
        ChannelType type, RecordedChannel? record, string? analogUnit, bool deviceListsChannels = false) => type switch
    {
        ChannelType.Digital => DIGITAL_UNIT,
        ChannelType.Analog when record is null && deviceListsChannels => null,
        ChannelType.Analog when record?.Scaled != true =>
            string.IsNullOrWhiteSpace(analogUnit) ? VOLTS : analogUnit,
        ChannelType.Analog => record.Unit,
        _ => null
    };
}

/// <summary>The form <see cref="SessionDeviceMetadata.Channels"/> stores since #938.</summary>
/// <param name="Version">
/// 1 for the bare list of the first builds; <see cref="SessionDeviceMetadata.EVERY_DEVICE_VERSION"/>
/// when the session start wrote a row for every device that records.
/// </param>
/// <param name="Channels">The device's channels.</param>
public sealed record RecordedChannelList(int Version, List<RecordedChannel>? Channels);

/// <summary>Source-generated JSON for <see cref="SessionDeviceMetadata.Channels"/>, so the iOS head's trimmer has nothing to warn about.</summary>
[JsonSerializable(typeof(List<RecordedChannel>))]
[JsonSerializable(typeof(RecordedChannelList))]
internal sealed partial class RecordedChannelJson : JsonSerializerContext;
