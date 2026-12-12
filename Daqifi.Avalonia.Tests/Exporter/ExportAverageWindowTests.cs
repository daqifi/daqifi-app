using System.Globalization;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// Pins what the dialog's <b>Average Every "N" Samples</b> means: one averaged row for each N rows
/// of the <b>All Samples</b> export, whatever the channel count (issue #997).
///
/// <para>
/// The regression: Daqifi.Core 2.1.0 counts its window in samples of ALL channels together, and the
/// app passed it N unchanged. A 6-channel session with N = 5 gave 354 rows of RAW values, one empty
/// cell in each row, and some timestamps two times — more rows than the 295 of the All Samples
/// export. <c>OptimizedLoggingSessionExporter.CoreAverageWindow</c> works around it until the app
/// takes up daqifi/daqifi-core#1184.
/// </para>
///
/// <para>
/// When that Core release counts timestamps itself, the workaround makes every window six times
/// too long and <see cref="One_device_six_channels"/> fails. That failure is the signal to delete
/// the workaround, not to change these expectations.
/// </para>
///
/// <para>
/// Every case compares the averaged export with the All Samples export of the same session, read
/// from a real SQLite database by the production sample source: each averaged row has the time of
/// the last row of its window, and each cell is the mean of the channel's values in the window
/// (empty when the window has none).
/// </para>
/// </summary>
public sealed class ExportAverageWindowTests : IDisposable
{
    private const int SessionId = 1;
    private static readonly DateTime Start = new(2026, 12, 11, 14, 0, 41, DateTimeKind.Utc);
    private const long TenMs = 10 * TimeSpan.TicksPerMillisecond;

    private readonly string _root;
    private readonly IDbContextFactory<LoggingContext> _contexts;

    public ExportAverageWindowTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "daqifi-export-average-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _contexts = TestDatabase.Contexts(Path.Combine(_root, "DAQiFiDatabase.db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort — a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    /// <summary>
    /// The session from the issue: AI0, AI1 and DIO0–DIO3 of one device, each sampled at every
    /// timestamp. N = 1, 2, 10 and the reported 5, each with a last window shorter than N where N does
    /// not divide 23, plus the issue's own 295 rows.
    /// </summary>
    [Theory]
    [InlineData(23, 1)]
    [InlineData(23, 2)]
    [InlineData(23, 5)]
    [InlineData(23, 10)]
    [InlineData(295, 5)]
    public void One_device_six_channels(int rowCount, int window)
    {
        string[] channels = ["AI0", "AI1", "DIO0", "DIO1", "DIO2", "DIO3"];
        Seed(Enumerable.Range(0, rowCount).SelectMany(r => channels.Select((name, c) => new DataSample
        {
            DeviceName = "Nyquist",
            Color = "#FF0288D1",
            DeviceSerialNo = "SERIAL-1",
            ChannelName = name,
            Type = c < 2 ? ChannelType.Analog : ChannelType.Digital,
            TimestampTicks = Start.Ticks + r * TenMs,
            // Sums exactly in binary, so a mean has one right text. Volts, or 0 and 1.
            Value = c < 2 ? r * 0.25 + c : (r + c) % 2,
        })));

        var (all, averaged) = Export(window);

        Assert.Equal(rowCount, all.Count);
        Assert.All(averaged, row => Assert.DoesNotContain(string.Empty, row));
        Assert.Equal(Expected(all, window), averaged);
    }

    /// <summary>
    /// A session recorded before #1037 can end with a part of a frame: the stop came between two
    /// channels, and only the first channels of the last frame were saved. The last window is then
    /// shorter, and every window before it still holds N rows.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public void A_session_that_ends_with_a_part_of_a_frame(int window)
    {
        string[] channels = ["AI0", "AI1", "DIO0", "DIO1", "DIO2", "DIO3"];
        const int rowCount = 23;
        Seed(Enumerable.Range(0, rowCount).SelectMany(r => channels
            .Take(r == rowCount - 1 ? 3 : channels.Length)
            .Select((name, c) => new DataSample
            {
                DeviceName = "Nyquist",
                Color = "#FF0288D1",
                DeviceSerialNo = "SERIAL-1",
                ChannelName = name,
                Type = c < 2 ? ChannelType.Analog : ChannelType.Digital,
                TimestampTicks = Start.Ticks + r * TenMs,
                Value = c < 2 ? r * 0.25 + c : (r + c) % 2,
            })));

        var (all, averaged) = Export(window);

        Assert.Equal(rowCount, all.Count);
        Assert.Equal(3, all[^1].Count(cell => cell.Length == 0));
        // At N = 2 the last window holds the part frame alone, so its empty cells stay empty.
        Assert.Equal(Expected(all, window), averaged);
    }

    /// <summary>
    /// Two devices with their own timestamps, alternating every 10 ms, so each timestamp holds ONE
    /// sample of the session's two channels. A window of N × channels samples would merge readings
    /// taken at different times — even at N = 1 (review of PR #1005) — so a window must still be N
    /// rows here.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Two_devices_with_their_own_timestamps(int window)
    {
        Seed(Enumerable.Range(0, 8).Select(r => new DataSample
        {
            DeviceName = "Nyquist",
            Color = "#FF0288D1",
            DeviceSerialNo = r % 2 == 0 ? "SERIAL-1" : "SERIAL-2",
            ChannelName = "AI0",
            Type = ChannelType.Analog,
            TimestampTicks = Start.Ticks + r * TenMs,
            Value = r * 0.5,
        }));

        var (all, averaged) = Export(window);

        Assert.Equal(8, all.Count);
        Assert.Equal(Expected(all, window), averaged);
    }

    /// <summary>
    /// One device whose AI1 is missing at every third timestamp. N = 1 is the All Samples export
    /// whatever the frames hold; a window of one SAMPLE split each full timestamp over two rows.
    /// </summary>
    [Fact]
    public void N_1_is_the_all_samples_export_when_a_frame_misses_a_channel()
    {
        Seed(Enumerable.Range(0, 9).SelectMany(r => new[] { "AI0", "AI1" }
            .Where(name => name == "AI0" || r % 3 != 1)
            .Select(name => new DataSample
            {
                DeviceName = "Nyquist",
                Color = "#FF0288D1",
                DeviceSerialNo = "SERIAL-1",
                ChannelName = name,
                Type = ChannelType.Analog,
                TimestampTicks = Start.Ticks + r * TenMs,
                Value = r + (name == "AI1" ? 0.5 : 0),
            })));

        var (all, averaged) = Export(1);

        Assert.Equal(all, averaged);
    }

    /// <summary>The window in samples never overflows <c>int</c>: the box takes any whole number up to it.</summary>
    [Theory]
    [InlineData(5, 6, 30)]
    [InlineData(int.MaxValue, 6, int.MaxValue)]
    public void The_window_in_samples_is_clamped(int rows, int channels, int expected) =>
        Assert.Equal(expected, OptimizedLoggingSessionExporter.SamplesInRows(rows, channels));

    /// <summary>
    /// The averaged rows that N = <paramref name="window"/> must give, computed from the All Samples
    /// rows: the time of each window's last row, and per column the mean of the non-empty cells.
    /// Values are summed in row order, as the exporter sums them, and written as it writes them.
    /// </summary>
    private static List<string[]> Expected(List<string[]> all, int window) =>
    [
        .. all.Chunk(window).Select(rows => (string[])
        [
            rows[^1][0],
            .. Enumerable.Range(1, rows[0].Length - 1).Select(c =>
            {
                var values = rows.Where(r => r[c].Length > 0)
                    .Select(r => double.Parse(r[c], CultureInfo.InvariantCulture))
                    .ToList();
                return values.Count == 0
                    ? string.Empty
                    : (values.Aggregate(0.0, (sum, v) => sum + v) / values.Count).ToString("G", CultureInfo.InvariantCulture);
            }),
        ]),
    ];

    private (List<string[]> All, List<string[]> Averaged) Export(int window)
    {
        var exporter = new OptimizedLoggingSessionExporter(_contexts) { LocalZone = TimeZoneInfo.Utc };
        var session = new LoggingSession { ID = SessionId };
        var allPath = Path.Combine(_root, "all.csv");
        var averagedPath = Path.Combine(_root, "averaged.csv");

        Assert.True(exporter.ExportLoggingSession(
            session, allPath, exportRelativeTime: false, null!, CancellationToken.None, 0, 1));
        Assert.True(exporter.ExportAverageSamples(
            session, averagedPath, window, exportRelativeTime: false, null!, CancellationToken.None, 0, 1));

        return (Rows(allPath), Rows(averagedPath));
    }

    private void Seed(IEnumerable<DataSample> samples)
    {
        using var context = _contexts.CreateDbContext();
        context.Sessions.Add(new LoggingSession { ID = SessionId, Name = "Average", SessionStart = Start });
        foreach (var sample in samples)
        {
            sample.LoggingSessionID = SessionId;
            context.Samples.Add(sample);
        }

        context.SaveChanges();
    }

    /// <summary>
    /// The data rows of a CSV, split into cells. The delimiter is the user's setting, so it is read
    /// from the header, right after the <c>Time</c> heading.
    /// </summary>
    private static List<string[]> Rows(string path)
    {
        var lines = File.ReadAllLines(path);
        var delimiter = lines[0]["Time".Length];
        return [.. lines.Skip(1).Select(l => l.Split(delimiter))];
    }
}
