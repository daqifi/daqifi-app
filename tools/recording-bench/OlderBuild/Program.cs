using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;

// What an older version does with a database that has compact recordings: two starts of the app, and between them
// it opens, exports and deletes each session that it lists, and makes a recording.
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DAQIFI_DATA_DIR")))
{
    throw new InvalidOperationException("Set DAQIFI_DATA_DIR to a temporary folder. The app code must not open the real one.");
}

// This deletes each recording that it finds. So it works only in a copy, in a folder that it makes.
if (args.Length != 2 || Directory.Exists(args[1]))
{
    throw new ArgumentException("Give the database, and a folder that does not exist for the copy of it.");
}

var path = Path.Combine(Directory.CreateDirectory(args[1]).FullName, "DAQiFiDatabase.db");
foreach (var suffix in new[] { "", "-wal" })
{
    if (File.Exists(args[0] + suffix)) { File.Copy(args[0] + suffix, path + suffix); }
}

var contexts = new Factory(path);
var logger = new Printer();
var ids = Start();
var repository = new SessionDataRepository(contexts, logger);
foreach (var id in ids)
{
    LoggingSession session;
    using (var context = contexts.CreateDbContext()) { session = context.Sessions.AsNoTracking().Single(s => s.ID == id); }
    Try($"open {id}", () => $"{repository.LoadInitialSession(id).Channels.Count} channels");
    var file = Path.Combine(Path.GetDirectoryName(path)!, $"older-{id}.csv");
    Try($"export {id}", () => new OptimizedLoggingSessionExporter(contexts).ExportLoggingSession(session, file, false, null!, CancellationToken.None, 0, 1)
        ? $"{File.ReadLines(file).Count()} lines" : "nothing to export");
    File.Delete(file);
    Try($"delete {id}", () => { repository.DeleteSession(session); return "deleted"; });
}

Try("record", () =>
{
    using var context = contexts.CreateDbContext();
    var id = SessionIdAllocator.NextSessionId(context);
    context.Sessions.Add(new LoggingSession(id, "By the older version") { SampleCount = 1000 });
    context.SaveChanges();
    for (var i = 0; i < 1000; i++)
    {
        context.Samples.Add(new DataSample
        {
            LoggingSessionID = id, TimestampTicks = 638_000_000_000_000_000 + i * 10_000, Value = i, ChannelName = "AI0", DeviceName = "", DeviceSerialNo = "S1", Color = "#FF112233",
        });
    }

    context.SaveChanges();
    return $"session {id}";
});
Start();

List<int> Start()
{
    if (DatabaseMigrator.PrepareMigration(contexts, path)) { DatabaseMigrator.ApplyMigrations(contexts, path); }
    DatabaseMigrator.EnableWriteAheadLog(path);
    var sessions = new LoggingManager(contexts, Path.Combine(Path.GetDirectoryName(path)!, "older-profiles.xml")).LoadPersistedLoggingSessions();
    foreach (var session in sessions) { Console.WriteLine($"lists {session.ID} '{session.Name}': {session.SampleCount} samples"); }
    return [.. sessions.Select(s => s.ID)];
}

static void Try(string what, Func<string> work)
{
    try { Console.WriteLine($"{what}: {work()}"); }
    catch (Exception ex) { Console.WriteLine($"{what}: {(ex.InnerException ?? ex).GetType().Name}: {(ex.InnerException ?? ex).Message}"); }
}

internal sealed class Factory(string path) : IDbContextFactory<LoggingContext>
{
    private readonly DbContextOptions<LoggingContext> _options = new DbContextOptionsBuilder<LoggingContext>().UseSqlite($"Data source={path}").Options;

    public LoggingContext CreateDbContext() => new(_options);
}

internal sealed class Printer : IAppLogger
{
    public void Information(string message) { }
    public void Warning(string message) => Console.WriteLine($"  log: {message}");
    public void Warning(Exception ex, string message) => Console.WriteLine($"  log: {message}: {ex.Message}");
    public void Error(string message) => Console.WriteLine($"  log: {message}");
    public void Error(Exception ex, string message) => Console.WriteLine($"  log: {message}: {ex.Message}");
    public void AddBreadcrumb(string category, string message, Daqifi.Desktop.Common.Loggers.BreadcrumbLevel level = Daqifi.Desktop.Common.Loggers.BreadcrumbLevel.Info) { }
    public void SetDeviceContext(string model, string serialNumber, string firmwareVersion, string connectionType, int activeChannels) { }
    public void ClearDeviceContext() { }
    public void Shutdown() { }
}
