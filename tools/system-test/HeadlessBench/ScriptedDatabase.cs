using System.Diagnostics;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using DesktopApp = Daqifi.Desktop.App;

// The database that a --scripted state finds at the start of the app.

internal static partial class HeadlessBench
{
    private const string SeedSerial = "SCRIPTED-0001";
    private const string SeedDeviceName = "Scripted Nyquist";
    private const string SeedChannelName = "AI0";

    /// <summary>
    /// Writes <c>&lt;out&gt;/appdata/DAQiFiDatabase.db</c> for a <c>--scripted</c> state that
    /// has a seed, before the app boots.
    /// </summary>
    /// <remarks>
    /// <para>Schema comes from the app's own migrator, and the samples go in through
    /// <see cref="SeedSamples"/>, so the rows the app reads back are shaped by the app's own write
    /// path rather than by this rig's idea of the schema.</para>
    /// <para>Every seeded session gets at least one sample on purpose:
    /// <c>LoggingManager.LoadPersistedLoggingSessions</c> DELETES sample-less sessions at startup
    /// as litter from an abandoned run, so a 500-session seed with no samples would arrive as a
    /// zero-session app and the row would be measuring the purge.</para>
    /// <para><see cref="LoggingSession.SampleCount"/> is left NULL for the 500, which is what a
    /// database written before that column existed looks like. That makes the backfill
    /// (<c>BackfillMissingSampleCounts</c>) part of what LOGGED-LIST checks rather than an
    /// untested step on the way.</para>
    /// </remarks>
    private static void SeedScriptedDatabase(ScriptedState state)
    {
        // A state with no seed still has a database: the app creates it at the start.
        if (state.Seed is null) { return; }

        var sw = Stopwatch.StartNew();
        var factory = new SeedContextFactory(DesktopApp.DatabasePath);
        Directory.CreateDirectory(Daqifi.Desktop.Common.AppDataPaths.DataDirectory);
        if (DatabaseMigrator.PrepareMigration(factory, DesktopApp.DatabasePath))
        {
            DatabaseMigrator.ApplyMigrations(factory, DesktopApp.DatabasePath);
        }

        using var db = factory.CreateDbContext();
        db.ChangeTracker.AutoDetectChangesEnabled = false;

        var (sessions, samples) = state.Seed(db, DateTime.Now.AddHours(-11));

        Console.WriteLine($"[OK]   seeded '{state.Name}': {sessions} session(s), {samples} sample(s) " +
                          $"in {sw.Elapsed.TotalSeconds:F1} s -> {DesktopApp.DatabasePath}");
    }

    /// <summary>Stores <paramref name="samples"/> through <see cref="SessionSampleWriter"/>, as a
    /// recording does. Their sessions must be saved first.</summary>
    private static void SeedSamples(IEnumerable<DataSample> samples)
    {
        using var writer = new SessionSampleWriter(new SeedContextFactory(DesktopApp.DatabasePath), AppLogger.Instance);
        foreach (var sample in samples) { writer.Add(sample); }
        if (!writer.WaitForIdle(TimeSpan.FromMinutes(1)))
        {
            throw new TimeoutException("the seeded samples were not in the database after 1 min; the app log says why");
        }
    }

    private static LoggingSession NewSession(int id, DateTime startedAt, string name, long? sampleCount) => new()
    {
        ID = id,
        Name = name,
        SessionStart = startedAt,
        SampleCount = sampleCount,
        Status = SessionStatus.Complete,
        // As the app gives a recording when it creates its row, and the migration gives every
        // older row (#693 review).
        RecordingId = Guid.NewGuid(),
    };

    private static SessionDeviceMetadata NewMetadata(int sessionId, int frequencyHz = 1) => new()
    {
        LoggingSessionID = sessionId,
        DeviceSerialNo = SeedSerial,
        DeviceName = SeedDeviceName,
        SamplingFrequencyHz = frequencyHz,
    };

    private static DataSample NewSample(int sessionId, DateTime at, double value) => new()
    {
        LoggingSessionID = sessionId,
        DeviceName = SeedDeviceName,
        DeviceSerialNo = SeedSerial,
        ChannelName = SeedChannelName,
        Type = ChannelType.Analog,
        Color = "#FF1E88E5",
        Value = value,
        TimestampTicks = at.Ticks,
    };

    /// <summary>The factory the seed writes through. The app's own is inside its DI container,
    /// which does not exist until <c>AppBuilder.Configure</c> — and the seed has to be on disk
    /// before that — so these two lines mirror the registration in <c>Daqifi.Desktop.App</c>.
    /// Keep them the same.</summary>
    private sealed class SeedContextFactory(string databasePath) : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext() => new(
            new DbContextOptionsBuilder<LoggingContext>()
                .UseSqlite($"Data source={databasePath}")
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                .Options);
    }
}
