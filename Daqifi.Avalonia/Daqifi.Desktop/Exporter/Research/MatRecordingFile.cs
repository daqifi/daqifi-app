using System.Globalization;
using System.IO;
using System.Text;

namespace Daqifi.Desktop.Exporter.Research;

/// <summary>
/// A recording as a MATLAB file. Each channel is a column with a name that MATLAB allows, and "time" has the seconds since
/// the start: <c>load run.mat</c>, then <c>plot(time, AI0)</c>. The struct array "channels" has the real name, the unit and
/// the device of each column, and the struct "recording" has the rest. With two or more devices, each name begins with the
/// device, and each device has its own time.
/// </summary>
internal sealed class MatRecordingFile : IResearchFile
{
    /// <summary>MATLAB reads 63 characters of a name. The rest is for a number behind it.</summary>
    private const int MAX_NAME = 56;

    /// <summary>The words that cannot be a variable in MATLAB (<c>iskeyword</c>).</summary>
    private static readonly string[] Keywords =
    [
        "break", "case", "catch", "classdef", "continue", "else", "elseif", "end", "for", "function", "global", "if",
        "otherwise", "parfor", "persistent", "return", "spmd", "switch", "try", "while",
    ];

    private readonly MatFile _file;
    private readonly ResearchRecording _recording;
    private readonly List<(string Name, MatFile.Column Column)[]> _tables = [];
    private readonly List<object?[]> _channels = [];
    private readonly int _maxRows;

    /// <param name="maxRows">See <see cref="MatFile.MAX_ROWS"/>. A test sets a small one.</param>
    public MatRecordingFile(Stream output, ResearchRecording recording, int maxRows = MatFile.MAX_ROWS)
    {
        // Beside the file that the export writes, where there is space for it.
        var folder = output is FileStream file ? Path.GetDirectoryName(file.Name)! : Path.GetTempPath();
        _file = new MatFile(output, Path.Combine(folder, "daqifi-exporting-" + Path.GetRandomFileName()));
        _recording = recording;
        _maxRows = maxRows;

        var names = new UniqueNames(static n => n, "_{0}", StringComparer.Ordinal);
        foreach (var word in (string[])[.. Keywords, "channels", "recording"]) { names.Next(word); }
        foreach (var table in recording.Tables)
        {
            var device = recording.Tables.Count > 1 ? table.Label + " " : "";
            var time = names.Next(Identifier(device + "time"));
            _tables.Add(
            [
                (time, new MatFile.Column()),
                .. table.Channels.Select(channel =>
                {
                    // A name in another alphabet has nothing that MATLAB allows, and then the input says more than "x".
                    var text = channel.Name.Any(char.IsAsciiLetterOrDigit) ? channel.Name : channel.Input ?? "channel";
                    var name = names.Next(Identifier(device + text));
                    _channels.Add([name, channel.Name, channel.Unit, channel.Input, channel.Kind, time, table.Label, table.Serial, table.RateHz]);
                    return (name, new MatFile.Column());
                }),
            ]);
        }
    }

    public int BlockRows => 1 << 16;

    public void Add(int table, ReadOnlyMemory<long> ticks, IReadOnlyList<ReadOnlyMemory<double>> columns)
    {
        var target = _tables[table];
        if (target[0].Column.Rows + ticks.Length > _maxRows)
        {
            throw new ResearchFileTooLongException(string.Create(CultureInfo.CurrentCulture,
                $"This recording is too long for a MATLAB file, which holds {_maxRows / 1_000_000} million samples of a channel. No file was written. Export it as an HDF5 file, which MATLAB reads too, or with an average."));
        }

        var seconds = new double[ticks.Length];
        for (var row = 0; row < seconds.Length; row++) { seconds[row] = _recording.Seconds(ticks.Span[row]); }

        _file.Add([.. target.Select(t => t.Column)], [seconds, .. columns]);
    }

    public void Finish(long lastTicks, long samples)
    {
        _file.Write("recording", ["name", "start_time", "end_time", "samples", "note", "written_by"],
        [
            [_recording.Name, _recording.StartText, _recording.Time(lastTicks), samples, _recording.Note, ResearchRecording.WrittenBy],
        ]);
        _file.Write("channels", ["variable", "name", "unit", "input", "kind", "time", "device", "serial_number", "sample_rate_hz"], _channels);
        foreach (var (name, column) in _tables.SelectMany(t => t)) { _file.Write(name, column); }
    }

    public void Dispose()
    {
        foreach (var (_, column) in _tables.SelectMany(t => t)) { column.Deflate.Dispose(); }
        _file.Dispose();
    }

    /// <summary><paramref name="text"/> as a name in MATLAB: letters of English, digits and "_", with a letter first.</summary>
    internal static string Identifier(string text)
    {
        var name = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsAsciiLetterOrDigit(c)) { name.Append(c); }
            else if (name.Length > 0 && name[^1] != '_') { name.Append('_'); }
        }

        if (name.Length == 0 || !char.IsAsciiLetter(name[0])) { name.Insert(0, 'x'); }
        if (name.Length > MAX_NAME) { name.Length = MAX_NAME; }
        return name.ToString().TrimEnd('_');
    }
}
