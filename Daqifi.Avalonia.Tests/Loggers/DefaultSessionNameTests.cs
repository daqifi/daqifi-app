using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The name of a new live recording (issue #836): "Session 1", "Session 2" …, with no gap after an
/// SD import, not "Session_" and the database ID ("Session_0" first, "Session_2" after an import).
/// </summary>
public sealed class DefaultSessionNameTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "session-name-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public DefaultSessionNameTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(Factory(), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void The_first_session_is_session_1() =>
        Assert.Equal("Session 1", DefaultSessionName.Next([]));

    [Fact]
    public void An_import_and_a_renamed_session_use_no_number() =>
        Assert.Equal("Session 2", DefaultSessionName.Next(
            [(0, "Session 1"), (1, "SD Import - log_20261205_171800"), (2, "Kiln ramp")]));

    [Fact]
    public void A_name_from_before_the_change_counts_so_no_name_repeats() =>
        Assert.Equal("Session 6", DefaultSessionName.Next([(0, "Session_0"), (5, "Session_5")]));

    /// <summary>A cleared name shows "Session" and the ID, so that number is used too.</summary>
    [Fact]
    public void A_cleared_name_uses_the_number_it_shows() =>
        Assert.Equal("Session 8", DefaultSessionName.Next([(0, "Session 1"), (7, "")]));

    [Fact]
    public void A_name_that_only_starts_like_a_default_counts_for_nothing() =>
        Assert.Equal("Session 1", DefaultSessionName.Next(
            [(0, "Session 4 rerun"), (1, "My Session 9"), (2, "Session 99999999999")]));

    /// <summary>The issue's sequence through the app's own start path: import first, then record.</summary>
    [Fact]
    public void A_recording_after_an_import_is_session_1_and_the_next_is_session_2()
    {
        using (var context = Factory().CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession(0, "SD Import - log_20261205_171800"));
            context.SaveChanges();
        }

        var manager = new LoggingManager(Factory()) { CurrentMode = LoggingMode.Stream };
        manager.Active = true;
        Assert.Null(manager.SessionStartFailure);
        var first = manager.Session;

        // The first row stays (it is not stopped, so nothing removes it as empty); a second manager
        // starts the next recording against the same database.
        var next = new LoggingManager(Factory()) { CurrentMode = LoggingMode.Stream };
        next.Active = true;

        Assert.Equal(1, first.ID);
        Assert.Equal("Session 1", first.Name);
        Assert.Equal("Session 2", next.Session.Name);
        Assert.Equal(
            ["SD Import - log_20261205_171800", "Session 1", "Session 2"],
            StoredNames());
    }

    /// <summary>The clock of a recording is the one of this computer, so its offset is known (0 where that is UTC).</summary>
    [Fact]
    public void A_recording_stores_how_much_its_clock_is_ahead_of_utc()
    {
        var manager = new LoggingManager(Factory()) { CurrentMode = LoggingMode.Stream };
        manager.Active = true;

        using var context = Factory().CreateDbContext();
        Assert.Equal((int)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.UtcNow).TotalMinutes, context.Sessions.Single().UtcOffsetMinutes);
    }

    private List<string> StoredNames()
    {
        using var context = Factory().CreateDbContext();
        return context.Sessions.AsNoTracking().OrderBy(s => s.ID).Select(s => s.Name).ToList();
    }

    private IDbContextFactory<LoggingContext> Factory() => TestDatabase.Contexts(DatabasePath);
}
