using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter.SharedPage;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>The export of a stored session as one HTML file, from the database to the file.</summary>
public sealed class SharedPageExporterTests : IDisposable
{
    private const string SERIAL = "9090539562006014104";
    private const string SHOWN_SERIAL = "7E2815916200E898";
    private const string HOST_NAME = "NYQUIST-7E31";
    private const string LABEL = "Bench 4 left";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "daqifi-shared-page-" + Guid.NewGuid().ToString("N"));
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private int _nextSessionId;

    public SharedPageExporterTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "db"));
        _contexts = TestDatabase.Contexts(Path.Combine(_root, "db", "DAQiFiDatabase.db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private string[] Files => Directory.GetFiles(_root).Select(f => Path.GetFileName(f)!).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_board_is_in_the_file_only_when_the_user_asks(bool includeBoard)
    {
        var text = (await ExportAsync(Seed("Pump test"), includeBoard)).Everything();

        Assert.Contains("Pump test", text);
        Assert.Equal(!includeBoard, text.Contains("left out by the sender", StringComparison.Ordinal));
        // As the app shows it, and never as the app stores it.
        Assert.Equal(includeBoard, text.Contains(SHOWN_SERIAL, StringComparison.Ordinal));
        Assert.DoesNotContain(SERIAL, text);
        Assert.Equal(includeBoard, text.Contains(LABEL, StringComparison.Ordinal));
        Assert.DoesNotContain(HOST_NAME, text);
    }

    /// <summary>The same offset as in the CSV: the stored one, else that of the zone of this computer.</summary>
    [Theory]
    [InlineData(345, "UTC+05:45")]
    [InlineData(-210, "UTC-03:30")]
    [InlineData(null, "UTC-06:00")]
    [InlineData(5000, "UTC-06:00")]
    public async Task The_page_gives_the_offset_that_the_session_stores(int? stored, string expected)
    {
        var page = await ExportAsync(Seed("Pump test", utcOffsetMinutes: stored));

        Assert.Contains($"2026-06-01 09:00:00 ({expected})", page.Html.Replace("&#43;", "+", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_page_that_gets_too_long_leaves_what_was_there()
    {
        var path = Path.Combine(_root, "Long.html");
        await File.WriteAllTextAsync(path, "keep me");

        await Assert.ThrowsAsync<SharedPageTooLongException>(() => new SharedPageExporter(_contexts) { MaxBytes = 20_000 }
            .ExportAsync(Seed("Long"), path, includeBoard: false, replaceExisting: true));

        Assert.Equal(["Long.html"], Files);
        Assert.Equal("keep me", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task A_cancelled_page_leaves_no_file()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SharedPageExporter(_contexts)
            .ExportAsync(Seed("Pump test"), Path.Combine(_root, "a.html"), false, false, cancellationToken: cancel.Token));

        Assert.Empty(Files);
    }

    [Fact]
    public async Task A_session_with_no_samples_makes_no_file()
    {
        Assert.Null(await new SharedPageExporter(_contexts).ExportAsync(Seed("Empty", samples: 0), Path.Combine(_root, "a.html"), false, false));
        Assert.Empty(Files);
    }

    [Fact]
    public async Task A_file_that_appeared_is_not_replaced()
    {
        var path = Path.Combine(_root, "a.html");
        await File.WriteAllTextAsync(path, "keep me");

        await Assert.ThrowsAnyAsync<IOException>(() => new SharedPageExporter(_contexts).ExportAsync(Seed("Pump test"), path, false, replaceExisting: false));

        Assert.Equal(["a.html"], Files);
        Assert.Equal("keep me", await File.ReadAllTextAsync(path));
    }

    /// <summary>
    /// The page and the Logged Data plot must agree on where the signal has a gap, so the page repeats the
    /// rule of the plot. These steps are at both sides of each limit of that rule.
    /// </summary>
    [Theory]
    [InlineData(1000)]
    [InlineData(100)]
    [InlineData(50)]
    [InlineData(1)]
    public void The_gaps_are_the_gaps_of_the_logged_data_plot(int hz)
    {
        var random = new Random(hz);
        for (var run = 0; run < 200; run++)
        {
            var period = TimeSpan.TicksPerSecond / hz * (run % 3 == 0 ? 3 : 1); // the stored rate can be too high
            var count = random.Next(1, 700);
            var ticks = new List<long> { 0 };
            for (var i = 1; i < count; i++)
            {
                var step = random.Next(20) switch
                {
                    0 => 2 * period,
                    1 => 2 * period + TimeSpan.TicksPerMillisecond,
                    2 => 2 * period - TimeSpan.TicksPerMillisecond,
                    3 => random.Next(3, 50) * period,
                    4 => 0,
                    _ => period,
                };
                ticks.Add(ticks[^1] + step);
            }

            var mine = new SharedPageGaps(hz);
            ticks.ForEach(mine.Add);

            var plot = new LoggedPlotGaps();
            var finder = new LoggedPlotGaps.Finder(hz);
            var points = ticks.Select(t => new DataPoint(t / (double)TimeSpan.TicksPerMillisecond, 0)).ToList();
            for (var i = 1; i < points.Count; i++) { finder.Add(points[i - 1].X, points[i].X); }
            finder.Finish(plot, ("s", "c"));
            var shown = plot.Apply(("s", "c"), points);
            var breaks = shown.Where((_, i) => i > 0 && !shown[i - 1].IsDefined()).Select(p => p.X).ToList();

            Assert.Equal(breaks, mine.Finish().Select(g => g.Right / (double)TimeSpan.TicksPerMillisecond));
        }
    }

    private async Task<PageFile> ExportAsync(LoggingSession session, bool includeBoard = false)
    {
        var path = Path.Combine(_root, "page.html");
        var exporter = new SharedPageExporter(_contexts) { LocalZone = TimeZoneInfo.FindSystemTimeZoneById("America/Denver") };
        Assert.NotNull(await exporter.ExportAsync(session, path, includeBoard, replaceExisting: true));
        Assert.Equal(["page.html"], Files);
        return new PageFile(await File.ReadAllTextAsync(path));
    }

    private LoggingSession Seed(string name, int samples = 500, int? utcOffsetMinutes = null)
    {
        var start = new DateTime(2026, 6, 1, 9, 0, 0);
        using var context = _contexts.CreateDbContext();
        var session = new LoggingSession { ID = ++_nextSessionId, Name = name, SessionStart = start, SampleCount = samples, UtcOffsetMinutes = utcOffsetMinutes };
        context.Sessions.Add(session);
        context.SaveChanges();
        context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
        {
            LoggingSessionID = session.ID, DeviceSerialNo = SERIAL, DeviceName = HOST_NAME, DeviceLabel = LABEL, SamplingFrequencyHz = 100,
        });
        for (var i = 0; i < samples; i++)
        {
            context.Samples.Add(new DataSample
            {
                LoggingSessionID = session.ID, DeviceName = HOST_NAME, DeviceSerialNo = SERIAL, ChannelName = "AI0", Color = "#FFD32F2F",
                Type = ChannelType.Analog, TimestampTicks = start.AddMilliseconds(i * 10).Ticks, Value = Math.Sin(i),
            });
        }

        context.SaveChanges();
        return new LoggingSession { ID = session.ID, Name = name };
    }
}
