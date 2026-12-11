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
/// export. <see cref="OptimizedLoggingSessionExporter.CoreAverageWindow"/> works around it until the
/// app takes up daqifi/daqifi-core#1184.
/// </para>
///
/// <para>
/// When that Core release counts timestamps itself, the workaround makes every window six times
/// too long and <see cref="Averaging_N_rows_writes_one_row_per_N_rows_of_the_all_samples_export"/>
/// fails. That failure is the signal to delete the workaround, not to change these expectations.
/// </para>
///
/// <para>
/// The session is the one from the issue: AI0 and AI1 plus DIO0–DIO3, every channel sampled at
/// every timestamp (one device frame), stored in a real SQLite database and read back by the
/// production sample source.
/// </para>
/// </summary>
public sealed class ExportAverageWindowTests : IDisposable
{
    private const int SessionId = 1;
    private static readonly string[] Channels = ["AI0", "AI1", "DIO0", "DIO1", "DIO2", "DIO3"];
    private static readonly DateTime Start = new(2026, 12, 11, 14, 0, 41, DateTimeKind.Utc);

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
    /// N = 1, 2, 10 and the reported 5, each with a last window shorter than N where N does not divide
    /// the row count, plus the issue's own 295 rows. Each averaged row has a value in every cell, each
    /// value is the channel's mean over the window, and its time is the time of the window's last
    /// row, as the All Samples export writes it.
    /// </summary>
    [Theory]
    [InlineData(23, 1)]
    [InlineData(23, 2)]
    [InlineData(23, 5)]
    [InlineData(23, 10)]
    [InlineData(295, 5)]
    public void Averaging_N_rows_writes_one_row_per_N_rows_of_the_all_samples_export(int rowCount, int window)
    {
        Seed(rowCount);
        var exporter = new OptimizedLoggingSessionExporter(_contexts) { LocalZone = TimeZoneInfo.Utc };
        var session = new LoggingSession { ID = SessionId };
        var allPath = Path.Combine(_root, "all.csv");
        var averagedPath = Path.Combine(_root, "averaged.csv");

        Assert.True(exporter.ExportLoggingSession(
            session, allPath, exportRelativeTime: false, null!, CancellationToken.None, 0, 1));
        Assert.True(exporter.ExportAverageSamples(
            session, averagedPath, window, exportRelativeTime: false, null!, CancellationToken.None, 0, 1));

        var all = Rows(allPath);
        var averaged = Rows(averagedPath);
        Assert.Equal(rowCount, all.Count);
        Assert.Equal((rowCount + window - 1) / window, averaged.Count);

        for (var k = 0; k < averaged.Count; k++)
        {
            var first = k * window;
            var last = Math.Min(rowCount, first + window) - 1;
            var cells = averaged[k];
            Assert.Equal(1 + Channels.Length, cells.Length);
            Assert.Equal(all[last][0], cells[0]);
            for (var c = 0; c < Channels.Length; c++)
            {
                var mean = Enumerable.Range(first, last - first + 1).Average(r => Value(r, c));
                Assert.Equal(mean.ToString("G", CultureInfo.InvariantCulture), cells[1 + c]);
            }
        }
    }

    /// <summary>
    /// The window Core is given: N rows of samples, and never an <c>int</c> overflow (the box takes
    /// any whole number up to <see cref="int.MaxValue"/>).
    /// </summary>
    [Theory]
    [InlineData(5, 6, 30)]
    [InlineData(1, 1, 1)]
    [InlineData(int.MaxValue, 6, int.MaxValue)]
    public void The_core_window_is_N_rows_of_samples(int rows, int channels, int expected) =>
        Assert.Equal(expected, OptimizedLoggingSessionExporter.CoreAverageWindow(rows, channels));

    /// <summary>
    /// A value for each row and channel that sums exactly in binary, so a mean has one right text.
    /// The analog channels carry volts; the digital ones 0 or 1.
    /// </summary>
    private static double Value(int row, int channel) =>
        channel < 2 ? row * 0.25 + channel : (row + channel) % 2;

    private void Seed(int rowCount)
    {
        using var context = _contexts.CreateDbContext();
        context.Sessions.Add(new LoggingSession { ID = SessionId, Name = "Average", SessionStart = Start });
        for (var r = 0; r < rowCount; r++)
        {
            for (var c = 0; c < Channels.Length; c++)
            {
                context.Samples.Add(new DataSample
                {
                    LoggingSessionID = SessionId,
                    DeviceName = "Nyquist",
                    DeviceSerialNo = "SERIAL-1",
                    ChannelName = Channels[c],
                    Color = "#FF0288D1",
                    Type = c < 2 ? ChannelType.Analog : ChannelType.Digital,
                    TimestampTicks = Start.Ticks + r * 10 * TimeSpan.TicksPerMillisecond,
                    Value = Value(r, c),
                });
            }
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
