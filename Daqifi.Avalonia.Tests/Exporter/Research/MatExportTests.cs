using System.IO.Compression;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Research;
using MatFileHandler;
using Xunit;

namespace Daqifi.Avalonia.Tests.Exporter.Research;

/// <summary>The export as a MATLAB file, read again by a library that is not ours.</summary>
public sealed class MatExportTests : IDisposable
{
    private readonly ResearchRecordings _recordings = new();

    public void Dispose() => _recordings.Dispose();

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(150_000)]
    public async Task Each_channel_is_a_variable_with_the_values_of_the_csv_export(int times)
    {
        var session = _recordings.Seed(times);
        var file = Read(await _recordings.ExportAsync(ExportFileType.Matlab, session));
        var csv = _recordings.Csv(session);

        Assert.Equal(["AI0", "DIO3", "Tank_inlet", "channels", "recording", "time"], file.Variables.Select(v => v.Name).Order(StringComparer.Ordinal));
        Assert.Equal([times, 1], file["time"].Value.Dimensions);
        foreach (var (name, header) in new[] { ("AI0", "AI0 (V)"), ("Tank_inlet", "Tank / inlet [AI5] (°C)"), ("DIO3", "DIO3 (0/1)") })
        {
            var (seconds, values) = ResearchRecordings.Filled(Column(file, "time"), Column(file, name));
            Assert.Equal(csv[header].Seconds, seconds);
            Assert.Equal(csv[header].Values, values);
        }

        // The temporary file with the columns is gone.
        Assert.Equal([$"{session.ID}.csv", $"{session.ID}.mat"], _recordings.Files);
    }

    [Fact]
    public async Task The_file_says_what_was_recorded()
    {
        var file = Read(await _recordings.ExportAsync(ExportFileType.Matlab, _recordings.Seed(1_000), window: 4));

        var recording = (IStructureArray)file["recording"].Value;
        Assert.Equal("Pump test °C", Text(recording["name", 0]));
        Assert.Equal("2026-06-01T09:00:00.0000000-07:00", Text(recording["start_time", 0]));
        Assert.Equal(2_500, recording["samples", 0].ConvertToDoubleArray()![0]);
        Assert.Contains("average of 4 samples", Text(recording["note", 0]));
        var channels = (IStructureArray)file["channels"].Value;
        Assert.Equal([1, 3], channels.Dimensions);
        Assert.Equal(["AI0", "Tank_inlet", "DIO3"], Enumerable.Range(0, 3).Select(c => Text(channels["variable", c])));
        Assert.Equal(["Tank / inlet", "°C", "AI5", "analog", "time", "Kiln rig", ResearchRecordings.SERIAL],
            new[] { "name", "unit", "input", "kind", "time", "device", "serial_number" }.Select(f => Text(channels[f, 1])));
        Assert.Equal([0, 0], channels["unit", 2].Dimensions);
        Assert.Equal(1_000, channels["sample_rate_hz", 1].ConvertToDoubleArray()![0]);
    }

    [Fact]
    public async Task With_two_devices_each_one_has_its_own_time()
    {
        var session = _recordings.Seed(500, boards: 2);
        var file = Read(await _recordings.ExportAsync(ExportFileType.Matlab, session));
        var csv = _recordings.Csv(session);

        Assert.Equal(csv["Kiln rig · AI0 (V)"].Values, Column(file, "Kiln_rig_AI0"));
        Assert.Equal(csv["Nyquist 1 F6F1 · AI0 (V)"].Seconds, Column(file, "Nyquist_1_F6F1_time"));
        Assert.Equal(csv["Nyquist 1 F6F1 · AI0 (V)"].Values, Column(file, "Nyquist_1_F6F1_AI0"));
    }

    [Fact]
    public async Task A_recording_that_is_too_long_leaves_no_file_and_says_what_to_do()
    {
        var problem = await Assert.ThrowsAsync<ResearchFileTooLongException>(() => new ResearchExporter(_recordings.Contexts).ExportAsync(
            (output, recording) => new MatRecordingFile(output, recording, maxRows: 99), _recordings.Seed(100), Path.Combine(_recordings.Root, "a.mat"), null, false));

        Assert.Contains("HDF5", problem.Message);
        Assert.Empty(_recordings.Files);
    }

    [Theory]
    [InlineData("AI0", "AI0")]
    [InlineData("Tank / inlet", "Tank_inlet")]
    [InlineData("2nd stage (°C)", "x2nd_stage_C")]
    [InlineData("_x", "x")]
    [InlineData("°", "x")]
    public void A_name_becomes_one_that_matlab_allows(string name, string expected) => Assert.Equal(expected, MatRecordingFile.Identifier(name));

    [Fact]
    public void Two_checksums_make_the_one_of_both_parts()
    {
        var bytes = new byte[200_000];
        new Random(1).NextBytes(bytes);
        foreach (var at in new[] { 0, 1, 5_552, 100_000, bytes.Length })
        {
            var (first, second) = (new Adler32(), new Adler32());
            first.Add(bytes.AsSpan(0, at));
            second.Add(bytes.AsSpan(at));
            first.Append(second);
            using var zlib = new MemoryStream();
            using (var stream = new ZLibStream(zlib, CompressionLevel.Fastest, leaveOpen: true)) { stream.Write(bytes); }

            Assert.Equal(zlib.ToArray()[^4..], first.ToBytes());
        }
    }

    [PythonTheory]
    [InlineData(1, 1)]
    [InlineData(150_000, 1)]
    [InlineData(70_000, 2)]
    public async Task Scipy_reads_the_same(int times, int boards)
    {
        var session = _recordings.Seed(times, boards);
        ResearchRecordings.CheckWithPython(_recordings.ExportCsv(session), await _recordings.ExportAsync(ExportFileType.Matlab, session));
    }

    private static IMatFile Read(string path)
    {
        using var stream = File.OpenRead(path);
        return new MatFileReader(stream).Read();
    }

    private static string Text(IArray array) => ((ICharArray)array).String;

    private static double[] Column(IMatFile file, string name) => file[name].Value.ConvertToDoubleArray()!;
}
