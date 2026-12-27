using System.Diagnostics;
using System.Globalization;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using RecordingBench;
using static RecordingBench.Measure;

// usage: <typical|scaled|wide|random> <minutes> [export|long|convert]
// "convert" measures the conversion of an existing recording to the compact format, and the removal of its rows.
// Or "kills" or "compare": see Proof.cs.
// "long" is for one hour: one exact picture, an export, and no wait for the purge, which takes 20 minutes.
const string Serial = "9090539562006014104";
// RECORDING_BENCH_COMPACT=1 stores in the compact format, as the app does with its setting on.
var inChunks = Environment.GetEnvironmentVariable("RECORDING_BENCH_COMPACT") == "1";
var Id = inChunks ? "app-compact" : "A";
var root = Environment.GetEnvironmentVariable("RECORDING_BENCH_DIR") ?? throw new InvalidOperationException("Set RECORDING_BENCH_DIR.");
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DAQIFI_DATA_DIR")))
{
    throw new InvalidOperationException("Set DAQIFI_DATA_DIR to a temporary folder. The app code must not open the real one.");
}

if (RecordingBench.Today.Proof.Run(args, root)) { return; }
var set = args[0];
var minutes = double.Parse(args[1], CultureInfo.InvariantCulture);

var folder = Path.Combine(root, $"A-{set}-{minutes}-{Environment.ProcessId}");
Directory.CreateDirectory(folder);
var database = Path.Combine(folder, "DAQiFiDatabase.db");
var contexts = new Factory(database);
var logger = new Silent();
try
{
    DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, database);
    DatabaseMigrator.EnableWriteAheadLog(database);
    var repository = new SessionDataRepository(contexts, logger);

    Record(1, 0.2, null);
    Checkpoint();
    var before = Size();
    var commits = new List<double>();
    var (session, frames) = Record(2, minutes, commits);
    Checkpoint();
    var samples = (double)frames * Generator.Channels;
    var size = Size() - before;
    Record(3, 0.2, null);
    Checkpoint();

    commits.Sort();
    Report(Id, set, minutes, "bytes-per-sample", size / samples);
    Report(Id, set, minutes, "write-samples-per-s", samples / commits.Sum() * 1000);
    Report(Id, set, minutes, "write-x-load", samples / commits.Sum() * 1000 / (3518 * Generator.Channels));
    Report(Id, set, minutes, "commit-median-ms", commits[commits.Count / 2]);
    Report(Id, set, minutes, "commit-p99-ms", commits[(int)(commits.Count * 0.99)]);
    Report(Id, set, minutes, "commit-max-ms", commits[^1]);

    for (var i = 0; i < 3; i++) { Report(Id, set, minutes, "first-picture-ms", Time(() => FirstPicture())); }
    var (first, points) = FirstPicture();
    var isLong = args is [_, _, "long"];
    for (var i = 0; i < (isLong ? 1 : 3); i++)
    {
        Report(Id, set, minutes, "exact-picture-ms", Time(() => repository.LoadEnvelope(
            session, first, points.ToDictionary(p => p.Key, _ => false), 2000, CancellationToken.None)));
    }

    if (args is [_, _, "export" or "long"])
    {
        Export(new LoggingSessionSampleSource(session, contexts), Id, set, minutes, folder + ".csv");
    }

    if (args is [_, _, "convert"])
    {
        Report(Id, set, minutes, "convert-s", Time(() => Console.WriteLine(
            new RecordingConverter(contexts, logger).Convert(2, CancellationToken.None))) / 1000);
        var wal = new FileInfo(database + "-wal");
        Report(Id, set, minutes, "convert-wal-mb", wal.Exists ? wal.Length / 1e6 : 0);
        Report(Id, set, minutes, "remove-rows-s", Time(() => repository.WhenDeletedSamplesRemoved().Wait()) / 1000);
        return;
    }

    var all = Size();
    var delete = Time(() => repository.DeleteSession(session));
    Report(Id, set, minutes, "delete-ms", delete);
    if (isLong)
    {
        DeletedSamplePurge.Stop(database);
        return;
    }

    Report(Id, set, minutes, "space-back-ms", delete + Time(() => repository.WhenDeletedSamplesRemoved().Wait()));
    Checkpoint();
    Report(Id, set, minutes, "space-back-percent", 100.0 * (all - Size()) / size);

    (DateTime, Dictionary<(string, string), List<DataPoint>>) FirstPicture()
    {
        var load = repository.LoadInitialSession(2, drawsPartialBatch: false);
        var found = load.Channels.ToDictionary(c => (c.DeviceSerialNo, c.ChannelName), _ => new List<DataPoint>());
        return (repository.LoadSampledData(2, load.Channels.Count, found)!.Value, found);
    }
}
finally
{
    SqliteConnection.ClearAllPools();
    Directory.Delete(folder, recursive: true);
}

(LoggingSession, long) Record(int id, double length, List<double>? commits)
{
    const int FramesInCommit = 352;
    var session = new LoggingSession(id, $"Session {id}");
    using (var context = contexts.CreateDbContext())
    {
        context.Sessions.Add(session);
        context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
        {
            LoggingSessionID = id, DeviceSerialNo = Serial, DeviceName = "/dev/cu.usbmodem1101", SamplingFrequencyHz = 3518,
            Channels = SessionDeviceMetadata.SerializeChannels(
                Enumerable.Range(0, Generator.Channels).Select(c => new RecordedChannel($"AI{c}", $"AI{c}", false))),
        });
        context.SaveChanges();
    }

    var names = Enumerable.Range(0, Generator.Channels).Select(c => $"AI{c}").ToArray();
    var generator = new Generator(set, 3518);
    var ticks = new long[FramesInCommit];
    var values = new double[FramesInCommit * Generator.Channels];
    var frames = (long)(length * 60 * 3518);
    var rows = new List<DataSample>();
    for (long f = 0; f < frames; f += FramesInCommit)
    {
        var n = (int)Math.Min(FramesInCommit, frames - f);
        generator.Next(ticks.AsSpan(0, n), values.AsSpan(0, n * Generator.Channels));
        rows.Clear();
        for (var i = 0; i < n * Generator.Channels; i++)
        {
            // As SessionSampleWriter.ForStorage: the device name is not on the row.
            rows.Add(new DataSample
            {
                LoggingSessionID = id, Value = values[i], TimestampTicks = ticks[i / Generator.Channels],
                DeviceName = "", ChannelName = names[i % Generator.Channels], DeviceSerialNo = Serial, Color = "#ffd32f2f",
            });
        }

        // As SessionSampleWriter.Consumer.
        var start = Stopwatch.GetTimestamp();
        using (var context = contexts.CreateDbContext())
        {
            using var transaction = context.Database.BeginTransaction();
            var chunked = SampleStorage.Insert(context, rows, inChunks);
            transaction.Commit();
            SampleStorage.AfterCommit(context, chunked, logger);
        }

        commits?.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    using (var context = contexts.CreateDbContext())
    {
        context.Sessions.Where(s => s.ID == id).ExecuteUpdate(s => s.SetProperty(x => x.SampleCount, frames * Generator.Channels));
    }

    return (session, frames);
}

void Checkpoint()
{
    using var context = contexts.CreateDbContext();
    context.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE)");
}

long Size() => new DirectoryInfo(folder).EnumerateFiles("DAQiFiDatabase.db*").Sum(f => f.Length);

internal sealed class Factory(string path) : IDbContextFactory<LoggingContext>
{
    private readonly DbContextOptions<LoggingContext> _options =
        new DbContextOptionsBuilder<LoggingContext>().UseSqlite($"Data source={path}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)).Options;

    public LoggingContext CreateDbContext() => new(_options);
}

internal sealed class Silent(bool prints = true) : IAppLogger
{
    public int Problems { get; private set; }

    public void Information(string message) { }
    public void Warning(string message) => Print(message);
    public void Warning(Exception ex, string message) => Print($"{message}: {ex}");
    public void Error(string message) => Print(message);
    public void Error(Exception ex, string message) => Print($"{message}: {ex}");
    public void AddBreadcrumb(string category, string message, Daqifi.Desktop.Common.Loggers.BreadcrumbLevel level = Daqifi.Desktop.Common.Loggers.BreadcrumbLevel.Info) { }
    public void SetDeviceContext(string model, string serialNumber, string firmwareVersion, string connectionType, int activeChannels) { }
    public void ClearDeviceContext() { }
    public void Shutdown() { }

    private void Print(string message)
    {
        Problems++;
        if (prints) { Console.Error.WriteLine(message); }
    }
}
