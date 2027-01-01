using System.IO;

namespace Daqifi.Desktop.Exporter.Research;

/// <summary>
/// A recording as a TDMS file. Each device is a group with the channel "time", the seconds since the start, and a channel
/// for each input. LabVIEW and DIAdem show a channel over time by themselves when it has the "wf_" properties, which are only
/// right for samples at equal distances. So a channel gets them when its samples are like that.
/// </summary>
internal sealed class TdmsRecordingFile : IResearchFile
{
    private const string TIME = "time";

    private readonly TdmsFile _file;
    private readonly ResearchRecording _recording;
    private readonly TdmsFile.Node _root = TdmsFile.Node.Root();
    private readonly List<Table> _tables = [];

    public TdmsRecordingFile(Stream output, ResearchRecording recording)
    {
        _file = new TdmsFile(output);
        _recording = recording;
        _root.Describe("name", recording.Name);
        if (recording.UtcOffset is { } offset) { _root.DescribeTime("start_time", recording.StartTicks - offset.Ticks); }
        // With the offset, and with all its digits: programs show the other one in the zone of the computer.
        _root.Describe("start_time_text", recording.StartText);
        _root.Describe("note", recording.Note);
        _root.Describe("written_by", ResearchRecording.WrittenBy);

        var groups = new UniqueNames(static n => n, " ({0})", StringComparer.OrdinalIgnoreCase);
        foreach (var table in recording.Tables)
        {
            var group = TdmsFile.Node.Group(groups.Next(table.Label));
            group.Describe("device", table.Label);
            group.Describe("serial_number", table.Serial);
            group.Describe("sample_rate_hz", table.RateHz);

            var names = new UniqueNames(static n => n, " ({0})", StringComparer.OrdinalIgnoreCase);
            var time = group.Channel(names.Next(TIME));
            time.Describe("unit_string", "s");
            time.Describe("description", "Time since the start of the recording");
            _tables.Add(new Table(group, [time, .. table.Channels.Select(channel =>
            {
                var node = group.Channel(names.Next(channel.Name));
                node.Describe("unit_string", channel.Unit);
                node.Describe("input", channel.Input);
                node.Describe("kind", channel.Kind);
                return node;
            })]));
        }

        _file.Add([_root, .. _tables.Select(t => t.Group)], [], []);
    }

    /// <summary>LabVIEW reads a file with few large segments the quickest.</summary>
    public int BlockRows => 1 << 16;

    public void Add(int table, ReadOnlyMemory<long> ticks, IReadOnlyList<ReadOnlyMemory<double>> columns)
    {
        var seconds = new double[ticks.Length];
        for (var row = 0; row < seconds.Length; row++) { seconds[row] = _recording.Seconds(ticks.Span[row]); }

        _file.Add([], _tables[table].Channels, [seconds, .. columns]);
        _tables[table].Look(ticks.Span, columns);
    }

    public void Finish(long lastTicks, long samples)
    {
        _root.Describe("end_time_text", _recording.Time(lastTicks));
        _root.Describe("samples", (double)samples);
        var described = new List<TdmsFile.Node> { _root };
        foreach (var table in _tables) { described.AddRange(table.DescribeWaveforms(_recording)); }

        _file.Add(described, [], []);
    }

    public void Dispose() { }

    private sealed class Table(TdmsFile.Node group, TdmsFile.Node[] channels)
    {
        private readonly bool[] _hasGap = new bool[channels.Length];
        private long _first, _last, _rows;
        private long _shortest = long.MaxValue, _longest;

        /// <summary>A time of each block, to see if the clock ran evenly for the whole recording.</summary>
        private readonly List<(long Row, long Ticks)> _marks = [];

        public TdmsFile.Node Group => group;

        /// <summary>"time" and then the channels of the table.</summary>
        public TdmsFile.Node[] Channels => channels;

        public void Look(ReadOnlySpan<long> ticks, IReadOnlyList<ReadOnlyMemory<double>> columns)
        {
            foreach (var tick in ticks)
            {
                if (_rows++ == 0) { _first = tick; }
                else
                {
                    _shortest = Math.Min(_shortest, tick - _last);
                    _longest = Math.Max(_longest, tick - _last);
                }

                _last = tick;
            }

            _marks.Add((_rows - 1, _last));

            for (var c = 0; c < columns.Count; c++) { _hasGap[c + 1] |= HasNaN(columns[c].Span); }
        }

        public IEnumerable<TdmsFile.Node> DescribeWaveforms(ResearchRecording recording)
        {
            if (_rows < 2) { yield break; }

            // The times of a board differ a little from equal distances. A tenth of a distance is too little to see.
            var step = (double)(_last - _first) / (_rows - 1);
            if (_longest - _shortest > step / 10 || _marks.Any(m => Math.Abs(m.Ticks - _first - m.Row * step) > step / 10)) { yield break; }

            for (var c = 1; c < channels.Length; c++)
            {
                if (_hasGap[c]) { continue; }

                if (recording.UtcOffset is { } offset) { channels[c].DescribeTime("wf_start_time", _first - offset.Ticks); }
                channels[c].Describe("wf_start_offset", 0.0);
                channels[c].Describe("wf_increment", step / TimeSpan.TicksPerSecond);
                channels[c].Describe("wf_samples", (int?)1);
                yield return channels[c];
            }
        }

        private static bool HasNaN(ReadOnlySpan<double> values)
        {
            foreach (var value in values)
            {
                if (double.IsNaN(value)) { return true; }
            }

            return false;
        }
    }
}
