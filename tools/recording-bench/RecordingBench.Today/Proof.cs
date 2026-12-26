using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using Key = (string deviceSerial, string channelName);

namespace RecordingBench.Today;

/// <summary>
/// The evidence for docs/recording-engine/GO-NO-GO.md.
/// <c>kills [n] [seed]</c> ends the process at a random moment of a recording, a conversion or a delete, n times each.
/// <c>compare [n] [seed]</c> stores n random recordings in both formats and compares what each reader and each export gives.
/// <c>export-start [minutes]</c> measures how long the export of a long recording shows nothing, and how long Cancel takes (#1248).
/// <c>soak [minutes] [realtime]</c> records in the compact format while others read it, and then checks each sample.
/// <c>make [folder]</c> makes a database for ../OlderBuild, and <c>check [folder] [after]</c> checks what is in it before and after that.
/// </summary>
internal static partial class Proof
{
    private const string Serial = "S1";
    private const int FramesInCommit = 352, Hz = 3518;

    public static bool Run(string[] args, string root)
    {
        switch (args[0])
        {
            case "child": Child(args); return true;
            case "kills": Kills(Number(args, 1, 100), Number(args, 2, 1), root); return true;
            case "compare": Compare(Number(args, 1, 100), Number(args, 2, 1), root); return true;
            case "export-start": ExportStart(Number(args, 1, 17), root); return true;
            case "full-disk": FullDisk(Number(args, 2, 30), Number(args, 3, 1), args[1]); return true;
            case "damage": Damage(Number(args, 1, 500), Number(args, 2, 1), args.Contains("places"), root); return true;
            case "make": Make(args[1]); return true;
            case "check": Check(args[1], args.Contains("after")); return true;
            case "soak": Soak(Number(args, 1, 60), args.Contains("realtime"), root); return true;
            default: return false;
        }
    }

    private static int Number(string[] args, int at, int otherwise) => args.Length > at ? int.Parse(args[at], CultureInfo.InvariantCulture) : otherwise;

    // ---------------------------------------------------------------- kills

    /// <summary>Works until the kill. It prints one line when it starts, and for a recording one after each commit.</summary>
    private static void Child(string[] args)
    {
        var contexts = new Factory(args[2]);
        var logger = new Silent();
        Console.WriteLine("0");
        if (args.Length > 4) { ChildOnFullDisk(args[1], args[3] == "compact", contexts, logger); }
        switch (args[1])
        {
            case "record":
                var writer = new SessionSampleWriter(contexts, logger, () => args[3] == "compact");
                var recording = new Frames(9);
                for (long frames = 0; ;)
                {
                    for (var i = 0; i < FramesInCommit; i++, frames++) { foreach (var sample in recording.Next()) { writer.Add(sample); } }
                    if (!writer.WaitForIdle(TimeSpan.FromSeconds(60))) { throw new TimeoutException(); }
                    Console.WriteLine(frames);
                }

            case "convert":
                // As the start of the app: the purge that a kill stopped, and then the conversion.
                DeletedSamplePurge.Request(contexts, logger);
                OldRecordings.Start(contexts, logger, () => false, TimeSpan.Zero).Wait();
                break;

            case "delete":
                var repository = new SessionDataRepository(contexts, logger);
                using (var context = contexts.CreateDbContext())
                {
                    // Null when the start before did it.
                    if (context.Sessions.AsNoTracking().SingleOrDefault(s => s.ID == 1) is { } session) { repository.DeleteSession(session); }
                }

                repository.WhenDeletedSamplesRemoved().Wait();
                break;
        }

        Console.WriteLine("done");
        Thread.Sleep(Timeout.Infinite);
    }

    private static void Kills(int count, int seed, string root)
    {
        // Each kind of work, in the format that it starts with. The rows are the control: the format of today.
        foreach (var (work, format) in new[]
                 { ("record", "rows"), ("record", "compact"), ("convert", "rows"), ("delete", "rows"), ("delete", "compact") })
        {
            var random = new Random(seed);
            var (failed, cutWals, inTheMiddle, checkedFrames) = (0, 0, 0, 0L);
            for (var kill = 0; kill < count; kill++)
            {
                var folder = Path.Combine(root, $"kill-{Environment.ProcessId}");
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, "DAQiFiDatabase.db");
                try
                {
                    var trial = new Trial(path, work, format, random, cutsWal: kill % 2 == 1);
                    trial.Run();
                    checkedFrames += trial.CheckedFrames;
                    if (trial.CutWal) { cutWals++; }
                    if (trial.InTheMiddle) { inTheMiddle++; }
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"FAILED {work} {format} seed {seed} kill {kill}: {ex}");
                }
                finally
                {
                    DeletedSamplePurge.Stop(path);
                    SqliteConnection.ClearAllPools();
                    Directory.Delete(folder, recursive: true);
                }
            }

            Console.WriteLine($"{work},{format},kills,{count},failed,{failed},in-the-middle,{inTheMiddle},cut-journals,{cutWals},frames-checked,{checkedFrames}");
            if (failed > 0) { Environment.ExitCode = 1; }
        }
    }

    private sealed partial class Trial(string path, string work, string format, Random random, bool cutsWal, Disk? disk = null)
    {
        private readonly Factory _contexts = new(path);
        private readonly Silent _logger = new();

        public long CheckedFrames { get; private set; }
        public bool CutWal { get; private set; }
        public bool InTheMiddle { get; private set; }

        public void Run()
        {
            DatabaseMigrator.MigrateWithCorruptionRecovery(_contexts, path);
            DatabaseMigrator.EnableWriteAheadLog(path);
            // Session 1 is the one that the work is about, and 2 must never change. Up to 10 s of 16 channels.
            var frames = work == "record" ? 0 : random.Next(1000, (disk is null ? 10 : 3) * Hz);
            var isCompact = format == "compact";
            Store(1, frames, isCompact);
            Store(2, 2000, isCompact: true);
            if (work != "convert") { Store(3, 2000, isCompact: false); }

            // Each kill is of a new start, so the later ones find what the ones before left.
            var safe = 0L;
            for (var start = 0; start < (work == "record" ? 1 : random.Next(1, 4)); start++)
            {
                SqliteConnection.ClearAllPools(); // only the child has the database open
                disk?.Fill(random.Next(work == "record" ? 3_000_000 : 600_000));
                var (last, isDone) = StartAndKill(random.Next(work == "record" ? 1500 : 900));
                safe = Math.Max(safe, last);
                InTheMiddle |= !isDone;
                if (disk is not null)
                {
                    CheckOnFullDisk(frames, safe);
                    disk.Free();
                }

                if (cutsWal) { CutTheEndOfTheWal(ref safe); }
                Check(frames, safe);
            }

            // The next start of the app finishes the work.
            DeletedSamplePurge.Request(_contexts, _logger).Wait();
            if (work == "convert")
            {
                OldRecordings.Start(_contexts, _logger, () => false, TimeSpan.Zero).Wait();
                Expect(Scalar($"SELECT COUNT(*) FROM Samples WHERE ChannelName <> '{SampleChunkStore.MarkerChannel}'") == 0, "rows are left after the conversion");
            }

            Expect(Scalar("SELECT COUNT(*) FROM SampleChunks WHERE LoggingSessionID < 0") == 0, "a part of a copy is left");
            if (work == "delete")
            {
                if (Scalar("SELECT COUNT(*) FROM Sessions WHERE ID = 1") == 1) { Check(frames, safe); return; } // the kill came first
                Expect(Scalar("SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 1") == 0, "rows of the deleted recording are left");
                Expect(Scalar("SELECT COUNT(*) FROM SampleChunks WHERE LoggingSessionID = 1") == 0, "chunks of the deleted recording are left");
            }

            Check(frames, safe);
            Expect(ScalarText("PRAGMA foreign_key_check") is null, "a foreign key is broken");
            Store(4, 500, isCompact); // it takes new recordings
            Expect(ReadFrames(4) == 500, "the new recording is not complete");
        }

        private void Check(long frames, long safe)
        {
            Expect(ScalarText("PRAGMA integrity_check") == "ok", "the database is damaged");
            Expect(ReadFrames(2) == 2000, "another recording changed");
            if (work != "convert") { Expect(ReadFrames(3) == 2000, "another recording changed"); }
            if (Scalar("SELECT COUNT(*) FROM Sessions WHERE ID = 1") == 0)
            {
                Expect(work == "delete", "the recording is not in the list");
                return;
            }

            var found = ReadFrames(1);
            if (work == "record") { Expect(found >= safe, $"{safe} frames were safe, and {found} are there"); }
            else { Expect(found == frames, $"the recording has {frames} frames, and {found} are there"); }
        }

        /// <summary>The number of frames. Each sample that the readers give must be the generated one, in its order.</summary>
        private long ReadFrames(int id)
        {
            LoggingSession session;
            using (var context = _contexts.CreateDbContext()) { session = context.Sessions.AsNoTracking().Single(s => s.ID == id); }
            var expected = new Frames(id);
            var reader = new LoggingSessionSampleSource(session, _contexts);
            if (Scalar($"SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = {id}") + Scalar($"SELECT COUNT(*) FROM SampleChunks WHERE LoggingSessionID = {id}") == 0) { return 0; }
            reader.LoadChannels(CancellationToken.None);
            long samples = 0;
            using var opened = _contexts.CreateDbContext();
            opened.Database.OpenConnection();
            var connection = (SqliteConnection)opened.Database.GetDbConnection();
            using var chunked = ChunkedSession.TryOpen(connection, id);
            using var enumerator = (chunked is null ? Rows(connection, id) : Chunks(chunked)).GetEnumerator();
            while (enumerator.MoveNext())
            {
                var frame = expected.Next();
                for (var c = 0; c < frame.Length; c++)
                {
                    if (c > 0 && !enumerator.MoveNext()) { throw new InvalidOperationException($"recording {id} ends inside a frame"); }
                    var (ticks, name, bits) = enumerator.Current;
                    var want = frame[c];
                    Expect(ticks == want.TimestampTicks && name == want.ChannelName && bits == BitConverter.DoubleToInt64Bits(want.Value),
                        $"sample {samples} of recording {id} is not the one that was stored");
                    samples++;
                }
            }

            CheckedFrames += samples / Frames.Channels;
            Expect(reader.GetSampleCountAsync().AsTask().Result == samples / Frames.Channels || reader.GetSampleCountAsync().AsTask().Result == samples,
                "the export counts another number of samples");
            return samples / Frames.Channels;
        }

        public static IEnumerable<(long, string, long)> Rows(SqliteConnection connection, int id)
        {
            using var command = SampleChunkStore.Command(
                connection, "SELECT TimestampTicks, ChannelName, Value FROM Samples WHERE LoggingSessionID = @id ORDER BY TimestampTicks, ID", ("@id", id));
            using var reader = command.ExecuteReader();
            while (reader.Read()) { yield return (reader.GetInt64(0), reader.GetString(1), BitConverter.DoubleToInt64Bits(reader.GetDouble(2))); }
        }

        public static IEnumerable<(long, string, long)> Chunks(ChunkedSession session)
        {
            for (var rows = session.ReadRows(); rows.Read();)
            {
                yield return (rows.Ticks, session.Channels[rows.Channel].Label.ChannelName, BitConverter.DoubleToInt64Bits(rows.Value));
            }
        }

        private (long Last, bool IsDone) StartAndKill(int delay)
        {
            var host = Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? new[] { Environment.GetCommandLineArgs()[0] } : [];
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, [.. host, "child", work, path, format, .. disk is null ? Array.Empty<string>() : ["full"]])
                { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var error = child.StandardError.ReadToEndAsync();
            if (child.StandardOutput.ReadLine() is null) { throw new InvalidOperationException($"The child did not start: {error.Result}"); }
            var reader = child.StandardOutput.ReadToEndAsync();
            Thread.Sleep(delay);
            if (child.HasExited) { throw new InvalidOperationException($"The child ended before the kill: {error.Result}"); }
            child.Kill();
            child.WaitForExit();
            // A line that the kill cut has no end, and it is not a report. Each complete one is: its commit had ended.
            var lines = reader.Result.Split('\n')[..^1];
            WasFull |= lines.Contains("full");
            return (work == "record" ? lines.Select(line => long.TryParse(line, CultureInfo.InvariantCulture, out var frames) ? frames : 0).DefaultIfEmpty().Max() : 0, lines.Contains("done"));
        }

        /// <summary>
        /// What a loss of power can do that a kill does not: the end of the write-ahead log was not on the disk. It is cut at a
        /// random byte, but not in the part that a checkpoint moved to the database, because SQLite syncs the log before that.
        /// So the last commits can be lost. All else must be as after the commit before them.
        /// </summary>
        private void CutTheEndOfTheWal(ref long safe)
        {
            var (wal, shm) = (path + "-wal", path + "-shm");
            if (!File.Exists(wal) || !File.Exists(shm) || new FileInfo(wal).Length < 32) { return; }
            var index = File.ReadAllBytes(shm);
            // https://sqlite.org/walformat.html: mxFrame, nBackfill and nBackfillAttempted, in the order of this machine.
            uint last = BinaryPrimitives.ReadUInt32LittleEndian(index.AsSpan(16)), moved = Math.Max(
                BinaryPrimitives.ReadUInt32LittleEndian(index.AsSpan(96)), BinaryPrimitives.ReadUInt32LittleEndian(index.AsSpan(128)));
            if (last <= moved) { return; }
            var page = BinaryPrimitives.ReadUInt32BigEndian(File.ReadAllBytes(wal).AsSpan(8));
            long From(uint frame) => 32 + frame * (24L + page);
            var cut = random.NextInt64(From(moved), From(last));
            using (var file = File.Open(wal, FileMode.Open)) { file.SetLength(cut); }
            File.Delete(shm); // it is not there after a start of the computer
            CutWal = true;
            safe = 0;
        }

        private void Store(int id, int frames, bool isCompact)
        {
            var recording = new Frames(id);
            using (var context = _contexts.CreateDbContext())
            {
                context.Sessions.Add(new LoggingSession(id, $"Recording {id}") { SampleCount = work == "record" && id == 1 ? null : (long)frames * Frames.Channels });
                context.SaveChanges();
            }

            for (var from = 0; from < frames; from += 20 * FramesInCommit)
            {
                var samples = Enumerable.Range(0, Math.Min(20 * FramesInCommit, frames - from)).SelectMany(_ => recording.Next()).ToList();
                using var context = _contexts.CreateDbContext();
                using var transaction = context.Database.BeginTransaction();
                var chunked = SampleStorage.Insert(context, samples, isCompact);
                transaction.Commit();
                SampleStorage.AfterCommit(context, chunked, _logger);
            }
        }

        private long Scalar(string sql) => Read(sql) as long? ?? 0;

        private string? ScalarText(string sql) => Read(sql)?.ToString();

        private object? Read(string sql)
        {
            using var context = _contexts.CreateDbContext();
            context.Database.OpenConnection();
            using var command = SampleChunkStore.Command(context.Database.GetDbConnection(), sql);
            return command.ExecuteScalar();
        }
    }

    /// <summary>The frames of a recording. The ID gives the samples, so a reader needs no copy of them.</summary>
    private sealed class Frames(int id)
    {
        public const int Channels = Generator.Channels;
        private readonly Generator _generator = new(id % 2 == 0 ? "scaled" : "typical", Hz);
        private readonly long[] _ticks = new long[1];
        private readonly double[] _values = new double[Channels];

        public DataSample[] Next()
        {
            _generator.Next(_ticks, _values);
            // The child records session 9 as session 1.
            return [.. _values.Select((value, c) => new DataSample
            {
                LoggingSessionID = id == 9 ? 1 : id, Value = value, TimestampTicks = _ticks[0],
                DeviceName = "", ChannelName = $"AI{c}", DeviceSerialNo = Serial, Color = "#ffd32f2f", Type = ChannelType.Analog,
            })];
        }
    }

    private static void Expect(bool isTrue, string problem)
    {
        if (!isTrue) { throw new InvalidOperationException(problem); }
    }

    // ---------------------------------------------------------------- compare

    private static void Compare(int count, int seed, string root)
    {
        var (failed, samples, comparisons) = (0, 0L, 0L);
        for (var n = 0; n < count; n++)
        {
            var folder = Path.Combine(root, $"compare-{Environment.ProcessId}");
            Directory.CreateDirectory(folder);
            try
            {
                var pair = new Pair(folder, new Random(seed + n));
                pair.Run();
                samples += pair.Samples;
                comparisons += pair.Comparisons;
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAILED recording {seed + n}: {ex}");
            }
            finally
            {
                DeletedSamplePurge.Stop(Path.Combine(folder, "DAQiFiDatabase.db"));
                SqliteConnection.ClearAllPools();
                Directory.Delete(folder, recursive: true);
            }
        }

        Console.WriteLine($"compare,recordings,{count},failed,{failed},samples,{samples},comparisons,{comparisons}");
        if (failed > 0) { Environment.ExitCode = 1; }
    }

    /// <summary>One random recording: session 1 in rows, 2 in chunks, and 3 in chunks through the conversion.</summary>
    private sealed class Pair(string folder, Random random)
    {
        private readonly Factory _contexts = new(Path.Combine(folder, "DAQiFiDatabase.db"));
        private readonly Silent _logger = new();

        public long Samples { get; private set; }
        public long Comparisons { get; private set; }
        private bool _clockGoesBack;

        public void Run()
        {
            var path = Path.Combine(folder, "DAQiFiDatabase.db");
            DatabaseMigrator.MigrateWithCorruptionRecovery(_contexts, path);
            DatabaseMigrator.EnableWriteAheadLog(path);
            var samples = Make();
            Samples = samples.Count;
            foreach (var id in new[] { 1, 2, 3 }) { Store(id, samples, isCompact: id == 2); }
            Expect(new RecordingConverter(_contexts, _logger).Convert(3, default) == ConversionResult.Converted, "the conversion did not work");
            DeletedSamplePurge.Request(_contexts, _logger).Wait();

            var channels = samples.Select(s => (deviceSerial: s.DeviceSerialNo, channelName: s.ChannelName)).Distinct().ToList();
            var repository = new SessionDataRepository(_contexts, _logger);
            Dictionary<int, LoggingSession> sessions;
            using (var context = _contexts.CreateDbContext()) { sessions = context.Sessions.AsNoTracking().ToDictionary(s => s.ID); }

            Same("list", id =>
            {
                var session = new LoggingManager(_contexts, Path.Combine(folder, "profiles.xml")).LoadPersistedLoggingSessions().Single(s => s.ID == id);
                return $"{session.SampleCount} {session.Duration}";
            });
            Same("count", id => repository.CountReadableSamples(id).ToString());
            Same("spread", id => Text(SessionDataRepository.LoadSingleTickValueSpread(_contexts, id, channels)));
            Same("channels", id => string.Join(";", Source(id).Channels) + Source(id).GetSampleCountAsync().AsTask().Result + Source(id).FirstTimestampTicks());

            var isShort = samples.Count < 20_000;
            var origin = samples.Min(s => s.TimestampTicks);
            Same("plot", id =>
            {
                var load = repository.LoadInitialSession(id);
                // The first picture of a long recording is a selection, and the two formats select in another way.
                // Two known differences, in the look only. The color of a line that had two: for a channel that starts late (AI1)
                // the reader of rows takes the color of any row, and after a clock went back "the first" has two meanings.
                // And which of two devices comes first, when a channel of one of them starts late.
                return string.Join(";", load.Channels.GroupBy(c => c.DeviceSerialNo).OrderBy(device => device.Key, StringComparer.Ordinal)
                    .SelectMany(device => device).Select(c => _clockGoesBack || c.ChannelName == "AI1" ? c with { Color = "" } : c)) + load.FirstTime?.Ticks + (isShort ? Text(load.Points) : "");
            });
            for (var n = 0; n < 4; n++)
            {
                var (parts, held) = (random.Next(1, 3000), channels.ToDictionary(c => c, _ => random.Next(2) == 0));
                Same("envelope", id => Text(repository.LoadEnvelope(sessions[id], new DateTime(origin), held, parts, default)!));
            }

            for (var n = 0; n < 12; n++)
            {
                var (from, to) = Range(samples);
                var (parts, held) = (random.Next(1, 3000), channels.ToDictionary(c => c, _ => random.Next(2) == 0));
                double left = (from - origin) / 10_000.0 + random.Next(20), right = (to - origin) / 10_000.0 - random.Next(20);
                Same("zoom", id =>
                {
                    using var context = _contexts.CreateDbContext();
                    context.Database.OpenConnection();
                    return Text(SessionDataRepository.ReadEnvelope(
                        (SqliteConnection)context.Database.GetDbConnection(), id, from, to, origin, held, new Dictionary<string, int> { ["S0"] = 1000 }, parts,
                        default, left, right));
                });
            }

            var reader = new ChannelRangeReader(_contexts);
            for (var n = 0; n < 12; n++)
            {
                var ((from, to), (device, channel)) = (Range(samples), channels[random.Next(channels.Count)]);
                var most = random.Next(1, samples.Count + 1);
                Same("range", id =>
                {
                    var read = reader.Read(sessions[id], device, channel, from, to, most, default)!;
                    return $"{read.IsCut}" + string.Join(";", read.Ticks.Zip(read.Values, (t, v) => $"{t} {BitConverter.DoubleToInt64Bits(v):X}"));
                });
            }

            foreach (var (relative, average) in new[] { (false, 1), (true, 1), (false, random.Next(2, 50)), (true, random.Next(2, 50)) })
            {
                Same("export", id => Export(id, relative, average));
            }
        }

        private void Same(string what, Func<int, string> read)
        {
            var rows = read(1);
            foreach (var id in new[] { 2, 3 })
            {
                Comparisons++;
                var chunks = read(id);
                if (rows == chunks) { continue; }
                var at = rows.Zip(chunks).TakeWhile(pair => pair.First == pair.Second).Count();
                string Near(string text) => text.Substring(Math.Max(0, at - 40), Math.Min(text.Length - Math.Max(0, at - 40), 120));
                throw new InvalidOperationException($"{what} of session {id} is not the same at {at}: '{Near(rows)}' and '{Near(chunks)}'");
            }
        }

        private LoggingSessionSampleSource Source(int id)
        {
            using var context = _contexts.CreateDbContext();
            return new(context.Sessions.AsNoTracking().Single(s => s.ID == id), _contexts);
        }

        private string Export(int id, bool relative, int average)
        {
            var exporter = new OptimizedLoggingSessionExporter(_contexts) { LocalZone = TimeZoneInfo.Utc };
            var (session, file) = (new LoggingSession { ID = id }, Path.Combine(folder, $"{id}.csv"));
            Expect(average == 1
                ? exporter.ExportLoggingSession(session, file, relative, null!, CancellationToken.None, 0, 1)
                : exporter.ExportAverageSamples(session, file, average, relative, null!, CancellationToken.None, 0, 1), "the export failed");
            var text = File.ReadAllText(file);
            File.Delete(file);
            return text;
        }

        private (long, long) Range(List<DataSample> samples)
        {
            long a = samples[random.Next(samples.Count)].TimestampTicks + random.Next(-1, 2), b = samples[random.Next(samples.Count)].TimestampTicks + random.Next(-1, 2);
            return (Math.Min(a, b), Math.Max(a, b));
        }

        /// <summary>
        /// One to three devices with their own rates and clocks. Now and then a gap, a clock that goes back, a time that comes
        /// two times, a channel that starts late, another color, and a value that is easy to change.
        /// </summary>
        private List<DataSample> Make()
        {
            var samples = new List<DataSample>();
            var devices = Enumerable.Range(0, random.Next(1, 4)).Select(d => (
                Serial: d == 2 ? "" : $"S{d}", Name: d == 2 ? "Nq1" : "", Step: random.Next(1, 400_000), Channels: random.Next(1, 17), Ticks: 638_000_000_000_000_000 + random.Next(100_000_000))).ToArray();
            var frames = (int)Math.Pow(10, 5 * random.NextDouble()) / devices.Length + 1;
            var isOdd = _clockGoesBack = random.Next(3) == 0;
            var color = "#FF112233";
            for (var f = 0; f < frames; f++)
            {
                for (var d = 0; d < devices.Length; d++)
                {
                    var device = devices[d];
                    device.Ticks += random.Next(2000) switch
                    {
                        0 => random.NextInt64(10_000_000_000), 1 when isOdd => -random.NextInt64(50_000_000), 2 => 0, 3 => device.Step + 1, _ => device.Step,
                    };
                    devices[d] = device;
                    if (random.Next(5000) == 0) { color = $"#FF{random.Next(0x1000000):X6}"; }
                    for (var c = 0; c < device.Channels; c++)
                    {
                        if (c == 1 && f < frames / 3) { continue; }
                        samples.Add(new DataSample
                        {
                            TimestampTicks = device.Ticks, DeviceSerialNo = device.Serial, DeviceName = device.Name, Color = color,
                            ChannelName = c == 15 ? "DIO1" : $"AI{c}", Type = c == 15 ? ChannelType.Digital : ChannelType.Analog,
                            Value = c == 15 ? f / 7 % 2 : random.Next(3000) switch
                            {
                                0 => -0.0, 1 when isOdd => double.PositiveInfinity, 2 => double.Epsilon, 3 when isOdd => double.MaxValue, 4 => 1e-300,
                                5 => random.NextDouble() * 1e9, _ => random.Next(4096) / 4095.0 * 5,
                            },
                        });
                    }
                }
            }

            return samples;
        }

        private void Store(int id, List<DataSample> samples, bool isCompact)
        {
            using (var context = _contexts.CreateDbContext())
            {
                context.Sessions.Add(new LoggingSession(id, "Recording") { SampleCount = samples.Count, SessionStart = new DateTime(638_000_000_000_000_000) });
                foreach (var (serial, name) in samples.Select(s => (s.DeviceSerialNo, s.DeviceName)).Distinct())
                {
                    if (serial.Length > 0) { context.SessionDeviceMetadata.Add(new() { LoggingSessionID = id, DeviceSerialNo = serial, DeviceName = "Nq " + serial, SamplingFrequencyHz = 1000 }); }
                }

                context.SaveChanges();
            }

            foreach (var sample in samples) { sample.LoggingSessionID = id; }
            for (var from = 0; from < samples.Count;)
            {
                var part = samples.GetRange(from, Math.Min(samples.Count - from, random.Next(1, 20_000)));
                from += part.Count;
                using var context = _contexts.CreateDbContext();
                using var transaction = context.Database.BeginTransaction();
                var chunked = SampleStorage.Insert(context, part, isCompact);
                transaction.Commit();
                SampleStorage.AfterCommit(context, chunked, _logger);
            }
        }

        private static string Text(Dictionary<Key, List<DataPoint>> points) => string.Join("\n", points.OrderBy(p => p.Key).Select(p =>
            $"{p.Key} " + string.Join(";", p.Value.Select(point => $"{BitConverter.DoubleToInt64Bits(point.X):X} {BitConverter.DoubleToInt64Bits(point.Y):X}"))));

        private static string Text(SessionDataRepository.SampleEnvelope envelope) =>
            Text(envelope.Points.ToDictionary(p => p.Key, p => envelope.Gaps.Apply(p.Key, p.Value).ToList())) +
            string.Join("\n", envelope.Means.OrderBy(m => m.Key).Select(m => $"{m.Key} {m.Value}"));
    }

    // ---------------------------------------------------------------- export-start

    private static void ExportStart(int minutes, string root)
    {
        var folder = Path.Combine(root, $"export-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "DAQiFiDatabase.db");
            var contexts = new Factory(path);
            DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, path);
            DatabaseMigrator.EnableWriteAheadLog(path);
            foreach (var (id, isCompact) in new[] { (1, false), (2, true) })
            {
                Fill(contexts, id, (long)minutes * 60 * Hz, isCompact);
                // A compact recording always has its channels in the store, so the second case is only for rows.
                foreach (var hasList in isCompact ? new[] { true } : [true, false])
                {
                    if (!hasList)
                    {
                        // A session of an earlier version: the export must look for the channels.
                        using var context = contexts.CreateDbContext();
                        context.SessionDeviceMetadata.Where(m => m.LoggingSessionID == id).ExecuteDelete();
                    }

                    using (var context = contexts.CreateDbContext())
                    {
                        Expect(context.SessionDeviceMetadata.Any(m => m.LoggingSessionID == id && m.Channels != null) == hasList, "the channel list is not as the case needs it");
                    }

                    var what = $"{(isCompact ? "compact" : "rows")},{(long)minutes * 60 * Hz * Frames.Channels} samples,{(hasList ? "channel list" : "no channel list")}";
                    Console.WriteLine($"{what},first-progress-ms,{Start(null):F0}");
                    foreach (var after in new[] { 100, 500, 2000, 6000 }) { Console.WriteLine($"{what},cancel at {after} ms takes ms,{Start(after):F0}"); }
                }

                double Start(int? cancelAfter)
                {
                    using var cancel = new CancellationTokenSource();
                    var started = Stopwatch.GetTimestamp();
                    var (first, cancelled) = (0.0, 0L);
                    var progress = new Callback(percent =>
                    {
                        if (percent > 0 && first == 0) { first = Stopwatch.GetElapsedTime(started).TotalMilliseconds; if (cancelAfter is null) { cancel.Cancel(); } }
                    });
                    using var timer = new Timer(_ => { cancelled = Stopwatch.GetTimestamp(); cancel.Cancel(); }, null, cancelAfter ?? Timeout.Infinite, Timeout.Infinite);
                    var file = Path.Combine(folder, "out.csv");
                    try
                    {
                        new OptimizedLoggingSessionExporter(contexts).ExportLoggingSession(new LoggingSession { ID = id }, file, false, progress, cancel.Token, 0, 1);
                        File.Delete(file);
                        return double.NaN; // it ended first
                    }
                    catch (OperationCanceledException)
                    {
                        Expect(!File.Exists(file), "a cancelled export left its file");
                        return cancelAfter is null ? first : Stopwatch.GetElapsedTime(cancelled).TotalMilliseconds;
                    }
                }
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class Callback(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private static void Fill(Factory contexts, int id, long frames, bool isCompact)
    {
        AddSession(contexts, id, frames * Frames.Channels);
        var recording = new Frames(id);
        for (long done = 0; done < frames; done += 20 * FramesInCommit)
        {
            var samples = Enumerable.Range(0, (int)Math.Min(20 * FramesInCommit, frames - done)).SelectMany(_ => recording.Next()).ToList();
            using var context = contexts.CreateDbContext();
            using var transaction = context.Database.BeginTransaction();
            var chunked = SampleStorage.Insert(context, samples, isCompact);
            transaction.Commit();
            SampleStorage.AfterCommit(context, chunked, new Silent());
        }
    }

    private static void AddSession(Factory contexts, int id, long? samples)
    {
        using var context = contexts.CreateDbContext();
        context.Sessions.Add(new LoggingSession(id, $"Recording {id}") { SampleCount = samples });
        context.SessionDeviceMetadata.Add(new()
        {
            LoggingSessionID = id, DeviceSerialNo = Serial, DeviceName = "Nq", SamplingFrequencyHz = Hz,
            Channels = SessionDeviceMetadata.SerializeChannels(Enumerable.Range(0, Frames.Channels).Select(c => new RecordedChannel($"AI{c}", $"AI{c}", false))),
        });
        context.SaveChanges();
    }

    // ---------------------------------------------------------------- an older version of the app

    private static int FramesOf(int id) => id == 5 ? 3 * 65_536 / Frames.Channels : 2000;

    private static void Make(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "DAQiFiDatabase.db");
        var contexts = new Factory(path);
        DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, path);
        DatabaseMigrator.EnableWriteAheadLog(path);
        Fill(contexts, 1, 2000, isCompact: false);
        Fill(contexts, 2, 2000, isCompact: true);
        Fill(contexts, 3, 2000, isCompact: true);
        // A crash left 3 with no count. 4 is converted, and an old version came before all of its rows were gone.
        Fill(contexts, 4, 2000, isCompact: false);
        using var context = contexts.CreateDbContext();
        context.Sessions.Where(s => s.ID == 3).ExecuteUpdate(s => s.SetProperty(x => x.SampleCount, (long?)null));
        context.Database.ExecuteSqlRaw("CREATE TRIGGER KeepRows BEFORE DELETE ON Samples WHEN OLD.LoggingSessionID = 4 BEGIN SELECT RAISE(ABORT, 'the purge waits'); END");
        Console.WriteLine($"conversion: {new RecordingConverter(contexts, new Silent()).Convert(4, default)}");
        // The conversion of 5 stopped in the middle, so a part of its copy is there.
        var asked = 0;
        Fill(contexts, 5, FramesOf(5), isCompact: false);
        Console.WriteLine($"conversion: {new RecordingConverter(contexts, new Silent()).Convert(5, default, () => asked++ > 0)}");
        Expect(context.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM SampleChunks WHERE LoggingSessionID < 0").Single() > 0, "there is no part of a copy");
        DeletedSamplePurge.Stop(path);
        context.Database.ExecuteSqlRaw("DROP TRIGGER KeepRows");
        context.Samples.Where(s => s.LoggingSessionID == 4 && s.ID % 2 == 0 && s.ChannelName != SampleChunkStore.MarkerChannel).ExecuteDelete();
    }

    private static void Check(string folder, bool isAfter)
    {
        const string byOlder = "By the older version";
        var path = Path.Combine(folder, "DAQiFiDatabase.db");
        var contexts = new Factory(path);
        DeletedSamplePurge.Request(contexts, new Silent()).Wait();
        var listed = new LoggingManager(contexts, Path.Combine(folder, "profiles.xml")).LoadPersistedLoggingSessions().ToList();
        foreach (var session in listed)
        {
            using var context = contexts.CreateDbContext();
            context.Database.OpenConnection();
            using var chunked = ChunkedSession.TryOpen((SqliteConnection)context.Database.GetDbConnection(), session.ID);
            Console.WriteLine($"session {session.ID} '{session.Name}': count {session.SampleCount}, {session.Duration}, {chunked?.Rows ?? 0} samples in chunks, "
                              + $"{context.Samples.Count(s => s.LoggingSessionID == session.ID)} in rows");
        }

        CheckSamples();
        // Now the conversion goes on. The older version can have used the number of 5 again, for another recording.
        Console.WriteLine($"converted: {OldRecordings.Start(contexts, new Silent(), () => false, TimeSpan.Zero).Result}");
        using (var context = contexts.CreateDbContext())
        {
            Expect(context.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM SampleChunks WHERE LoggingSessionID < 0").Single() == 0, "a part of a copy is left");
            Expect(isAfter || SampleChunkStore.ReadSessionIds(context).Count == 5, "a recording was not converted");
        }

        CheckSamples();
        SqliteConnection.ClearAllPools();
        Console.WriteLine("check,ok");

        void CheckSamples()
        {
            // The older version deletes 1 and 5, which are in rows, and makes a recording. It must not take the compact ones away.
            for (var id = isAfter ? 2 : 1; id <= (isAfter ? 4 : 5); id++)
            {
                var session = listed.SingleOrDefault(s => s.ID == id);
                Expect(session?.SampleCount == FramesOf(id) * Frames.Channels, $"recording {id} is not in the list with its samples");
                var expected = new Frames(id);
                var want = Enumerable.Range(0, FramesOf(id)).SelectMany(_ => expected.Next()).Select(s => (s.TimestampTicks, s.ChannelName, BitConverter.DoubleToInt64Bits(s.Value)));
                Expect(ReadAll(contexts, id).SequenceEqual(want), $"the samples of recording {id} are not the stored ones");
            }

            Expect(listed.Any(s => s.ID == 1) == !isAfter, "recording 1 is there after its delete, or it is not there before");
            if (isAfter)
            {
                var made = ReadAll(contexts, listed.Single(s => s.Name == byOlder).ID);
                Expect(made.Select(s => BitConverter.Int64BitsToDouble(s.Bits)).SequenceEqual(Enumerable.Range(0, 1000).Select(i => (double)i)), "the recording of the older version is not complete");
            }
        }
    }

    private static List<(long Ticks, string Channel, long Bits)> ReadAll(Factory contexts, int id)
    {
        using var context = contexts.CreateDbContext();
        context.Database.OpenConnection();
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        using var chunked = ChunkedSession.TryOpen(connection, id);
        return [.. chunked is null ? Trial.Rows(connection, id) : Trial.Chunks(chunked)];
    }

    // ---------------------------------------------------------------- soak

    private static void Soak(int minutes, bool isRealTime, string root)
    {
        var folder = Path.Combine(root, $"soak-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "DAQiFiDatabase.db");
            var contexts = new Factory(path);
            var logger = new Silent();
            DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, path);
            DatabaseMigrator.EnableWriteAheadLog(path);
            AddSession(contexts, 1, null);
            var frames = (long)minutes * 60 * Hz;
            var written = 0L;
            var reads = 0;
            using var stop = new CancellationTokenSource();
            LoggingSession session;
            using (var context = contexts.CreateDbContext()) { session = context.Sessions.AsNoTracking().Single(); }

            // The Logged Data pane and a live analysis of the user, while the recording runs.
            var reader = Task.Run(async () =>
            {
                var (repository, ranges, random) = (new SessionDataRepository(contexts, logger), new ChannelRangeReader(contexts), new Random(1));
                while (!stop.IsCancellationRequested)
                {
                    await Task.Delay(isRealTime ? 5000 : 500);
                    if (Interlocked.Read(ref written) < Hz) { continue; }
                    var load = repository.LoadInitialSession(1);
                    var from = load.FirstTime!.Value.Ticks + random.NextInt64(Interlocked.Read(ref written)) * TimeSpan.TicksPerSecond / Hz;
                    var read = ranges.Read(session, Serial, $"AI{random.Next(16)}", from, long.MaxValue, 10_000, default)!;
                    Expect(read.Ticks.Zip(read.Ticks.Skip(1)).All(pair => pair.First < pair.Second), "the range is not in the order of time");
                    reads++;
                }
            });

            var largest = 0L;
            var started = Stopwatch.StartNew();
            using (var writer = new SessionSampleWriter(contexts, logger, () => true))
            {
                var recording = new Frames(1);
                while (written < frames)
                {
                    for (var i = 0; i < FramesInCommit && written < frames; i++, Interlocked.Increment(ref written))
                    {
                        foreach (var sample in recording.Next()) { writer.Add(sample); }
                    }

                    if (isRealTime)
                    {
                        var ahead = TimeSpan.FromSeconds((double)written / Hz) - started.Elapsed;
                        if (ahead > TimeSpan.Zero) { Thread.Sleep(ahead); }
                    }
                    else if (written % (200 * FramesInCommit) == 0)
                    {
                        Expect(writer.WaitForIdle(TimeSpan.FromMinutes(5)), "the writer did not drain");
                    }

                    if (written % (Hz * 60 / FramesInCommit * FramesInCommit) < FramesInCommit) { largest = Math.Max(largest, Process.GetCurrentProcess().WorkingSet64); }
                }

                Expect(writer.WaitForIdle(TimeSpan.FromMinutes(5)), "the writer did not drain");
            }

            var seconds = started.Elapsed.TotalSeconds;
            stop.Cancel();
            reader.Wait();
            var (expected, samples) = (new Frames(1), 0L);
            using (var context = contexts.CreateDbContext())
            {
                context.Database.OpenConnection();
                using (var chunked = ChunkedSession.TryOpen((SqliteConnection)context.Database.GetDbConnection(), 1))
                {
                    var rows = chunked!.ReadRows();
                    for (var f = 0L; f < frames; f++)
                    {
                        foreach (var want in expected.Next())
                        {
                            Expect(rows.Read() && rows.Ticks == want.TimestampTicks && chunked.Channels[rows.Channel].Label.ChannelName == want.ChannelName
                                   && BitConverter.DoubleToInt64Bits(rows.Value) == BitConverter.DoubleToInt64Bits(want.Value), $"sample {samples} is not the one that was stored");
                            samples++;
                        }
                    }

                    Expect(!rows.Read(), "there are more samples than were stored");
                    Expect(context.Database.SqlQueryRaw<string>("PRAGMA integrity_check").AsEnumerable().Single() == "ok", "the database is damaged");
                }

                // Not in the snapshot of the reader: SQLite refuses that.
                context.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE)");
            }

            Console.WriteLine($"soak,{(isRealTime ? "real time" : "fast")},minutes,{minutes},samples,{samples},seconds,{seconds:F0},reads-meanwhile,{reads}," +
                              $"file-mb,{new FileInfo(path).Length / 1e6:F0},bytes-per-sample,{(double)new FileInfo(path).Length / samples:F2},largest-memory-mb,{largest / 1e6:F0},result,ok");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }
}
