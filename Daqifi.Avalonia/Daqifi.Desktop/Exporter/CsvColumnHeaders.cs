// Avalonia-only: no upstream counterpart, so no @port marker.

using System.Text.RegularExpressions;
using Daqifi.Core.Device;
using Daqifi.Core.Export;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;

namespace Daqifi.Desktop.Exporter;

/// <summary>
/// The channel headers of a session's CSV export: <c>AI0 (V)</c>, <c>Light sensor [AI5] (V)</c>,
/// <c>DIO0 (0/1)</c>, and with two or more devices <c>Nyquist 1 E898 · AI0 (V)</c> (issue #805).
/// </summary>
/// <remarks>
/// <para>Core's <see cref="CsvExporter"/> heads each column with <see cref="ChannelDescriptor.Key"/>,
/// <c>Nq1:9090539562006014104:AI0</c>: the part number, the serial in decimal and the channel name,
/// with no unit. That key still joins every value to its column; only the text above the column
/// changes. <see cref="For"/> gives Core this text through <see cref="CsvExportOptions.ColumnHeader"/>,
/// and Core escapes it as it escapes its own headers.</para>
/// <para>The time column keeps Core's header: <c>Time</c>, or <c>Relative Time (s)</c>. Each absolute
/// time carries its own UTC offset (<see cref="CsvExportOptions.TimeZone"/>), so every row of the file
/// says which zone it uses, and the header does not have to.</para>
/// <para>IMPORT SD LOG reads these headers back (<c>CsvExportFile</c>, issue #1125): a change here
/// must keep that reader in step.</para>
/// </remarks>
internal static class CsvColumnHeaders
{
    /// <summary>Between the device label and the channel, as the Device Logs picker writes it.</summary>
    internal const string DeviceSeparator = " · ";

    /// <summary>
    /// The dot of a <see cref="DeviceSeparator"/> that is part of a name. Where the import would take
    /// it for the one after a device label, a word joiner (U+2060) is written in front of the dot. It
    /// has no width, so the name looks the same in a spreadsheet. A name that has word joiners there
    /// gets one more, so that the import can always take one away and has the name again.
    /// </summary>
    private static readonly Regex DotInName = new(@"(?<= )(\u2060*)·(?= |\z)", RegexOptions.CultureInvariant);

    private static readonly Regex MarkedDotInName = new(@"(?<= )\u2060(\u2060*)·(?= |\z)", RegexOptions.CultureInvariant);

    /// <summary>Undoes <see cref="WriteSeparatorInName"/> in a name that the import read.</summary>
    internal static string ReadSeparatorInName(string name) => MarkedDotInName.Replace(name, "$1·");

    private static string WriteSeparatorInName(string name) => DotInName.Replace(name, "\u2060$1·");

    /// <summary>
    /// The <see cref="CsvExportOptions.ColumnHeader"/> function: the header of each of
    /// <paramref name="channels"/>, found by its <see cref="ChannelDescriptor.Key"/>.
    /// <paramref name="analogUnit"/> is the source's <see cref="ISampleSource.ValueUnit"/>.
    /// </summary>
    /// <remarks>
    /// The headers are made once, from all the channels together, because the device label is there
    /// only when the channels come from two or more devices. Core refuses two channels with one key
    /// before it asks for a header. A channel that is not in <paramref name="channels"/> gets Core's
    /// own header.
    /// </remarks>
    public static Func<ChannelDescriptor, string?, string?> For(
        IReadOnlyList<ChannelDescriptor> channels,
        IEnumerable<SessionDeviceMetadata> metadata,
        string? analogUnit)
    {
        var headers = Channels(channels, metadata, analogUnit);
        var byKey = new Dictionary<string, string>(channels.Count, StringComparer.Ordinal);
        for (var i = 0; i < channels.Count; i++)
        {
            byKey.TryAdd(channels[i].Key, headers[i]);
        }

        return (channel, _) => byKey.GetValueOrDefault(channel.Key);
    }

    /// <summary>
    /// One header per channel, in the order of <paramref name="channels"/>. The device label is there
    /// only when the channels come from two or more devices.
    /// </summary>
    public static List<string> Channels(
        IReadOnlyList<ChannelDescriptor> channels, IEnumerable<SessionDeviceMetadata> metadata, string? analogUnit)
    {
        var bySerial = metadata
            .GroupBy(m => m.DeviceSerialNo ?? string.Empty, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var recorded = bySerial.ToDictionary(e => e.Key, e => e.Value.ReadChannels(), StringComparer.Ordinal);
        var deviceLabels = DeviceLabelsFor(channels, bySerial);

        var headers = new List<string>(channels.Count);
        foreach (var channel in channels)
        {
            var record = recorded.TryGetValue(channel.DeviceSerialNumber, out var list)
                ? list.FirstOrDefault(r => string.Equals(r.Name, channel.ChannelName, StringComparison.Ordinal))
                : null;
            deviceLabels.TryGetValue((channel.DeviceName, channel.DeviceSerialNumber), out var device);
            headers.Add(Channel(channel, record, device, analogUnit, deviceListsChannels: list is { Count: > 0 }));
        }

        // One device with the channels "Tank A · Temp" and "Tank B · Temp" is not two devices.
        return deviceLabels.Count == 0 && (CsvExportFile.NameSeveralDevices(headers) || headers.Exists(MarkedDotInName.IsMatch))
            ? headers.ConvertAll(WriteSeparatorInName)
            : headers;
    }

    /// <summary>
    /// One channel's header: the name, the input in brackets when the name is not the input, the
    /// unit, and <paramref name="deviceLabel"/> in front when there is one.
    /// </summary>
    /// <remarks>
    /// The unit is <see cref="RecordedChannel.UnitOf"/>, the rule the Logged Data statistics use
    /// too. Raw ADC counts from an uncalibrated SD import, for one, must never read as volts. With
    /// no <paramref name="record"/> (an older session, or an import), the input is not known.
    /// <paramref name="deviceListsChannels"/> says that the session lists the device's channels, so a
    /// missing <paramref name="record"/> means an unknown unit, not volts (#1003).
    /// </remarks>
    public static string Channel(
        ChannelDescriptor channel, RecordedChannel? record, string? deviceLabel, string? analogUnit,
        bool deviceListsChannels = false)
    {
        var name = channel.ChannelName;
        var input = record?.Input;
        var text = string.IsNullOrEmpty(input)
                   || string.Equals(name, input, StringComparison.Ordinal)
                   // A duplicate name already carries its input: "Temp (AI3)" (LoggingManager.FixRecordedNames).
                   || name.EndsWith($"({input})", StringComparison.Ordinal)
            ? name
            : $"{name} [{input}]";

        var unit = RecordedChannel.UnitOf(channel.ChannelType, record, analogUnit, deviceListsChannels);
        if (unit != null)
        {
            text = $"{text} ({unit})";
        }

        if (deviceLabel == null)
        {
            return text;
        }

        // Only the first separator ends the device label, so the ones in the name need no mark.
        return WriteSeparatorInName(deviceLabel) + DeviceSeparator + (MarkedDotInName.IsMatch(text) ? WriteSeparatorInName(text) : text);
    }

    /// <summary>
    /// The short label of each device, or an empty map when all the channels are from one device.
    /// The label is the one Logged Data shows: the label that the session stored, which is the
    /// friendly name of a renamed board, else one made from the stored part number and serial
    /// (<see cref="DeviceLabels.ForStored"/>): "Nyquist 1 E898". No two devices share a
    /// header (<see cref="DeviceLabels.Together"/>).
    /// <para>A recorded sample of a device with a serial stores no device name since #994, so the
    /// name then comes from the session's <paramref name="metadata"/> row for that serial.</para>
    /// </summary>
    private static Dictionary<(string, string), string> DeviceLabelsFor(
        IReadOnlyList<ChannelDescriptor> channels, Dictionary<string, SessionDeviceMetadata> metadata)
    {
        var devices = channels.Select(c => (c.DeviceName, c.DeviceSerialNumber)).Distinct().ToList();
        if (devices.Count < 2)
        {
            return [];
        }

        // Compared as the import reads them: Core writes "@Rig" as "'@Rig", so the file does not tell
        // it from a device whose name is "'@Rig".
        var labels = DeviceLabels.Together([.. devices.Select(d => (OwnLabel(d), (string?)d.DeviceSerialNumber))], CsvExportFile.Unescape);
        return devices.Zip(labels).ToDictionary(pair => pair.First, pair => pair.Second);

        string OwnLabel((string DeviceName, string DeviceSerialNumber) device)
        {
            var stored = metadata.GetValueOrDefault(device.DeviceSerialNumber ?? string.Empty);
            return string.IsNullOrWhiteSpace(stored?.DeviceLabel)
                ? DeviceLabels.ForStored(
                    string.IsNullOrEmpty(device.DeviceName) ? stored?.DeviceName : device.DeviceName, device.DeviceSerialNumber)
                : stored.DeviceLabel;
        }
    }
}
