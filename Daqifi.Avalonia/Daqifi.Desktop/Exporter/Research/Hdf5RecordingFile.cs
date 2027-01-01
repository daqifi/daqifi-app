using System.IO;

namespace Daqifi.Desktop.Exporter.Research;

/// <summary>
/// A recording as an HDF5 file. Each channel is a dataset with its name, and "time" has the seconds since the start:
/// <c>f["AI0"][:]</c> and <c>f["time"][:]</c> in Python. With two or more devices, each device is a group with its own
/// "time", because devices do not sample at the same moments.
/// </summary>
internal sealed class Hdf5RecordingFile : IResearchFile
{
    private const string TIME = "time";

    private readonly Hdf5File _file;
    private readonly ResearchRecording _recording;
    private readonly Hdf5File.Group _root = new();
    private readonly List<Hdf5File.Column[]> _tables = [];

    public Hdf5RecordingFile(Stream output, ResearchRecording recording)
    {
        _file = new Hdf5File(output);
        _recording = recording;
        var groups = new UniqueNames(Clean, " ({0})", StringComparer.Ordinal);
        foreach (var table in recording.Tables)
        {
            var group = _root;
            if (recording.Tables.Count > 1)
            {
                group = new Hdf5File.Group();
                _root.Add(groups.Next(table.Label), group);
            }

            group.Describe("device", table.Label);
            group.Describe("serial_number", table.Serial);
            group.Describe("sample_rate_hz", table.RateHz);

            var time = new Hdf5File.Column(BlockRows);
            time.Describe("units", "s");
            time.Describe("long_name", "Time since the start of the recording");
            group.Add(TIME, time);

            var names = new UniqueNames(Clean, " ({0})", StringComparer.Ordinal);
            names.Next(TIME);
            _tables.Add([time, .. table.Channels.Select(channel =>
            {
                var column = new Hdf5File.Column(BlockRows);
                column.SetAxis(time, TIME);
                column.Describe("units", channel.Unit);
                column.Describe("long_name", channel.Name);
                column.Describe("input", channel.Input);
                column.Describe("kind", channel.Kind);
                group.Add(names.Next(channel.Name), column);
                return column;
            })]);
        }
    }

    /// <summary>512 kB of numbers, half of what the HDF5 library keeps in memory for a dataset.</summary>
    public int BlockRows => 1 << 16;

    public void Add(int table, ReadOnlyMemory<long> ticks, IReadOnlyList<ReadOnlyMemory<double>> columns)
    {
        var seconds = new double[ticks.Length];
        for (var row = 0; row < seconds.Length; row++) { seconds[row] = _recording.Seconds(ticks.Span[row]); }

        _file.Add(_tables[table], [seconds, .. columns]);
    }

    public void Finish(long lastTicks, long samples)
    {
        _root.Describe("recording", _recording.Name);
        _root.Describe("start_time", _recording.StartText);
        _root.Describe("end_time", _recording.Time(lastTicks));
        _root.Describe("samples", samples);
        _root.Describe("note", _recording.Note);
        _root.Describe("written_by", ResearchRecording.WrittenBy);
        _file.Finish(_root);
    }

    public void Dispose() { }

    /// <summary>HDF5 has a path in front of each name, so a "/" in a name would be a group.</summary>
    private static string Clean(string name)
    {
        var clean = name.Replace('/', '_').Replace('\0', '_');
        return clean.Trim('.').Length == 0 ? "_" + clean : clean;
    }
}
