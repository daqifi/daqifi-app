using System.Text;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Research;
using Xunit;

namespace Daqifi.Avalonia.Tests.Exporter.Research;

/// <summary>
/// The export as a TDMS file, read again by a small reader that follows the description of the format. No library for it has
/// a license that says what we may do, so the check with npTDMS needs Python.
/// </summary>
public sealed class TdmsExportTests : IDisposable
{
    private readonly ResearchRecordings _recordings = new();

    public void Dispose() => _recordings.Dispose();

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(150_000)]
    public async Task Each_channel_has_the_values_of_the_csv_export(int times)
    {
        var session = _recordings.Seed(times);
        var file = new Reader(await _recordings.ExportAsync(ExportFileType.Tdms, session));
        var csv = _recordings.Csv(session);

        Assert.Equal(["/'Kiln rig'/'time'", "/'Kiln rig'/'AI0'", "/'Kiln rig'/'Tank / inlet'", "/'Kiln rig'/'DIO3'"], file.Values.Keys);
        foreach (var (name, header) in new[] { ("AI0", "AI0 (V)"), ("Tank / inlet", "Tank / inlet [AI5] (°C)"), ("DIO3", "DIO3 (0/1)") })
        {
            var (seconds, values) = ResearchRecordings.Filled([.. file.Values["/'Kiln rig'/'time'"]], [.. file.Values[$"/'Kiln rig'/'{name}'"]]);
            Assert.Equal(csv[header].Seconds, seconds);
            Assert.Equal(csv[header].Values, values);
        }
    }

    [Fact]
    public async Task The_file_says_what_was_recorded()
    {
        var file = new Reader(await _recordings.ExportAsync(ExportFileType.Tdms, _recordings.Seed(1_000), window: 4)).Properties;

        Assert.Equal("Pump test °C", file["/"]["name"]);
        Assert.Equal(new DateTime(2026, 6, 1, 16, 0, 0), (DateTime)file["/"]["start_time"]);
        Assert.Equal("2026-06-01T09:00:00.0000000-07:00", file["/"]["start_time_text"]);
        Assert.Equal(2_500.0, file["/"]["samples"]);
        Assert.Contains("average of 4 samples", (string)file["/"]["note"]);
        Assert.Equal(ResearchRecordings.SERIAL, file["/'Kiln rig'"]["serial_number"]);
        Assert.Equal(1_000, file["/'Kiln rig'"]["sample_rate_hz"]);
        var tank = file["/'Kiln rig'/'Tank / inlet'"];
        Assert.Equal(("°C", "AI5", "analog"), (tank["unit_string"], tank["input"], tank["kind"]));
        Assert.False(file["/'Kiln rig'/'DIO3'"].ContainsKey("unit_string"));
    }

    [Fact]
    public async Task A_channel_is_a_waveform_only_when_its_samples_have_equal_distances()
    {
        // 29 February 2024, 23:59:59.1234567, to see the digits and the day.
        var start = new DateTime(2024, 2, 29, 23, 59, 59).AddTicks(1_234_567);
        var file = new Reader(await _recordings.ExportAsync(ExportFileType.Tdms, _recordings.Seed(500, boards: 2, start: start))).Properties;

        Assert.Equal(0.001, file["/'Kiln rig'/'AI0'"]["wf_increment"]);
        Assert.Equal(start.AddHours(7), file["/'Kiln rig'/'AI0'"]["wf_start_time"]);
        Assert.Equal(start.AddHours(7).AddTicks(3_001), file["/'Nyquist 1 F6F1'/'AI0'"]["wf_start_time"]);
        // DIO3 has a value at each second time only.
        Assert.False(file["/'Kiln rig'/'DIO3'"].ContainsKey("wf_increment"));
        Assert.False(file["/'Kiln rig'/'time'"].ContainsKey("wf_increment"));
    }

    [Theory]
    [InlineData(10_000, 10_000, true)]
    [InlineData(10_001, 9_999, true)]
    // The end is on time, but the row in the middle is 4 rows late.
    [InlineData(10_400, 9_600, false)]
    [InlineData(10_000, 10_100, false)]
    public void Samples_are_a_waveform_only_when_each_one_is_near_its_place(long firstStep, long secondStep, bool waveform)
    {
        long[] ticks = [.. Enumerable.Range(0, 201).Select(i => Math.Min(i, 100) * firstStep + Math.Max(i - 100, 0) * secondStep)];

        Assert.Equal(waveform, IsWaveform(ticks));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(900, true)]
    [InlineData(1_100, false)]
    [InlineData(-1_100, false)]
    public void One_sample_out_of_its_place_counts_from_a_tenth_of_the_distance(long late, bool waveform)
    {
        long[] ticks = [.. Enumerable.Range(0, 50).Select(i => i * 10_000L + (i == 25 ? late : 0))];

        Assert.Equal(waveform, IsWaveform(ticks));
    }

    /// <summary>Writes the ticks in two blocks, because the rule must hold across them.</summary>
    private bool IsWaveform(long[] ticks)
    {
        using var output = new MemoryStream();
        var session = _recordings.Seed(1);
        var recording = ResearchRecording.Read(new LoggingSessionSampleSource(session, _recordings.Contexts), session, TimeZoneInfo.Utc, 1);
        var file = new TdmsRecordingFile(output, recording);
        foreach (var block in ticks.Chunk(60))
        {
            var values = new double[block.Length];
            file.Add(0, block.Select(t => recording.StartTicks + t).ToArray(), [values, values, values]);
        }

        file.Finish(recording.StartTicks + ticks[^1], 3 * ticks.Length);
        return Encoding.UTF8.GetString(output.ToArray()).Contains("wf_increment");
    }

    [Fact]
    public async Task With_two_devices_each_one_is_a_group_with_its_own_time()
    {
        var session = _recordings.Seed(70_000, boards: 2);
        var file = new Reader(await _recordings.ExportAsync(ExportFileType.Tdms, session)).Values;
        var csv = _recordings.Csv(session);

        Assert.Equal(csv["Kiln rig · AI0 (V)"].Values, file["/'Kiln rig'/'AI0'"]);
        Assert.Equal(csv["Nyquist 1 F6F1 · AI0 (V)"].Seconds, file["/'Nyquist 1 F6F1'/'time'"]);
        Assert.Equal(csv["Nyquist 1 F6F1 · AI0 (V)"].Values, file["/'Nyquist 1 F6F1'/'AI0'"]);
    }

    [PythonTheory]
    [InlineData(1, 1)]
    [InlineData(150_000, 1)]
    [InlineData(70_000, 2)]
    public async Task Nptdms_reads_the_same(int times, int boards)
    {
        var session = _recordings.Seed(times, boards);
        ResearchRecordings.CheckWithPython(_recordings.ExportCsv(session), await _recordings.ExportAsync(ExportFileType.Tdms, session));
    }

    /// <summary>Reads what a file with numbers only can have.</summary>
    private sealed class Reader
    {
        public Reader(string path)
        {
            using var file = new BinaryReader(File.OpenRead(path));
            while (file.BaseStream.Position < file.BaseStream.Length)
            {
                Assert.Equal("TDSm", Encoding.ASCII.GetString(file.ReadBytes(4)));
                var contents = file.ReadUInt32();
                Assert.Equal(4713u, file.ReadUInt32());
                var (next, values) = (file.ReadInt64(), file.ReadInt64());
                var start = file.BaseStream.Position;
                var channels = new List<(string Path, long Count)>();
                for (var objects = file.ReadUInt32(); objects > 0; objects--)
                {
                    var path2 = Text(file);
                    if (file.ReadUInt32() != uint.MaxValue)
                    {
                        Assert.Equal((10u, 1u), (file.ReadUInt32(), file.ReadUInt32()));
                        channels.Add((path2, file.ReadInt64()));
                    }

                    if (!Properties.TryGetValue(path2, out var properties)) { Properties.Add(path2, properties = []); }
                    for (var left = file.ReadUInt32(); left > 0; left--) { properties[Text(file)] = Value(file); }
                }

                Assert.Equal(start + values, file.BaseStream.Position);
                Assert.Equal(channels.Count > 0, (contents & 8) != 0);
                foreach (var (channel, count) in channels)
                {
                    if (!Values.TryGetValue(channel, out var all)) { Values.Add(channel, all = []); }
                    for (var i = 0; i < count; i++) { all.Add(file.ReadDouble()); }
                }

                Assert.Equal(start + next, file.BaseStream.Position);
            }
        }

        public Dictionary<string, List<double>> Values { get; } = [];

        public Dictionary<string, Dictionary<string, object>> Properties { get; } = [];

        private static string Text(BinaryReader file) => Encoding.UTF8.GetString(file.ReadBytes(file.ReadInt32()));

        private static object Value(BinaryReader file)
        {
            switch (file.ReadUInt32())
            {
                case 3: return file.ReadInt32();
                case 10: return file.ReadDouble();
                case 0x20: return Text(file);
                case 0x44:
                    var fraction = file.ReadUInt64();
                    return new DateTime(1904, 1, 1).AddSeconds(file.ReadInt64()).AddTicks((long)(((UInt128)fraction * 10_000_000) >> 64));
                case var type: throw new InvalidDataException($"Type {type}");
            }
        }
    }
}
