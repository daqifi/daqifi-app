using System.Globalization;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Exporter.Research;

/// <summary>One channel of a <see cref="ResearchTable"/>.</summary>
/// <param name="Key">Its key in the samples of the recording.</param>
/// <param name="Name">The name the user gave it, or its input.</param>
/// <param name="Input">The input of the board, "AI5". Null when the recording does not say it.</param>
/// <param name="Unit">Null for a digital channel, and when the app does not know the unit.</param>
internal sealed record ResearchChannel(string Key, string Name, string? Input, string? Unit, bool IsDigital)
{
    /// <summary>"analog" or "digital", as the files say it.</summary>
    public string Kind => IsDigital ? "digital" : "analog";
}

/// <summary>The channels that share their times: those of one device.</summary>
/// <param name="Label">The short name of the device, which no other device of the recording has.</param>
/// <param name="RateHz">
/// How many rows a second the file has: the rate that was set when the recording started, divided by the samples of an
/// average. Null when the recording does not say it. A program that reads the file calculates frequencies with it.
/// </param>
internal sealed record ResearchTable(string Label, string Serial, double? RateHz, IReadOnlyList<ResearchChannel> Channels);

/// <summary>What a data file says about a recording. Each format puts it where its programs look for it.</summary>
internal sealed class ResearchRecording
{
    private ResearchRecording(string name, IReadOnlyList<ResearchTable> tables)
    {
        Name = name;
        Tables = tables;
    }

    public string Name { get; }

    /// <summary>The devices, in the order of the columns of the CSV export. At least one.</summary>
    public IReadOnlyList<ResearchTable> Tables { get; }

    /// <summary>The clock reading of the first sample, which is zero in the time of every device.</summary>
    public long StartTicks { get; private init; }

    /// <summary>Null when the board did not know the time.</summary>
    public TimeSpan? UtcOffset { get; private init; }

    /// <summary>The program and the version that wrote the file.</summary>
    public static string WrittenBy => $"DAQiFi {AppVersion.Semantic}";

    /// <summary>What the user of the data must know: averages, gaps, an import that did not finish. Null when there is nothing.</summary>
    public string? Note { get; private init; }

    /// <summary>ISO 8601 with all the digits of the recording, and with the UTC offset when it is known.</summary>
    public string? StartText => Time(StartTicks);

    public static ResearchRecording Read(LoggingSessionSampleSource source, LoggingSession session, TimeZoneInfo localZone, int window)
    {
        var metadata = source.LoadDeviceMetadata()
            .GroupBy(m => m.DeviceSerialNo ?? string.Empty, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var devices = source.Channels.GroupBy(c => (c.DeviceName, Serial: c.DeviceSerialNumber ?? string.Empty)).ToList();
        var labels = DeviceLabels.Together([.. devices.Select(d => (Label(d.Key.DeviceName, d.Key.Serial), (string?)d.Key.Serial))]);

        var tables = devices.Zip(labels, (device, label) =>
        {
            var stored = metadata.GetValueOrDefault(device.Key.Serial);
            var records = stored?.ReadChannels() ?? [];
            return new ResearchTable(label, device.Key.Serial, stored?.SamplingFrequencyHz is > 0 and var rate ? (double)rate / Math.Max(1, window) : null,
            [
                .. device.Select(c =>
                {
                    var record = records.FirstOrDefault(r => string.Equals(r.Name, c.ChannelName, StringComparison.Ordinal));
                    var digital = c.ChannelType == ChannelType.Digital;
                    return new ResearchChannel(c.Key, c.ChannelName, string.IsNullOrEmpty(record?.Input) ? null : record.Input,
                        digital ? null : RecordedChannel.UnitOf(c.ChannelType, record, source.ValueUnit, records.Count > 0), digital);
                }),
            ]);
        }).ToList();

        var start = source.FirstTimestampTicks() ?? 0;
        return new ResearchRecording(session.Name, tables)
        {
            StartTicks = start,
            // A board without a clock counts from the year 1.
            UtcOffset = start > TimeSpan.TicksPerDay * 366 ? source.UtcOffsetAtStart(localZone) : null,
            Note = NoteOn(session, window),
        };

        string Label(string name, string serial)
        {
            var stored = metadata.GetValueOrDefault(serial);
            return string.IsNullOrWhiteSpace(stored?.DeviceLabel)
                ? DeviceLabels.ForStored(string.IsNullOrEmpty(name) ? stored?.DeviceName : name, serial)
                : stored.DeviceLabel;
        }
    }

    /// <summary>As <see cref="StartText"/>, for another clock reading of the recording.</summary>
    public string? Time(long ticks)
    {
        if (ticks < 0 || ticks > DateTime.MaxValue.Ticks) { return null; }

        var text = new DateTime(ticks).ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);
        return UtcOffset is { } offset ? $"{text}{(offset < TimeSpan.Zero ? '-' : '+')}{offset.Duration():hh\\:mm}" : text;
    }

    /// <summary>The time in a file: seconds since the first sample of the recording.</summary>
    public double Seconds(long ticks) => (double)(ticks - StartTicks) / TimeSpan.TicksPerSecond;

    private static string? NoteOn(LoggingSession session, int window)
    {
        var notes = new List<string>();
        if (window > 1)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture, $"Each value is the average of {window} samples, at the time of the last one."));
        }

        if (session.HasGaps) { notes.Add(session.GapsTooltip); }
        if (session.ImportNote is { } note) { notes.Add(note); }
        return notes.Count == 0 ? null : string.Join(" ", notes);
    }
}

/// <summary>
/// Names for the parts of a file, each used once: a name that is taken gets " (2)" or "_2" as the format allows.
/// </summary>
/// <param name="clean">Makes a name that the format can have out of any text.</param>
internal sealed class UniqueNames(Func<string, string> clean, string suffixFormat, StringComparer comparer)
{
    private readonly HashSet<string> _used = new(comparer);

    public string Next(string text)
    {
        var name = clean(text);
        var unique = name;
        for (var n = 2; !_used.Add(unique); n++) { unique = name + string.Format(CultureInfo.InvariantCulture, suffixFormat, n); }

        return unique;
    }
}
