using System.Globalization;
using System.Text.Json;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Research;
using Parquet;
using Parquet.Schema;
using Xunit;

namespace Daqifi.Avalonia.Tests.Exporter.Research;

/// <summary>The export as a Parquet file, read again by a library that is not ours.</summary>
public sealed class ParquetExportTests : IDisposable
{
    private readonly ResearchRecordings _recordings = new();

    public void Dispose() => _recordings.Dispose();

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(150_000)]
    public async Task Each_column_has_the_values_of_the_csv_export(int times)
    {
        var session = _recordings.Seed(times);
        await using var file = await ParquetReader.CreateAsync(await _recordings.ExportAsync(ExportFileType.Parquet, session));
        var csv = _recordings.Csv(session);

        Assert.Equal(["time", "seconds", "AI0", "Tank / inlet", "DIO3"], file.Schema.GetDataFields().Select(f => f.Name));
        var seconds = await Numbers(file, "seconds");
        Assert.Equal(times, seconds.Length);
        foreach (var (name, header) in new[] { ("AI0", "AI0 (V)"), ("Tank / inlet", "Tank / inlet [AI5] (°C)"), ("DIO3", "DIO3 (0/1)") })
        {
            var (at, values) = ResearchRecordings.Filled(seconds, await Numbers(file, name));
            Assert.Equal(csv[header].Seconds, at);
            Assert.Equal(csv[header].Values, values);
        }
    }

    [Theory]
    [InlineData("2026-06-01T09:00:00", "2026-06-01T16:00:00", true)]
    [InlineData("0001-01-01T00:05:00", "0001-01-01T00:05:00", false)]
    public async Task The_time_is_in_utc_unless_the_board_had_no_clock(string start, string expected, bool utc)
    {
        await using var file = await ParquetReader.CreateAsync(
            await _recordings.ExportAsync(ExportFileType.Parquet, _recordings.Seed(3, start: DateTime.Parse(start, CultureInfo.InvariantCulture))));

        var field = Assert.IsType<DateTimeDataField>(file.Schema.GetDataFields()[0]);
        Assert.Equal(utc, field.IsAdjustedToUTC);
        using var group = file.OpenRowGroupReader(0);
        var times = new DateTime[3];
        await group.ReadAsync<DateTime>(field, times);
        var first = DateTime.Parse(expected, CultureInfo.InvariantCulture);
        Assert.Equal(Enumerable.Range(0, 3).Select(i => first.AddMilliseconds(i)), times);
    }

    [Fact]
    public async Task The_file_says_what_was_recorded()
    {
        await using var file = await ParquetReader.CreateAsync(
            await _recordings.ExportAsync(ExportFileType.Parquet, _recordings.Seed(1_000), window: 4));

        var about = file.CustomMetadata;
        Assert.Equal("Pump test °C", about["recording"]);
        Assert.Equal("2026-06-01T09:00:00.0000000-07:00", about["start_time"]);
        Assert.Equal("2500", about["samples"]);
        Assert.Contains("average of 4 samples", about["note"]);
        var channels = JsonDocument.Parse(about["channels"]).RootElement;
        Assert.Equal(3, channels.GetArrayLength());
        Assert.Equal(["Tank / inlet", "Tank / inlet", "°C", "AI5", "analog", "Kiln rig", ResearchRecordings.SERIAL],
            new[] { "column", "name", "unit", "input", "kind", "device", "serial_number" }.Select(p => channels[1].GetProperty(p).GetString()));
        Assert.Equal(1_000, channels[1].GetProperty("sample_rate_hz").GetDouble());
        Assert.False(channels[2].TryGetProperty("unit", out _));
    }

    [Fact]
    public async Task Two_devices_share_the_table_in_the_order_of_time()
    {
        var session = _recordings.Seed(500, boards: 2);
        await using var file = await ParquetReader.CreateAsync(await _recordings.ExportAsync(ExportFileType.Parquet, session));
        var csv = _recordings.Csv(session);

        Assert.Equal(["time", "seconds", "Kiln rig AI0", "Kiln rig Tank / inlet", "Kiln rig DIO3", "Nyquist 1 F6F1 AI0"],
            file.Schema.GetDataFields().Select(f => f.Name));
        var seconds = await Numbers(file, "seconds");
        Assert.Equal(seconds.Order(), seconds);
        foreach (var (name, header) in new[] { ("Kiln rig AI0", "Kiln rig · AI0 (V)"), ("Nyquist 1 F6F1 AI0", "Nyquist 1 F6F1 · AI0 (V)") })
        {
            var (at, values) = ResearchRecordings.Filled(seconds, await Numbers(file, name));
            Assert.Equal(csv[header].Seconds, at);
            Assert.Equal(csv[header].Values, values);
        }
    }

    [Fact]
    public async Task A_column_can_be_empty_or_have_one_value_or_only_different_ones()
    {
        const int ROWS = 40_000;
        Func<int, double>[] columns = [_ => double.NaN, _ => 7.5, row => row == ROWS - 1 ? 1 : double.NaN, row => row * 0.1, row => row % 129];
        var path = Path.Combine(_recordings.Root, "a.parquet");
        await using (var output = File.Create(path))
        {
            var writer = new ParquetFile(output, [.. columns.Select((_, i) => new ParquetFile.Column($"c{i}", ParquetFile.ColumnKind.OptionalNumber))]);
            for (var group = 0; group < 20; group++)
            {
                writer.Add(ROWS, [.. columns.Select(c => (Func<int, ulong>)(row => BitConverter.DoubleToUInt64Bits(c(row))))]);
            }

            writer.Finish([], "test");
        }

        await using var file = await ParquetReader.CreateAsync(path);
        Assert.Equal(20, file.RowGroupCount);
        for (var c = 0; c < columns.Length; c++)
        {
            var values = await Numbers(file, $"c{c}");
            Assert.Equal(Enumerable.Range(0, ROWS).Select(columns[c]), values[..ROWS]);
            Assert.Equal(values[..ROWS], values[^ROWS..]);
        }
    }

    [PythonTheory]
    [InlineData(1, 1)]
    [InlineData(150_000, 1)]
    [InlineData(70_000, 2)]
    public async Task Pyarrow_and_duckdb_read_the_same(int times, int boards)
    {
        var session = _recordings.Seed(times, boards);
        ResearchRecordings.CheckWithPython(_recordings.ExportCsv(session), await _recordings.ExportAsync(ExportFileType.Parquet, session));
    }

    /// <summary>A column of numbers, with NaN where the file has no value.</summary>
    private static async Task<double[]> Numbers(ParquetReader file, string name)
    {
        var field = file.Schema.GetDataFields().Single(f => f.Name == name);
        var all = new List<double>();
        for (var i = 0; i < file.RowGroupCount; i++)
        {
            using var group = file.OpenRowGroupReader(i);
            if (field.IsNullable)
            {
                var values = new double?[group.RowCount];
                await group.ReadAsync<double>(field, values);
                all.AddRange(values.Select(v => v ?? double.NaN));
            }
            else
            {
                var values = new double[group.RowCount];
                await group.ReadAsync<double>(field, values);
                all.AddRange(values);
            }
        }

        return [.. all];
    }
}
