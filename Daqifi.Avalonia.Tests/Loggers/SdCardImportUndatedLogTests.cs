using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Messages;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// A log whose name states no date starts at the time of the import. Core gives that time in UTC,
/// and the app stores clock readings, so the samples were off from their session's start, and from
/// the time an absolute export writes, by the UTC offset of the computer.
/// </summary>
/// <remarks>
/// The importer's zone is set to one with a half-hour offset that is not the zone of a machine that
/// runs the tests, so the result does not depend on that machine.
/// </remarks>
public sealed class SdCardImportUndatedLogTests : IDisposable
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone(
        "Test-09:30", new TimeSpan(-9, -30, 0), "Test-09:30", "Test-09:30");

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-import-undated-" + Guid.NewGuid().ToString("N"));

    /// <summary>What the last import told the user.</summary>
    private string _guidance = "";

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public SdCardImportUndatedLogTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(Factory(), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Theory]
    [InlineData("pump test.bin")]
    [InlineData("pump-1.bin")] // a name that a user can give, not a part of a recording
    public async Task A_log_with_no_date_in_its_name_starts_at_the_clock_time_of_the_import(string name)
    {
        var before = Clock();
        var (session, times) = await ImportAsync(name);
        var after = Clock();

        Assert.InRange(session.SessionStart, before, after);
        Assert.InRange(times[0], before, after);
        Assert.Equal(TimeSpan.FromSeconds(1), times[1] - times[0]);
        Assert.Equal((int)Zone.GetUtcOffset(DateTimeOffset.UtcNow).TotalMinutes, session.UtcOffsetMinutes);
    }

    [Fact]
    public async Task A_log_with_a_date_in_its_name_keeps_that_time()
    {
        var (session, times) = await ImportAsync("log_20261223_101010.bin");

        var start = new DateTime(2026, 12, 23, 10, 10, 10);
        Assert.Equal(start, session.SessionStart);
        Assert.DoesNotContain("part", session.Name, StringComparison.Ordinal);
        Assert.Empty(_guidance.Replace(SdCardImportGuidance.AnalogNamesByPosition, "", StringComparison.Ordinal));
        Assert.Equal([start, start.AddSeconds(1), start.AddSeconds(2)], times);
        Assert.Null(session.UtcOffsetMinutes); // the clock of the device, in a zone that nothing names
    }

    /// <summary>
    /// #1643: the name of a later part has the start of the recording. The session says which part it is, and
    /// the user is told what its times mean.
    /// </summary>
    [Theory]
    [InlineData("log_20261223_101010-1.bin", 2)]
    [InlineData("log_20261223_101010-12.bin", 13)]
    public async Task A_later_part_of_a_recording_has_its_start_and_says_which_part_it_is(string name, int part)
    {
        var (session, times) = await ImportAsync(name);

        var start = new DateTime(2026, 12, 23, 10, 10, 10);
        Assert.Equal(start, session.SessionStart);
        Assert.Equal([start, start.AddSeconds(1), start.AddSeconds(2)], times);
        Assert.Null(session.UtcOffsetMinutes);
        Assert.StartsWith($"SD Import - log_20261223_101010 (part {part})", session.Name, StringComparison.Ordinal);
        Assert.Contains(SdCardImportGuidance.LaterPartOfARecording, _guidance, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("log_20261223_101010.bin")]
    [InlineData("log_20261223_101010-0.bin")]
    [InlineData("log_20261223_101010-01.bin")]
    [InlineData("log_20261223_101010-10000.bin")]
    [InlineData("log_20261323_101010-1.bin")] // no month 13
    [InlineData("pump-1.bin")]
    [InlineData("")]
    [InlineData(null)]
    public void Another_name_is_no_later_part(string? name) => Assert.Null(SdCardLogPart.Of(name));

    private static DateTime Clock() => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Zone);

    /// <summary>Imports a log of three readings, one second apart, and returns what is stored.</summary>
    private async Task<(LoggingSession Session, List<DateTime> Times)> ImportAsync(string name)
    {
        var path = Path.Combine(_directory, name);
        await using (var stream = File.Create(path))
        {
            new DaqifiOutMessage { TimestampFreq = 1_000, AnalogInPortNum = 1 }.WriteDelimitedTo(stream);
            for (uint i = 1; i <= 3; i++)
            {
                var message = new DaqifiOutMessage { MsgTimeStamp = i * 1_000 };
                message.AnalogInDataFloat.Add(i);
                message.WriteDelimitedTo(stream);
            }
        }

        var importer = new SdCardSessionImporter(Factory(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, new RecordingAppLogger())
        {
            LocalZone = Zone,
        };
        var result = await importer.ImportFromFileAsync(path);
        _guidance = result.OutcomeGuidance;

        using var context = Factory().CreateDbContext();
        var times = context.Samples.Where(s => s.LoggingSessionID == result.Session.ID)
            .OrderBy(s => s.TimestampTicks).Select(s => s.TimestampTicks).ToList();
        return (context.Sessions.Single(s => s.ID == result.Session.ID), [.. times.Select(t => new DateTime(t))]);
    }

    private IDbContextFactory<LoggingContext> Factory() => TestDatabase.Contexts(DatabasePath);
}
