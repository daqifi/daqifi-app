using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Daqifi.Desktop.Exporter.Research;

/// <summary>
/// A recording as a Parquet file: one table with a row for each time, as the CSV export has it. "time" is the date and time
/// in UTC, "seconds" is the time since the start, and each channel has its name. Parquet has no place for a unit that
/// programs show, so the units and the devices are in the description of the file, under "channels".
/// </summary>
internal sealed class ParquetRecordingFile : IResearchFile
{
    private static readonly long EpochMicroseconds = DateTime.UnixEpoch.Ticks / TimeSpan.TicksPerMicrosecond;

    private readonly ParquetFile _file;
    private readonly ResearchRecording _recording;
    private readonly List<(string Column, ResearchChannel Channel, ResearchTable Table)> _channels = [];

    public ParquetRecordingFile(Stream output, ResearchRecording recording)
    {
        _recording = recording;
        // Some programs take names that differ only in the case for one.
        var names = new UniqueNames(static n => n.Length == 0 ? "channel" : n, " ({0})", StringComparer.OrdinalIgnoreCase);
        names.Next("time");
        names.Next("seconds");
        foreach (var table in recording.Tables)
        {
            var device = recording.Tables.Count > 1 ? table.Label + " " : "";
            foreach (var channel in table.Channels) { _channels.Add((names.Next(device + channel.Name), channel, table)); }
        }

        _file = new ParquetFile(output,
        [
            new("time", recording.UtcOffset == null ? ParquetFile.ColumnKind.LocalTime : ParquetFile.ColumnKind.UtcTime),
            new("seconds", ParquetFile.ColumnKind.Number),
            .. _channels.Select(c => new ParquetFile.Column(c.Column, ParquetFile.ColumnKind.OptionalNumber)),
        ]);
    }

    /// <summary>Programs read a group of rows at once, and share the groups out to the cores of the computer.</summary>
    public int BlockRows => 1 << 17;

    public bool IsOneTable => true;

    public void Add(int table, ReadOnlyMemory<long> ticks, IReadOnlyList<ReadOnlyMemory<double>> columns)
    {
        var offset = (_recording.UtcOffset ?? TimeSpan.Zero).Ticks;
        _file.Add(ticks.Length,
        [
            row => (ulong)((long)Math.Floor((ticks.Span[row] - offset) / (decimal)TimeSpan.TicksPerMicrosecond) - EpochMicroseconds),
            row => BitConverter.DoubleToUInt64Bits(_recording.Seconds(ticks.Span[row])),
            .. columns.Select(c => (Func<int, ulong>)(row => BitConverter.DoubleToUInt64Bits(c.Span[row]))),
        ]);
    }

    public void Finish(long lastTicks, long samples)
    {
        var about = new List<(string, string)>();
        Say("recording", _recording.Name);
        Say("start_time", _recording.StartText);
        Say("end_time", _recording.Time(lastTicks));
        Say("samples", samples.ToString(CultureInfo.InvariantCulture));
        Say("note", _recording.Note);
        Say("channels", Channels());
        _file.Finish(about, ResearchRecording.WrittenBy);

        void Say(string key, string? value)
        {
            if (!string.IsNullOrEmpty(value)) { about.Add((key, value)); }
        }
    }

    public void Dispose() { }

    /// <summary>What the columns are, as JSON.</summary>
    private string Channels()
    {
        using var json = new MemoryStream();
        using (var writer = new Utf8JsonWriter(json, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartArray();
            foreach (var (column, channel, table) in _channels)
            {
                writer.WriteStartObject();
                writer.WriteString("column", column);
                writer.WriteString("name", channel.Name);
                if (channel.Unit != null) { writer.WriteString("unit", channel.Unit); }
                if (channel.Input != null) { writer.WriteString("input", channel.Input); }
                writer.WriteString("kind", channel.Kind);
                writer.WriteString("device", table.Label);
                writer.WriteString("serial_number", table.Serial);
                if (table.RateHz is { } rate) { writer.WriteNumber("sample_rate_hz", rate); }
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(json.ToArray());
    }
}
