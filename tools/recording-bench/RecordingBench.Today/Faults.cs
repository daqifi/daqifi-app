using System.Diagnostics;
using System.Security.Cryptography;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace RecordingBench.Today;

/// <summary>
/// The faults of the disk.
/// <c>full-disk [folder] [n] [seed]</c> is <c>kills</c> on a disk that gets full. The folder must be on a disk image of 1 GB or less.
/// <c>damage [n] [seed] [places]</c> changes bytes of a database at a random place, n times. With <c>places</c>, not in the samples but in what tells where they are. Each recording must then be right, or an error.
/// </summary>
internal static partial class Proof
{
    // ---------------------------------------------------------------- full-disk

    private static void FullDisk(int count, int seed, string folder)
    {
        folder = Path.GetFullPath(folder);
        var drive = new DriveInfo(folder);
        Expect(drive.TotalSize <= 1_000_000_000 && drive.RootDirectory.FullName != "/", "This fills the disk. Give a folder on a small disk image.");
        var others = Directory.GetFileSystemEntries(folder);
        // All files of this run are in a folder of its own, and only that one is deleted.
        var own = Path.Combine(folder, $"full-disk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(own);
        try { FillAndCheck(count, seed, own, new Disk(own)); }
        finally { Directory.Delete(own, recursive: true); }

        Expect(others.All(Path.Exists), "The test deleted files of the folder that it did not make.");
    }

    private static void FillAndCheck(int count, int seed, string folder, Disk disk)
    {
        foreach (var (work, format) in new[]
                 { ("record", "rows"), ("record", "compact"), ("convert", "rows"), ("delete", "rows"), ("delete", "compact") })
        {
            var random = new Random(seed);
            var (failed, wasFull, notRead) = (0, 0, 0);
            for (var n = 0; n < count; n++)
            {
                var place = Path.Combine(folder, $"full-{Environment.ProcessId}");
                Directory.CreateDirectory(place);
                var path = Path.Combine(place, "DAQiFiDatabase.db");
                var trial = new Trial(path, work, format, random, cutsWal: false, disk);
                try
                {
                    trial.Run();
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"FAILED {work} {format} seed {seed} n {n}: {ex}");
                }
                finally
                {
                    if (trial.WasFull) { wasFull++; }
                    if (trial.NotReadWhileFull) { notRead++; }
                    disk.Free();
                    DeletedSamplePurge.Stop(path);
                    SqliteConnection.ClearAllPools();
                    Directory.Delete(place, recursive: true);
                }
            }

            Console.WriteLine($"{work},{format},full-disk,{count},failed,{failed},work-stopped-by-the-disk,{wasFull},not-readable-while-full,{notRead}");
            if (failed > 0) { Environment.ExitCode = 1; }
        }
    }

    /// <summary>The work of <see cref="Child"/>, which goes on when the disk is full, as the app does.</summary>
    private static void ChildOnFullDisk(string work, bool isCompact, Factory contexts, Silent logger)
    {
        switch (work)
        {
            case "record":
                var writer = new SessionSampleWriter(contexts, logger, () => isCompact);
                var recording = new Frames(9);
                for (long frames = 0; ;)
                {
                    for (var i = 0; i < FramesInCommit; i++, frames++) { foreach (var sample in recording.Next()) { writer.Add(sample); } }
                    if (writer.WaitForIdle(TimeSpan.FromSeconds(0.3)) && !writer.HasUnsavedSamples) { Console.WriteLine(frames); }
                    else { Console.WriteLine("full"); while (!writer.WaitForIdle(TimeSpan.FromSeconds(1))) { } }
                }

            case "convert":
                Try(() =>
                {
                    // Another program takes the space after the look at it.
                    using var context = contexts.CreateDbContext();
                    var ids = context.Sessions.Select(s => s.ID).ToList();
                    foreach (var id in ids) { new RecordingConverter(contexts, logger) { FreeSpace = _ => long.MaxValue }.Convert(id, default); }
                });
                DeletedSamplePurge.Request(contexts, logger).Wait();
                break;

            case "delete":
                var repository = new SessionDataRepository(contexts, logger);
                Try(() =>
                {
                    using var context = contexts.CreateDbContext();
                    if (context.Sessions.AsNoTracking().SingleOrDefault(s => s.ID == 1) is { } session) { repository.DeleteSession(session); }
                });
                repository.WhenDeletedSamplesRemoved().Wait();
                break;
        }

        Console.WriteLine(logger.Problems > 0 ? "full" : "done");
        Thread.Sleep(Timeout.Infinite);

        void Try(Action action)
        {
            try { action(); }
            catch (Exception ex) { logger.Error(ex, work); }
        }
    }

    /// <summary>Takes the free space of a small disk, and gives it back.</summary>
    /// <param name="folder">A folder that only this run uses: <see cref="Free"/> deletes files in it.</param>
    private sealed class Disk(string folder)
    {
        private readonly string _file = Path.Combine(folder, "ballast");

        public void Fill(int leave)
        {
            // A file on a full APFS disk cannot become shorter, so the space to leave is a file of its own.
            var kept = _file + "-kept";
            var bytes = RandomNumberGenerator.GetBytes(1 << 20);
            using (var file = File.Create(kept)) { for (var left = leave; left > 0; left -= bytes.Length) { file.Write(bytes, 0, Math.Min(left, bytes.Length)); } }
            for (var (n, size) = (0, bytes.Length); size >= 4096;)
            {
                try { File.WriteAllBytes($"{_file}{n++}", bytes[..size]); }
                catch (IOException) { size /= 2; }
            }

            File.Delete(kept);
        }

        public void Free()
        {
            foreach (var file in Directory.GetFiles(folder, "ballast*")) { File.Delete(file); }
        }
    }

    private sealed partial class Trial
    {
        public bool WasFull { get; private set; }
        public bool NotReadWhileFull { get; private set; }

        /// <summary>What can be read must be right. A start of the app can need some bytes for the journal, so it can also be an error.</summary>
        private void CheckOnFullDisk(long frames, long safe)
        {
            try { Check(frames, safe); }
            catch (Exception ex) when (ex.GetBaseException() is SqliteException { SqliteErrorCode: 10 or 13 or 14 or 8 }) { NotReadWhileFull = true; }
            finally { SqliteConnection.ClearAllPools(); }
        }
    }

    // ---------------------------------------------------------------- damage

    private static void Damage(int count, int seed, bool inPlaces, string root)
    {
        var folder = Path.Combine(root, $"damage-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        try
        {
            var good = Path.Combine(folder, "good.db");
            var contexts = new Factory(good);
            DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, good);
            DatabaseMigrator.EnableWriteAheadLog(good);
            // 1 stays in rows, 4 is converted.
            foreach (var id in new[] { 1, 2, 3, 4 }) { Fill(contexts, id, 2 * 65_536 / Frames.Channels + 700, isCompact: id is 2 or 3); }
            Expect(new RecordingConverter(contexts, new Silent(prints: false)).Convert(4, default) == ConversionResult.Converted, "4 was not converted");
            DeletedSamplePurge.Request(contexts, new Silent(prints: false)).Wait();
            using (var context = contexts.CreateDbContext())
            {
                // Without the rows, nearly all pages that are not samples say which chunks a recording has.
                if (inPlaces) { context.Database.ExecuteSqlRaw("DELETE FROM Samples WHERE LoggingSessionID = 1 AND ID % 1000 > 0"); }
            }

            using (var context = contexts.CreateDbContext()) { context.Database.ExecuteSqlRaw("VACUUM; PRAGMA wal_checkpoint(TRUNCATE)"); }
            SqliteConnection.ClearAllPools();
            var bytes = File.ReadAllBytes(good);
            var expected = Enumerable.Range(1, 4).ToDictionary(id => id, id => ReadAll(contexts, id));
            var csv = Enumerable.Range(1, 4).ToDictionary(id => id, id => Csv(contexts, id, folder));
            SqliteConnection.ClearAllPools();

            // The first byte of a page of a table or an index. The other pages have the end of a chunk.
            var places = Enumerable.Range(1, bytes.Length / Page - 1).Where(page => !inPlaces || bytes[page * Page] is 2 or 5 or 10 or 13).ToArray();
            var random = new Random(seed);
            var (rows, compact) = (new Reads(), new Reads());
            var (converted, changed, reordered, deleted, notDeleted) = (0, 0, 0, 0, 0);
            for (var n = -1; n < count; n++)
            {
                var path = Path.Combine(folder, "bad.db");
                var what = "no damage";
                var bad = n < 0 ? bytes : Change((byte[])bytes.Clone(), places, random, out what);
                File.WriteAllBytes(path, bad);
                var damaged = new Factory(path);
                var work = Task.Run(() =>
                {
                    // The recording in rows is the control: the format of today.
                    foreach (var id in expected.Keys.Where(id => id != 1 || !inPlaces))
                    {
                        var reads = id == 1 ? rows : compact;
                        // "names": the names and types of the channels have no checksum, in both formats.
                        Read(reads, "samples", id, () =>
                        {
                            var samples = ReadAll(damaged, id);
                            if (samples.SequenceEqual(expected[id])) { return ""; }
                            return samples.Select(s => (s.Item1, s.Item3)).SequenceEqual(expected[id].Select(s => (s.Item1, s.Item3))) ? "names" : "samples";
                        });
                        Read(reads, "export", id, () =>
                        {
                            var text = Csv(damaged, id, folder);
                            if (text == csv[id]) { return ""; }
                            return text.Split('\n')[0] != csv[id].Split('\n')[0] && text.Count(c => c == '\n') == csv[id].Count(c => c == '\n') ? "names" : "samples";
                        });
                        Read(reads, "plot", id, () =>
                        {
                            var load = new SessionDataRepository(damaged, new Silent(prints: false)).LoadInitialSession(id);
                            if (load.IsEmpty)
                            {
                                // The list of the recordings is damaged, so the user does not see this one.
                                using var context = damaged.CreateDbContext();
                                Expect(context.Sessions.Any(s => s.ID == id), "the recording is not in the list");
                            }

                            return load.Channels.Count == Frames.Channels ? "" : "samples";
                        });
                    }

                    Convert();
                    foreach (var id in new[] { 2, 4 })
                    {
                        try
                        {
                            using var context = damaged.CreateDbContext();
                            new SessionDataRepository(damaged, new Silent(prints: false)).DeleteSession(context.Sessions.AsNoTracking().Single(s => s.ID == id));
                            deleted++;
                        }
                        catch (Exception) { notDeleted++; }
                    }
                });
                if (!work.Wait(TimeSpan.FromMinutes(2))) { Console.WriteLine($"HANGS seed {seed} n {n} {what}"); Environment.ExitCode = 1; return; }
                DeletedSamplePurge.Stop(path);
                SqliteConnection.ClearAllPools();
                foreach (var file in new[] { path, path + "-wal", path + "-shm" }) { File.Delete(file); }
                if (n < 0) { Expect(rows.Right + compact.Right == (inPlaces ? 9 : 12) && notDeleted == 0, "it is not right without damage"); }

                // The conversion of damaged rows gives what the rows gave before, or nothing.
                void Convert()
                {
                    List<(long, string, long)> before;
                    try { before = ReadAll(damaged, 1); }
                    catch (Exception) { return; }
                    try
                    {
                        converted += OldRecordings.Start(damaged, new Silent(prints: false), () => false, TimeSpan.Zero).Result;
                        var after = ReadAll(damaged, 1);
                        if (after.SequenceEqual(before)) { return; }
                        // The index and the table of the rows can disagree about the order.
                        if (after.Order().SequenceEqual(before.Order())) { reordered++; return; }
                        Console.WriteLine($"CHANGED seed {seed} n {n} {what}: {before.Count} and {after.Count} samples");
                    }
                    catch (Exception ex) { Console.WriteLine($"LOST seed {seed} n {n} {what}: {ex.Message}"); }
                    changed++;
                }

                void Read(Reads reads, string by, int id, Func<string> read)
                {
                    try
                    {
                        switch (read())
                        {
                            case "": reads.Right++; break;
                            case "names": reads.OtherNames++; break;
                            default: reads.Wrong++; if (id != 1) { Console.WriteLine($"WRONG seed {seed} n {n} {what}: {by} of {id}"); } break;
                        }
                    }
                    catch (Exception) { reads.Errors++; }
                }
            }

            foreach (var (format, reads) in new[] { ("rows", rows), ("compact", compact) }.Skip(inPlaces ? 1 : 0))
            {
                Console.WriteLine($"damage,{count},{format},right,{reads.Right},error,{reads.Errors},other-names,{reads.OtherNames},WRONG,{reads.Wrong}");
            }

            Console.WriteLine($"damage,{count},converted,{converted},changed-by-it,{changed},other-order,{reordered},compact-deleted,{deleted},not-deleted,{notDeleted}");
            if (compact.Wrong + changed > 0) { Environment.ExitCode = 1; }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class Reads
    {
        public int Right, Errors, OtherNames, Wrong;
    }

    private const int Page = 4096;

    private static byte[] Change(byte[] bytes, int[] places, Random random, out string what)
    {
        var page = places[random.Next(places.Length)];
        var at = page * Page + random.Next(Page);
        switch (random.Next(5))
        {
            case 0: what = $"bit at {at}"; bytes[at] ^= (byte)(1 << random.Next(8)); break;
            case 1: what = $"byte at {at}"; bytes[at] = (byte)(bytes[at] + random.Next(1, 256)); break;
            case 2: what = $"page {page} is zero"; Array.Clear(bytes, page * Page, Page); break;
            case 3:
                var from = places[random.Next(places.Length)];
                what = $"page {page} has the bytes of page {from}";
                Array.Copy(bytes, from * Page, bytes, page * Page, Page);
                break;
            default: what = $"cut after page {page}"; return bytes[..(page * Page)];
        }

        return bytes;
    }

    private static string Csv(Factory contexts, int id, string folder)
    {
        var file = Path.Combine(folder, "out.csv");
        LoggingSession session;
        using (var context = contexts.CreateDbContext()) { session = context.Sessions.AsNoTracking().Single(s => s.ID == id); }
        try
        {
            return new OptimizedLoggingSessionExporter(contexts).ExportLoggingSession(session, file, true, null!, CancellationToken.None, 0, 1)
                ? File.ReadAllText(file) : throw new InvalidOperationException("nothing to export");
        }
        finally { File.Delete(file); }
    }
}
