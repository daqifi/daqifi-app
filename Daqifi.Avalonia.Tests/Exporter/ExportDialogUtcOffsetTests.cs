using System.Globalization;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// The export dialog writes each absolute time with the UTC offset it has in the user's zone at
/// that time, so the file says which zone it uses (issue #830, daqifi-core#1103). Issue #830: the
/// header named the offset at year 1, so a Denver summer session said UTC-07:00, not UTC-06:00.
/// </summary>
/// <remarks>
/// Every case sets <see cref="ExportDialogViewModel.LocalZone"/> to America/Denver, so the result
/// does not depend on the zone of the machine that runs the test.
/// </remarks>
public sealed class ExportDialogUtcOffsetTests : IDisposable
{
    private static readonly TimeZoneInfo Denver = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "daqifi-export-utc-offset-" + Guid.NewGuid().ToString("N"));

    private readonly IDbContextFactory<LoggingContext> _contexts;

    public ExportDialogUtcOffsetTests()
    {
        Directory.CreateDirectory(_root);
        _contexts = TestDatabase.Contexts(Path.Combine(_root, "DAQiFiDatabase.db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    public static TheoryData<int, string> Months => new()
    {
        { 7, "-06:00" },   // MDT
        { 12, "-07:00" },  // MST
    };

    [Theory]
    [MemberData(nameof(Months))]
    public async Task A_single_session_export_names_the_offset_at_the_session_start(int month, string expected)
    {
        var session = Seed(month);
        var destination = Path.Combine(_root, "single.csv");

        var viewModel = new ExportDialogViewModel(_contexts, session.ID, _ => session.Name)
        {
            ExportFilePath = destination,
            LocalZone = Denver,
        };
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        AssertOffset(expected, destination);
    }

    [Theory]
    [MemberData(nameof(Months))]
    public async Task An_averaged_export_names_the_offset_at_the_session_start(int month, string expected)
    {
        var session = Seed(month);
        var destination = Path.Combine(_root, "averaged.csv");

        var viewModel = new ExportDialogViewModel(_contexts, session.ID, _ => session.Name)
        {
            ExportFilePath = destination,
            ExportAllSelected = false,
            ExportAverageSelected = true,
            AverageQuantityText = "2",
            LocalZone = Denver,
        };
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        AssertOffset(expected, destination);
    }

    /// <summary>Export All: each file has the offset of its own session's times.</summary>
    [Fact]
    public async Task Export_all_names_each_sessions_own_offset()
    {
        var july = Seed(7);
        var december = Seed(12);
        var destination = Path.Combine(_root, "all");

        var viewModel = new ExportDialogViewModel(_contexts, new[] { july, december }) { LocalZone = Denver };
        await viewModel.ExportToDirectoryAsync(destination);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        AssertOffset("-06:00", Path.Combine(destination, july.Name + ".csv"));
        AssertOffset("-07:00", Path.Combine(destination, december.Name + ".csv"));
    }

    /// <summary>
    /// A recording's samples are the clock reading of its start plus the time since then, so after a
    /// daylight-saving change they are still readings at the offset of the start. The file must name
    /// the instants the samples were taken at: each row an hour after the row before it. The clocks go
    /// back on 2026-11-01 at 02:00 and forward on 2026-03-08 at 02:00.
    /// </summary>
    [Theory]
    [InlineData("2026-10-31T22:00:00", -6, true, 1)]
    [InlineData("2026-10-31T22:00:00", -6, false, 1)]
    [InlineData("2026-10-31T22:00:00", -6, false, 2)]
    [InlineData("2026-03-07T22:00:00", -7, true, 1)]
    [InlineData("2026-03-07T22:00:00", -7, false, 1)]
    public void A_recording_across_a_daylight_saving_change_keeps_the_offset_of_its_start(
        string startClock, int startOffset, bool inMemory, int averageWindow)
    {
        var start = DateTime.Parse(startClock, CultureInfo.InvariantCulture);
        var samples = Enumerable.Range(0, 8).Select(hour => new DataSample
        {
            LoggingSessionID = 1,
            DeviceName = "Nq1",
            DeviceSerialNo = "59544",
            ChannelName = "AI0",
            Color = "#FF0288D1",
            Type = ChannelType.Analog,
            TimestampTicks = start.AddHours(hour).Ticks,
            Value = hour,
        }).ToList();
        using (var context = _contexts.CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession { ID = 1, Name = "Overnight", SessionStart = start });
            context.Samples.AddRange(samples);
            context.SaveChanges();
        }

        var session = inMemory
            ? new LoggingSession { ID = 1, Name = "Overnight", DataSamples = samples }
            : new LoggingSession { ID = 1, Name = "Overnight" };
        var path = Path.Combine(_root, "overnight.csv");
        Assert.True(new OptimizedLoggingSessionExporter(_contexts) { LocalZone = Denver }.ExportAverageSamples(
            session, path, averageWindow, false, null!, CancellationToken.None, 0, 1));

        var times = File.ReadLines(path).Skip(1)
            .Select(l => DateTimeOffset.Parse(l[..l.IndexOfAny([',', ';'])], CultureInfo.InvariantCulture))
            .ToList();
        var first = new DateTimeOffset(start, TimeSpan.FromHours(startOffset));
        Assert.Equal(
            Enumerable.Range(0, 8).Where(hour => hour % averageWindow == averageWindow - 1).Select(hour => first.AddHours(hour)),
            times);
        Assert.All(times, t => Assert.Equal(first.Offset, t.Offset));
    }

    /// <summary>
    /// A recording from Berlin, or from the first pass of the repeated autumn hour, that is exported in Denver.
    /// A session with no offset, or with one that no file can have, gets the one of this computer as before.
    /// </summary>
    [Theory]
    [InlineData(7, 120, "+02:00")]
    [InlineData(12, 330, "+05:30")]
    [InlineData(12, 0, "+00:00")]
    [InlineData(12, null, "-07:00")]
    [InlineData(12, 100_000, "-07:00")]
    public void The_offset_that_the_session_stores_goes_into_the_file(int month, int? minutes, string expected)
    {
        var session = Seed(month);
        using (var context = _contexts.CreateDbContext())
        {
            context.Sessions.ExecuteUpdate(s => s.SetProperty(x => x.UtcOffsetMinutes, minutes));
        }

        var path = Path.Combine(_root, "stored.csv");
        var exporter = new OptimizedLoggingSessionExporter(_contexts) { LocalZone = Denver };
        Assert.True(exporter.ExportLoggingSession(session, path, false, null!, CancellationToken.None, 0, 1));
        AssertOffset(expected, path);
        Assert.True(exporter.ExportAverageSamples(session, path, 2, false, null!, CancellationToken.None, 0, 1, replaceExisting: true));
        AssertOffset(expected, path);
    }

    /// <summary>
    /// The time column keeps Core's <c>Time</c> header, and the first time is the stored local
    /// wall-clock time (not moved) with <paramref name="offset"/> after it. No cell here holds either delimiter
    /// the setting allows.
    /// </summary>
    private static void AssertOffset(string offset, string path)
    {
        var lines = File.ReadLines(path).Take(2).ToList();
        Assert.Equal("Time", lines[0][..lines[0].IndexOfAny([',', ';'])]);
        var time = lines[1][..lines[1].IndexOfAny([',', ';'])];
        // An averaged row has the time of the last sample in its window: 21:52:00.010.
        Assert.Contains("T21:52:00.0", time, StringComparison.Ordinal);
        Assert.EndsWith(offset, time, StringComparison.Ordinal);
    }

    /// <summary>
    /// One session that starts on the 5th of <paramref name="month"/> 2026 at 21:52 local time, as
    /// the database stores it. Returns the detached row the session list hands the dialog: ID and
    /// name only, as in the app.
    /// </summary>
    private LoggingSession Seed(int month)
    {
        var start = new DateTime(2026, month, 5, 21, 52, 0);
        using var context = _contexts.CreateDbContext();
        var session = new LoggingSession { ID = month, Name = "Session " + month, SessionStart = start };
        context.Sessions.Add(session);
        for (var i = 0; i < 2; i++)
        {
            context.Samples.Add(new DataSample
            {
                LoggingSessionID = month,
                DeviceName = "Nq1",
                DeviceSerialNo = "59544",
                ChannelName = "AI0",
                Color = "#FF0288D1",
                Type = ChannelType.Analog,
                TimestampTicks = start.AddMilliseconds(10 * i).Ticks,
                Value = i,
            });
        }

        context.SaveChanges();
        return new LoggingSession { ID = session.ID, Name = session.Name };
    }
}
