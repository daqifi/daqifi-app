using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Research;
using PureHDF;
using Xunit;

namespace Daqifi.Avalonia.Tests.Exporter.Research;

/// <summary>The export as an HDF5 file, read again by a library that is not ours.</summary>
public sealed class Hdf5ExportTests : IDisposable
{
    private readonly ResearchRecordings _recordings = new();

    public void Dispose() => _recordings.Dispose();

    /// <summary>100 rows are one short chunk, and 150,000 are three chunks with a last one that is not full.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(65_536)]
    [InlineData(150_000)]
    public async Task Each_channel_is_a_dataset_with_the_values_of_the_csv_export(int times)
    {
        var session = _recordings.Seed(times);
        using var file = H5File.OpenRead(await _recordings.ExportAsync(ExportFileType.Hdf5, session));
        var csv = _recordings.Csv(session);

        Assert.Equal(["AI0", "DIO3", "Tank _ inlet", "time"], file.Children().Select(c => c.Name).Order(StringComparer.Ordinal));
        foreach (var (name, header) in new[] { ("AI0", "AI0 (V)"), ("Tank _ inlet", "Tank / inlet [AI5] (°C)"), ("DIO3", "DIO3 (0/1)") })
        {
            var (seconds, values) = ResearchRecordings.Filled(Column(file, "time"), Column(file, name));
            Assert.Equal(csv[header].Seconds, seconds);
            Assert.Equal(csv[header].Values, values);
        }
    }

    /// <summary>A node of the index has 64 chunks, so 65 need two levels and 5,000 need three. A recording of an hour has 55.</summary>
    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(5_000)]
    public void A_column_can_have_more_chunks_than_a_node_of_the_index(int chunks)
    {
        var path = Path.Combine(_recordings.Root, "a.h5");
        var values = Enumerable.Range(0, chunks * 2 - 1).Select(i => i * 0.5).ToArray();
        using (var output = File.Create(path))
        {
            var writer = new Hdf5File(output);
            var (root, column) = (new Hdf5File.Group(), new Hdf5File.Column(chunkRows: 2));
            root.Add("a", column);
            foreach (var chunk in values.Chunk(2)) { writer.Add([column], [chunk]); }
            writer.Finish(root);
        }

        using var file = H5File.OpenRead(path);
        Assert.Equal(values, Column(file, "a"));
    }

    [Fact]
    public async Task The_file_says_what_was_recorded()
    {
        var session = _recordings.Seed(1_000);
        session.GapCount = 2;
        using var file = H5File.OpenRead(await _recordings.ExportAsync(ExportFileType.Hdf5, session, window: 4));

        Assert.Equal("Pump test °C", Text(file, "recording"));
        Assert.Equal("2026-06-01T09:00:00.0000000-07:00", Text(file, "start_time"));
        Assert.Equal("2026-06-01T09:00:00.9990000-07:00", Text(file, "end_time"));
        Assert.Equal(2_500, file.Attribute("samples").Read<long>());
        Assert.Contains("average of 4 samples", Text(file, "note"));
        Assert.Contains("2 gaps", Text(file, "note"));
        Assert.Equal("Kiln rig", Text(file, "device"));
        Assert.Equal(ResearchRecordings.SERIAL, Text(file, "serial_number"));
        Assert.Equal(250, file.Attribute("sample_rate_hz").Read<double>());
        var tank = file.Dataset("Tank _ inlet");
        Assert.Equal(("Tank / inlet", "°C", "AI5", "analog"), (Text(tank, "long_name"), Text(tank, "units"), Text(tank, "input"), Text(tank, "kind")));
        Assert.False(file.Dataset("DIO3").AttributeExists("units"));

        // The averages, at the time of the last sample of each.
        Assert.Equal(250, Column(file, "time").Length);
        Assert.Equal(0.003, Column(file, "time")[0]);
        Assert.Equal(20 + 1.5 * 0.0125, Column(file, "Tank _ inlet")[0], 1e-12);
    }

    /// <summary>In one table, each row would have a value of one board only, and a plot of it would show nothing.</summary>
    [Fact]
    public async Task With_two_devices_each_one_is_a_group_with_its_own_time()
    {
        var session = _recordings.Seed(500, boards: 2);
        using var file = H5File.OpenRead(await _recordings.ExportAsync(ExportFileType.Hdf5, session));
        var csv = _recordings.Csv(session);

        Assert.Equal(["Kiln rig", "Nyquist 1 F6F1"], file.Children().Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal(csv["Kiln rig · AI0 (V)"].Values, Column(file, "Kiln rig/AI0"));
        Assert.Equal(csv["Nyquist 1 F6F1 · AI0 (V)"].Seconds, Column(file, "Nyquist 1 F6F1/time"));
        Assert.Equal(csv["Nyquist 1 F6F1 · AI0 (V)"].Values, Column(file, "Nyquist 1 F6F1/AI0"));
    }

    [Fact]
    public void The_checksum_is_the_one_of_the_format()
    {
        // From the comments of lookup3.c, whose hashlittle it is.
        Assert.Equal(0xdeadbeefu, Hdf5File.Checksum([]));
        Assert.Equal(0x17770551u, Hdf5File.Checksum("Four score and seven years ago"u8));
    }

    [PythonTheory]
    [InlineData(1, 1)]
    [InlineData(150_000, 1)]
    [InlineData(70_000, 2)]
    public async Task The_library_of_the_format_reads_the_same(int times, int boards)
    {
        var session = _recordings.Seed(times, boards);
        ResearchRecordings.CheckWithPython(_recordings.ExportCsv(session), await _recordings.ExportAsync(ExportFileType.Hdf5, session));
    }

    private static double[] Column(IH5Group file, string path) => file.Dataset(path).Read<double[]>();

    private static string Text(IH5Object of, string name) => of.Attribute(name).Read<string>();
}
