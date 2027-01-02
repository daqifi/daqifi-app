using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Loggers;

/// <summary>
/// Reads a CSV file that the Export of this app or DAQiFi Live wrote, so that IMPORT SD LOG can import it as a
/// session (issue #1125). Before, the app gave every picked file to the SD card parser, which
/// skipped every row of an export and said "Incomplete Recording".
/// </summary>
/// <remarks>
/// <para>The layout is the one Core's <c>CsvExporter</c> writes with the headers of
/// <see cref="CsvColumnHeaders"/>: a <c>Time</c> or <c>Relative Time (s)</c> column, then one column
/// per channel, <c>AI0 (V)</c>, <c>Light sensor [AI5] (V)</c>, <c>DIO0 (0/1)</c>, and with two or more
/// devices <c>Nyquist 1 E898 · AI0 (V)</c>. The delimiter is the user's setting, a comma or a
/// semicolon. An absolute time is ISO 8601 with its UTC offset, a relative time is seconds since the
/// first row, and a time out of range is <c>INVALID(ticks)</c>. An empty cell is a channel with no
/// reading at that time.</para>
/// <para>DAQiFi Live (live.daqifi.com) writes <c>time_s</c>, <c>AI0 Pump (V)</c>, <c>DIO0 Door</c>, always with commas,
/// and puts the start of the recording in the name of the file (<c>src/data/csv.ts</c> of daqifi-live).</para>
/// <para>A firmware SD card CSV starts with <c>#</c> comment lines or <c>ain0_ts</c>, so the two
/// layouts cannot be confused.</para>
/// </remarks>
internal sealed class CsvExportFile
{
    /// <summary>Core's header of an absolute time column.</summary>
    internal const string AbsoluteTimeHeader = "Time";

    /// <summary>Core's header of a relative time column.</summary>
    internal const string RelativeTimeHeader = "Relative Time (s)";

    /// <summary>The units <see cref="CsvColumnHeaders"/> writes after a channel name.</summary>
    private static readonly string[] KnownUnits =
        [RecordedChannel.VOLTS, RecordedChannel.DIGITAL_UNIT, LoggingSessionSampleSource.RAW_COUNTS_UNIT];

    /// <summary>The input after a renamed channel: <c>Light sensor [AI5]</c>.</summary>
    private static readonly Regex InputSuffix = new(@"^(?<name>.+) \[(?<input>[^\[\]]+)\]$", RegexOptions.CultureInvariant);

    /// <summary>
    /// An input with no brackets: the name itself (<c>AI0</c>, the export writes no input when the name
    /// is the input), or the input at the end of a repeated name (<c>Temp (AI3)</c>).
    /// </summary>
    private static readonly Regex InputInName = new(
        @"^(?<input>[A-Za-z]+[0-9]+)$|^.+ \((?<input>[A-Za-z]+[0-9]+)\)$", RegexOptions.CultureInvariant);

    /// <summary>The unit of scaled values: <c>Oven [AI3] (°C)</c>, <c>AI3 (°C)</c> or <c>Temp (AI3) (°C)</c>.</summary>
    private static readonly Regex UserUnit = new(
        @"^(?:.+ \[[A-Za-z]+[0-9]+\]|[A-Za-z]+[0-9]+|.+ \([A-Za-z]+[0-9]+\)) \((?<unit>[^()\[\]]{1,12})\)$", RegexOptions.CultureInvariant);

    /// <summary>The time header of DAQiFi Live: seconds since the first sample.</summary>
    private static readonly Regex LiveTimeHeader = new("^time_s(?: simulated)?$", RegexOptions.CultureInvariant);

    /// <summary>A channel header of DAQiFi Live: the input, the label of the user, and the unit of an analog input.</summary>
    private static readonly Regex LiveChannel = new(
        @"^(?:(?<input>AI[0-9]+)(?: (?<label>.+))? \(V\)|(?<input>DIO[0-9]+)(?: (?<label>.+))?)$", RegexOptions.CultureInvariant);

    /// <summary>The start in the name of a file of DAQiFi Live: <c>daqifi-2026-12-24-16-21-34-0700-1000Hz-…</c>.</summary>
    private static readonly Regex LiveFileName = new(
        "^daqifi-(?:simulated-)?(?<start>[0-9]{4}(?:-[0-9]{2}){5})(?<offset>[+-][0-9]{2})(?<minutes>[0-9]{2})-", RegexOptions.CultureInvariant);

    /// <summary>What the recording lacks, in the name of a file of DAQiFi Live: <c>…-missing3-damaged1-incomplete2</c>.</summary>
    private static readonly Regex LiveLosses = new(
        "-missing(?<missing>[0-9]+)(?:-damaged(?<damaged>[0-9]+))?(?:-incomplete(?<incomplete>[0-9]+))?(?: ?\\([0-9]+\\))?\\.csv$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>One channel column of the file.</summary>
    /// <param name="Device">The device label in front of the header, or <c>null</c> for a file of one device.</param>
    /// <param name="Name">The channel name the samples carry.</param>
    /// <param name="Input">The input of the channel ("AI5"), or empty when the header does not say it.</param>
    /// <param name="Type">Digital for a <c>(0/1)</c> column, otherwise analog.</param>
    /// <param name="Unit">The unit in the header, or <c>null</c> when it states none (a scaled channel).</param>
    /// <param name="HasUserUnit">The user gave the unit, for the values of a scale expression.</param>
    internal sealed record Column(string? Device, string Name, string Input, ChannelType Type, string? Unit, bool HasUserUnit = false);

    private CsvExportFile(char delimiter, bool relativeTime, IReadOnlyList<Column> columns, bool isLive = false)
    {
        IsLive = isLive;
        Delimiter = delimiter;
        RelativeTime = relativeTime;
        Columns = columns;
    }

    /// <summary>Whether DAQiFi Live wrote the file.</summary>
    public bool IsLive { get; }

    /// <summary>The delimiter of the file.</summary>
    public char Delimiter { get; }

    /// <summary>Whether the time column holds seconds since the first row rather than an instant.</summary>
    public bool RelativeTime { get; }

    /// <summary>The channel columns, in the order of the file.</summary>
    public IReadOnlyList<Column> Columns { get; }

    /// <summary>
    /// The header of the file at <paramref name="path"/>, or <c>null</c> when the file is not an
    /// export of this app. Reads the first line only, and at most <see cref="MaxHeaderLength"/>
    /// characters of it, so a binary log with no line break is not read whole.
    /// </summary>
    public static CsvExportFile? TryOpen(string path)
    {
        using var reader = new StreamReader(path, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[MaxHeaderLength];
        var length = reader.ReadBlock(buffer, 0, buffer.Length);
        var end = Array.IndexOf(buffer, '\n', 0, length);
        if (end < 0 && length == buffer.Length)
        {
            return null;
        }

        return FromHeader(new string(buffer, 0, end < 0 ? length : end).TrimEnd('\r'));
    }

    /// <summary>The longest header line <see cref="TryOpen"/> reads.</summary>
    internal const int MaxHeaderLength = 64 * 1024;

    /// <summary>The header in <paramref name="line"/>, or <c>null</c> when it is not the header of an export.</summary>
    internal static CsvExportFile? FromHeader(string? line)
    {
        if (line == null)
        {
            return null;
        }

        if (line.StartsWith("time_s", StringComparison.Ordinal))
        {
            return FromLiveHeader(line);
        }

        var relative = line.StartsWith(RelativeTimeHeader, StringComparison.Ordinal);
        var timeHeader = relative ? RelativeTimeHeader : AbsoluteTimeHeader;
        if (line.Length <= timeHeader.Length
            || !line.StartsWith(timeHeader, StringComparison.Ordinal)
            || line[timeHeader.Length] is not (',' or ';'))
        {
            return null;
        }

        var delimiter = line[timeHeader.Length];
        var headers = Split(line, delimiter);
        if (headers is not { Count: > 1 })
        {
            return null;
        }

        var labels = headers.Skip(1).Select(Unescape).ToList();

        var multiDevice = NameSeveralDevices(labels);
        var columns = new List<Column>(labels.Count);
        foreach (var label in labels)
        {
            var split = multiDevice ? label.Split(CsvColumnHeaders.DeviceSeparator, 2) : [label];
            columns.Add(ParseColumn(
                multiDevice ? CsvColumnHeaders.ReadSeparatorInName(split[0]) : null,
                CsvColumnHeaders.ReadSeparatorInName(split[^1])));
        }

        return new CsvExportFile(delimiter, relative, KeepNamesApart(columns));
    }

    private static CsvExportFile? FromLiveHeader(string line)
    {
        if (Split(line, ',') is not { Count: > 1 } headers || !LiveTimeHeader.IsMatch(headers[0]))
        {
            return null;
        }

        var columns = new List<Column>(headers.Count - 1);
        foreach (var header in headers.Skip(1))
        {
            if (LiveChannel.Match(header) is not { Success: true } match)
            {
                return null;
            }

            var (input, label) = (match.Groups["input"].Value, match.Groups["label"].Value);
            var digital = input.StartsWith("DIO", StringComparison.Ordinal);

            // "simulated" is a word of Live, not a name: without a label, the input stays in front of it.
            var name = label is "" or "simulated" ? $"{input} {label}".TrimEnd() : label;
            columns.Add(new Column(null, name, input, digital ? ChannelType.Digital : ChannelType.Analog,
                digital ? RecordedChannel.DIGITAL_UNIT : RecordedChannel.VOLTS));
        }

        return new CsvExportFile(',', relativeTime: true, KeepNamesApart(columns), isLive: true);
    }

    /// <summary>
    /// When the recording started, from the name that DAQiFi Live gave the file. <c>null</c> for another file, or
    /// when the user gave it another name.
    /// </summary>
    internal DateTimeOffset? StartInName(string path) =>
        IsLive
        && LiveFileName.Match(Path.GetFileName(path)) is { Success: true } match
        && DateTimeOffset.TryParseExact(
            $"{match.Groups["start"].Value}{match.Groups["offset"].Value}:{match.Groups["minutes"].Value}",
            "yyyy-MM-dd-HH-mm-sszzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            ? start
            : null;

    /// <summary>
    /// What DAQiFi Live did not get from the board, from the name that it gave the file, or <c>null</c> when the name
    /// says of no loss. The rows of the file are whole, so an import that reads each of them does not see it.
    /// </summary>
    internal string? LossesInName(string path)
    {
        if (!IsLive || LiveLosses.Match(Path.GetFileName(path)) is not { Success: true } match)
        {
            return null;
        }

        (string Group, string Text)[] kinds =
            [("missing", "missing samples"), ("damaged", "damaged parts"), ("incomplete", "incomplete samples")];
        var losses = kinds
            .Select(kind => (Count: match.Groups[kind.Group].Value.TrimStart('0'), kind.Text))
            .Where(loss => loss.Count.Length > 0)
            .Select(loss => $"{loss.Text}: {loss.Count}")
            .ToList();
        return losses.Count == 0 ? null : string.Join(", ", losses);
    }

    /// <summary>
    /// Whether <paramref name="labels"/>, the channel headers of a file, start with a device label. It
    /// is in front of every header only when the channels come from two or more devices, so a single
    /// " · " in a channel name does not make a device of it.
    /// </summary>
    internal static bool NameSeveralDevices(IReadOnlyCollection<string> labels)
    {
        var split = labels.Select(l => l.Split(CsvColumnHeaders.DeviceSeparator, 2)).ToList();
        return split.All(parts => parts.Length == 2)
               && split.Select(parts => parts[0]).Distinct(StringComparer.Ordinal).Count() > 1;
    }

    /// <summary>
    /// Gives each column of a device its own name. Samples are keyed by device and name, so two
    /// columns with one name (<c>Temp [AI0]</c> and <c>Temp [AI1]</c>, from a session recorded before
    /// the app kept names apart) would become one channel. Such a name gets its input, as the app
    /// names a repeated channel when it records (<c>Temp (AI0)</c>), or its column number when the
    /// input does not tell the columns apart.
    /// </summary>
    private static List<Column> KeepNamesApart(List<Column> columns)
    {
        string Key(Column c) => $"{c.Device}\n{c.Name}";
        var repeated = columns.GroupBy(Key, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (repeated.Count == 0)
        {
            return columns;
        }

        var named = columns.Select(c => repeated.Contains(Key(c)) && c.Input.Length > 0
            ? c with { Name = $"{c.Name} ({c.Input})" }
            : c).ToList();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < named.Count; i++)
        {
            var name = named[i].Name;
            for (var n = 2; !taken.Add(Key(named[i] with { Name = name })); n++)
            {
                name = string.Create(CultureInfo.InvariantCulture, $"{named[i].Name} ({n})");
            }

            named[i] = named[i] with { Name = name };
        }

        return named;
    }

    /// <summary>One channel header without its device label: the name, the input and the unit.</summary>
    private static Column ParseColumn(string? device, string text)
    {
        // Only the units the export writes: a name such as "Temp (AI3)" keeps its brackets.
        var unit = KnownUnits.FirstOrDefault(u => text.EndsWith($" ({u})", StringComparison.Ordinal));
        // The unit that a user gave for scaled values comes after the input, which tells it from a part of the name.
        var hasUserUnit = false;
        if (unit is null && UserUnit.Match(text) is { Success: true } user)
        {
            unit = user.Groups["unit"].Value;
            hasUserUnit = true;
        }

        if (unit != null)
        {
            text = text[..^(unit.Length + 3)];
        }

        string input;
        if (InputSuffix.Match(text) is { Success: true } match)
        {
            text = match.Groups["name"].Value;
            input = match.Groups["input"].Value;
        }
        else
        {
            // Without it, a channel whose name is its input would sort after the renamed ones.
            var inName = InputInName.Match(text);
            input = inName.Success ? inName.Groups["input"].Value : string.Empty;
        }

        var type = unit == RecordedChannel.DIGITAL_UNIT ? ChannelType.Digital : ChannelType.Analog;
        return new Column(device, text, input, type, unit, hasUserUnit);
    }

    /// <summary>
    /// Undoes Core's formula guard: a header that starts with <c>=</c>, <c>+</c>, <c>-</c> or
    /// <c>@</c> is written with a <c>'</c> in front, so a spreadsheet does not run it.
    /// </summary>
    internal static string Unescape(string header)
    {
        if (header.Length > 1 && header[0] == '\'')
        {
            var rest = header.AsSpan(1).TrimStart();
            if (rest.Length > 0 && "=+-@".Contains(rest[0]))
            {
                return header[1..];
            }
        }

        return header;
    }

    /// <summary>
    /// The fields of one line, with RFC 4180 quotes removed, or <c>null</c> when a quote is not
    /// closed on the line. Core quotes a header that holds the delimiter, a quote or space at an end.
    /// </summary>
    internal static List<string>? Split(string line, char delimiter)
    {
        var fields = new List<string>();
        var field = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c != '"')
                {
                    field.Append(c);
                }
                else if (i + 1 < line.Length && line[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else
                {
                    quoted = false;
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == delimiter)
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else
            {
                field.Append(c);
            }
        }

        if (quoted)
        {
            return null;
        }

        fields.Add(field.ToString());
        return fields;
    }

    /// <summary>
    /// Reads one time cell: the clock reading of an absolute time and its UTC offset (null when the
    /// cell has none), or the ticks since the first row for a relative time (offset null).
    /// <c>INVALID(ticks)</c> gives the ticks it holds.
    /// </summary>
    /// <remarks>
    /// Core writes a time without an offset only when the offset would carry it out of the calendar,
    /// so that time keeps its clock reading. A time with an offset goes through a <see cref="Timeline"/>.
    /// </remarks>
    internal bool TryParseTime(string cell, out long ticks, out TimeSpan? offset)
    {
        ticks = 0;
        offset = null;
        if (cell.StartsWith("INVALID(", StringComparison.Ordinal) && cell.EndsWith(')'))
        {
            return long.TryParse(cell.AsSpan(8, cell.Length - 9), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out ticks);
        }

        if (RelativeTime)
        {
            // Decimal, not double, so every digit Core writes gives an exact tick.
            if (!decimal.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                || Math.Abs(seconds) >= TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerSecond)
            {
                return false;
            }

            ticks = (long)Math.Round(seconds * TimeSpan.TicksPerSecond);
            return true;
        }

        if (!DateTime.TryParse(cell, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var clock))
        {
            return false;
        }

        if (clock.Kind == DateTimeKind.Unspecified)
        {
            ticks = clock.Ticks;
            return true;
        }

        if (!DateTimeOffset.TryParse(cell, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return false;
        }

        ticks = time.DateTime.Ticks;
        offset = time.Offset;
        return true;
    }

    /// <summary>
    /// Turns the times of one file into the clock ticks the app stores for a sample.
    /// </summary>
    /// <param name="zone">The zone the app stores clock times in: the zone the export wrote them from.</param>
    /// <remarks>
    /// <para>The app stores a sample's time as a clock reading of this computer, and the export writes
    /// that reading with one UTC offset, the one its zone has at the start of the session. App 4.0.2
    /// and earlier wrote each reading with the offset of that reading. The first time of the file is
    /// converted to a clock reading in <paramref name="zone"/>. Each later row keeps the distance of
    /// its clock reading from the first, and its offset is not used.</para>
    /// <para>So an export read back on the computer that wrote it gives the stored ticks again, also
    /// where summer time starts or ends: there the older export wrote increasing clock readings with an
    /// offset that changes by an hour, and a distance in UTC would add or remove that hour. A file with
    /// one offset (UTC, say) has the same distance in UTC and in clock readings, so its rows keep their
    /// distance in any zone. A file from another computer keeps the distances of the computer that
    /// recorded it, and starts at the same instant (review of PR #1141).</para>
    /// </remarks>
    internal sealed class Timeline(TimeZoneInfo zone)
    {
        private (long Reading, long Clock)? _first;

        /// <summary>The stored ticks of the clock reading <paramref name="reading"/> at UTC offset <paramref name="offset"/>.</summary>
        public long Stored(long reading, TimeSpan offset)
        {
            if (_first is not { } first)
            {
                first = (reading, ClockOf(reading - offset.Ticks, reading));
                _first = first;
            }

            return first.Clock + (reading - first.Reading);
        }

        private long ClockOf(long utcTicks, long reading)
        {
            try
            {
                return TimeZoneInfo.ConvertTimeFromUtc(new DateTime(utcTicks, DateTimeKind.Utc), zone).Ticks;
            }
            catch (ArgumentException)
            {
                return reading;
            }
        }
    }
}
