using System.Globalization;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #662: a recording with gaps looked complete in Logged Data. The recording stores the number and the length
/// of the gaps that Core found in its devices' streams, and the row shows a GAPS chip.
/// </summary>
/// <remarks>Each frame goes through Core's real decode, so each gap is one that Core found. A real manager and writer store it.</remarks>
public sealed class RecordingGapsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-recording-gaps-").FullName;
    private readonly string _path;
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly LoggingManager _manager;
    private readonly DatabaseLogger _writer;
    private readonly List<CoreDecodingHarness> _harnesses = [];

    public RecordingGapsTests()
    {
        _path = Path.Combine(_directory, "DAQiFiDatabase.db");
        _contexts = TestDatabase.Contexts(_path);
        DatabaseMigrator.ApplyMigrations(_contexts, _path);
        _manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml")) { CurrentMode = LoggingMode.Stream };
        _writer = new DatabaseLogger(_contexts);
        _manager.AddLogger(_writer);
    }

    public void Dispose()
    {
        _manager.Active = false;
        foreach (var harness in _harnesses) { harness.Dispose(); }
        _writer.Dispose();
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* best effort: a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    /// <summary>Two gaps, of 3 and 5 periods at 100 Hz. The list has them after a restart, too.</summary>
    [Fact]
    public async Task A_recording_with_gaps_stores_them_and_shows_the_chip()
    {
        var device = Connect();
        Record();
        Feed(device, 0, 1, 2, 3, 6, 7, 8, 9, 14, 15, 16);
        var session = _manager.Session;
        Assert.False(session.HasGaps); // it is not known before the end
        await Stop();

        foreach (var shown in new[] { session, Reload() })
        {
            Assert.Equal(2, shown.GapCount);
            Assert.Equal(0.08, shown.MissingSeconds!.Value, precision: 6);
            Assert.True(shown.HasGaps);
            Assert.Contains("2 gaps, approximately 80 ms in all", shown.GapsTooltip);
            Assert.Contains("2 gaps, approximately 80 ms in all", shown.AccessibilitySummary);
        }
    }

    [Fact]
    public async Task A_recording_with_no_gap_stores_zero_and_shows_no_chip()
    {
        var device = Connect();
        Record();
        Feed(device, 0, 1, 2, 3);
        await Stop();

        var stored = Reload();
        Assert.Equal((0L, 0.0), (stored.GapCount, stored.MissingSeconds));
        Assert.False(stored.HasGaps);
        Assert.Empty(stored.GapsTooltip);
        Assert.DoesNotContain("gap", stored.AccessibilitySummary, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The device's own count starts with the stream. A preview, an earlier recording and one after it have their own gaps.</summary>
    [Fact]
    public async Task A_recording_has_only_the_gaps_between_its_start_and_its_end()
    {
        var device = Connect();
        _manager.IsPreview = true;
        _manager.Active = true;
        Feed(device, 0, 1, 5, 6, 10, 11); // 2 gaps in the preview
        _manager.IsPreview = false; // Record on
        Feed(device, 12, 13, 17, 18);     // 1 gap
        var first = _manager.Session;
        _manager.IsPreview = true;
        await _manager.LastSessionSave;
        Feed(device, 19, 30, 31);
        _manager.IsPreview = false;
        Feed(device, 32, 33);
        var second = _manager.Session;
        await Stop();

        Assert.NotEqual(first.ID, second.ID);
        Assert.Equal((1L, 0.04), (first.GapCount, Math.Round(first.MissingSeconds!.Value, 6)));
        Assert.Equal((0L, 0.0), (second.GapCount, second.MissingSeconds));
    }

    /// <summary>The start of a stream resets the device's own count, before or after the row of the recording exists.</summary>
    [Fact]
    public async Task A_start_of_the_stream_during_the_recording_loses_no_gap()
    {
        var device = Connect();
        Feed(device, 0, 1, 5, 6, 10, 11);
        Record();
        Feed(device, 12, 13, 17);
        device.Device.StopStreaming();
        device.Device.InitializeStreaming();
        Feed(device, 1000, 1001, 1002, 1006);
        await Stop();

        Assert.Equal(2, Reload().GapCount);
    }

    [Fact]
    public async Task Two_devices_are_added_together()
    {
        var one = Connect();
        var two = Connect();
        Record();
        Feed(one, 0, 1, 5, 6);
        Feed(two, 0, 1, 5, 6, 10);
        await Stop();

        var stored = Reload();
        Assert.Equal(3, stored.GapCount);
        Assert.Equal(0.12, stored.MissingSeconds!.Value, precision: 6);
    }

    /// <summary>A database of the version before this one: its recordings open, with "not known" and no chip.</summary>
    [Fact]
    public void A_recording_of_an_earlier_version_has_no_count_and_no_chip()
    {
        var old = Path.Combine(_directory, "old.db");
        var contexts = TestDatabase.Contexts(old);
        using (var context = contexts.CreateDbContext())
        {
            context.GetInfrastructure().GetRequiredService<IMigrator>().Migrate("20261206000000_AddSessionDeviceLabel");
            context.Database.ExecuteSqlRaw(
                "INSERT INTO Sessions (ID, SessionStart, Name, Status, SampleCount, AnalogValuesAreRawCounts) VALUES (1, '2026-01-01 00:00:00', 'Old', 0, 1, 0); " +
                "INSERT INTO Samples (LoggingSessionID, Value, TimestampTicks, DeviceName, ChannelName, DeviceSerialNo, Color, Type) " +
                "VALUES (1, 2.5, 638000000000000000, 'Nq1', 'AI0', 'S', '#FF0000', 0);");
        }

        DatabaseMigrator.ApplyMigrations(contexts, old);

        var session = Assert.Single(new LoggingManager(contexts, Path.Combine(_directory, "p.xml")).LoadPersistedLoggingSessions());
        Assert.Equal(("Old", 1L), (session.Name, session.SampleCount));
        Assert.Null(session.GapCount);
        Assert.Null(session.MissingSeconds);
        Assert.False(session.HasGaps);
        using var after = contexts.CreateDbContext();
        Assert.Equal(1, after.Samples.Count());

        // An older build does not know the columns.
        after.Database.ExecuteSqlRaw("INSERT INTO Sessions (ID, SessionStart, Name, Status) VALUES (2, '2026-01-01 00:00:00', 'Older build', 0);");
        Assert.Null(after.Sessions.Single(s => s.ID == 2).GapCount);
    }

    [Theory]
    [InlineData(1, 0.0132, "1 gap of approximately 13 ms")]
    [InlineData(1, 0.0001, "1 gap of approximately 1 ms")]
    [InlineData(2, 2.53, "2 gaps, approximately 2.5 s in all")]
    [InlineData(356, 21.012, "356 gaps, approximately 21 s in all")]
    [InlineData(3, null, "3 gaps")]
    [InlineData(1, null, "1 gap")]
    public void The_words_say_how_many_and_how_long(long gaps, double? seconds, string expected)
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try { Assert.Equal(expected, LoggingSession.DescribeGaps(gaps, seconds)); }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    private CoreDecodingHarness Connect()
    {
        var harness = CoreDecodingHarness.Create(analogPorts: 1);
        _harnesses.Add(harness);
        harness.Device.DeviceSerialNo = $"SERIAL-{_harnesses.Count}";
        harness.Device.DeviceMessageDispatched = message => _manager.HandleDeviceMessage(harness.Device, message);
        _manager.Subscribe(harness.EnableAnalog(0));
        harness.Device.InitializeStreaming();
        return harness;
    }

    private void Record()
    {
        _manager.IsPreview = false;
        _manager.Active = true;
    }

    private async Task Stop()
    {
        _manager.Active = false;
        Assert.NotNull(await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(60)));
    }

    private LoggingSession Reload() =>
        Assert.Single(new LoggingManager(_contexts, Path.Combine(_directory, "other.xml")).LoadPersistedLoggingSessions());

    private static void Feed(CoreDecodingHarness harness, params uint[] periodsFromStart)
    {
        foreach (var periods in periodsFromStart)
        {
            harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter + periods * harness.TicksPerSample, 1f));
        }
    }
}
