// Avalonia-only: no upstream counterpart, so no @port marker.

using System.Globalization;
using Daqifi.Core.Device;
using Daqifi.Core.Export;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Exporter;

/// <summary>
/// The header row of a session's CSV export: <c>Local time (UTC-07:00)</c>, <c>AI0 (V)</c>,
/// <c>Light sensor [AI5] (V)</c>, <c>DIO0 (0/1)</c>, and with two or more devices
/// <c>Nyquist 1 E898 · AI0 (V)</c> (issue #805).
/// </summary>
/// <remarks>
/// <para>Core's <see cref="CsvExporter"/> heads each column with <see cref="ChannelDescriptor.Key"/>,
/// <c>Nq1:9090539562006014104:AI0</c>: the part number, the serial in decimal and the channel name,
/// with no unit. That key still joins every value to its column; only the text above the column
/// changes, and <see cref="HeaderSkippingWriter"/> puts this row in place of Core's.</para>
/// <para>Nothing reads the old header back: no import path parses an exported CSV.</para>
/// </remarks>
internal static class CsvColumnHeaders
{
    /// <summary>Between the device label and the channel, as the Device Logs picker writes it.</summary>
    private const string DeviceSeparator = " · ";

    /// <summary>The analog unit when the source states none: the app records analog values in volts.</summary>
    private const string Volts = "V";

    /// <summary>
    /// The whole header row, escaped for <paramref name="delimiter"/>, without the line break.
    /// <paramref name="analogUnit"/> is the source's <see cref="ISampleSource.ValueUnit"/>.
    /// </summary>
    public static string Row(
        IReadOnlyList<ChannelDescriptor> channels,
        IEnumerable<SessionDeviceMetadata> metadata,
        string? analogUnit,
        bool relativeTime,
        DateTime sessionStart,
        TimeZoneInfo zone,
        char delimiter) =>
        string.Join(delimiter, Channels(channels, metadata, analogUnit)
            .Prepend(Time(relativeTime, sessionStart, zone))
            .Select(header => Escape(header, delimiter)));

    /// <summary>
    /// The time column's header. Relative time keeps Core's <c>Relative Time (s)</c>. Absolute time
    /// is written as local wall-clock time with no offset, so the header names the offset:
    /// <c>Local time (UTC-07:00)</c>, taken at <paramref name="sessionStart"/>. A session that runs
    /// across a daylight-saving change keeps the offset it started with.
    /// </summary>
    public static string Time(bool relativeTime, DateTime sessionStart, TimeZoneInfo zone)
    {
        if (relativeTime)
        {
            return "Relative Time (s)";
        }

        var offset = zone.GetUtcOffset(DateTime.SpecifyKind(sessionStart, DateTimeKind.Unspecified));
        return string.Create(
            CultureInfo.InvariantCulture,
            $@"Local time (UTC{(offset < TimeSpan.Zero ? '-' : '+')}{offset.Duration():hh\:mm})");
    }

    /// <summary>
    /// One header per channel, in the order of <paramref name="channels"/>. The device label is there
    /// only when the channels come from two or more devices.
    /// </summary>
    public static List<string> Channels(
        IReadOnlyList<ChannelDescriptor> channels, IEnumerable<SessionDeviceMetadata> metadata, string? analogUnit)
    {
        var recorded = metadata
            .GroupBy(m => m.DeviceSerialNo ?? string.Empty, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().ReadChannels(), StringComparer.Ordinal);
        var deviceLabels = DeviceLabelsFor(channels);

        var headers = new List<string>(channels.Count);
        foreach (var channel in channels)
        {
            var record = recorded.TryGetValue(channel.DeviceSerialNumber, out var list)
                ? list.FirstOrDefault(r => string.Equals(r.Name, channel.ChannelName, StringComparison.Ordinal))
                : null;
            deviceLabels.TryGetValue((channel.DeviceName, channel.DeviceSerialNumber), out var device);
            headers.Add(Channel(channel, record, device, analogUnit));
        }

        return headers;
    }

    /// <summary>
    /// One channel's header: the name, the input in brackets when the name is not the input, the
    /// unit, and <paramref name="deviceLabel"/> in front when there is one.
    /// </summary>
    /// <remarks>
    /// The unit is <paramref name="analogUnit"/> for analog, or <c>V</c> when that is null, and
    /// <c>0/1</c> for digital. The source names a unit when its analog values are not volts: raw ADC
    /// counts from an uncalibrated SD import, for one, must never read as volts. An analog channel whose scale
    /// expression was on gets no unit: the expression can make anything of volts (°C, psi, %), and
    /// the app does not know what. With no <paramref name="record"/> (an older session, or an
    /// import), the input is not known and the values are taken as volts, as the Logged Data plot
    /// takes them.
    /// </remarks>
    public static string Channel(
        ChannelDescriptor channel, RecordedChannel? record, string? deviceLabel, string? analogUnit)
    {
        var name = channel.ChannelName;
        var input = record?.Input;
        var text = string.IsNullOrEmpty(input)
                   || string.Equals(name, input, StringComparison.Ordinal)
                   // A duplicate name already carries its input: "Temp (AI3)" (LoggingManager.FixRecordedNames).
                   || name.EndsWith($"({input})", StringComparison.Ordinal)
            ? name
            : $"{name} [{input}]";

        var unit = channel.ChannelType switch
        {
            ChannelType.Digital => "0/1",
            ChannelType.Analog when record?.Scaled != true =>
                string.IsNullOrWhiteSpace(analogUnit) ? Volts : analogUnit,
            _ => null
        };
        if (unit != null)
        {
            text = $"{text} ({unit})";
        }

        return deviceLabel == null ? text : deviceLabel + DeviceSeparator + text;
    }

    /// <summary>
    /// The short label of each device, or an empty map when all the channels are from one device.
    /// The label is the one the live graph legend uses (<see cref="DeviceLabels.Compose"/>) made from
    /// the stored part number and serial: "Nyquist 1 E898". Two devices with the same label get
    /// their full serial after it, so no two devices share a header.
    /// </summary>
    private static Dictionary<(string, string), string> DeviceLabelsFor(IReadOnlyList<ChannelDescriptor> channels)
    {
        var devices = channels.Select(c => (c.DeviceName, c.DeviceSerialNumber)).Distinct().ToList();
        if (devices.Count < 2)
        {
            return [];
        }

        var labels = devices.ToDictionary(d => d, d => DeviceLabel(d.DeviceName, d.DeviceSerialNumber));
        var repeated = labels.Values.GroupBy(l => l, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var device in devices.Where(d => repeated.Contains(labels[d])))
        {
            labels[device] = $"{labels[device]} ({DeviceSerials.ToDisplay(device.DeviceSerialNumber)})";
        }

        return labels;
    }

    /// <summary>
    /// The short label of a stored device: the family name of its part number ("Nq1" is
    /// "Nyquist 1") and the last four characters of its serial in hex.
    /// </summary>
    public static string DeviceLabel(string deviceName, string serial)
    {
        var typeName = DeviceLabels.TypeName(DeviceTypeDetector.DetectFromPartNumber(deviceName));
        var label = DeviceLabels.Compose(null, typeName ?? deviceName, serial);
        return label.Length > 0 ? label : "Device";
    }

    /// <summary>
    /// Escapes one header the way Core escapes its own: a leading <c>=</c>, <c>+</c>, <c>-</c> or
    /// <c>@</c> (after any white space) gets a <c>'</c> in front so a spreadsheet does not run it as a
    /// formula, and a header with the delimiter, a quote, a line break, or white space at either end
    /// is quoted (RFC 4180).
    /// </summary>
    public static string Escape(string value, char delimiter)
    {
        var first = value.AsSpan().TrimStart();
        if (first.Length > 0 && "=+-@".Contains(first[0]))
        {
            value = "'" + value;
        }

        var mustQuote = value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
                        || value.AsSpan().IndexOfAny([delimiter, '"', '\r', '\n']) >= 0;
        return mustQuote ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}
