// Downstream addition — no upstream counterpart, so no `// @port:` marker.

using System.Data.Common;
using System.Diagnostics;
using Daqifi.Desktop.Common.Loggers;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Removes, in the background, the samples of sessions that a delete took out of the list (#1138), and
/// then gives their space back to the disk (#1039).
/// </summary>
/// <remarks>
/// <para><b>Why.</b> A session delete removes its <c>Sessions</c> row at once
/// (<see cref="SessionDataRepository.DeleteSession"/>). Its samples can be millions of rows: one
/// <c>DELETE</c> of a 10-minute, 16-channel, 1 kHz session (9.6 million rows) took 15 to 18 s,
/// because SQLite removes each row from the table and from the index, and writes each changed page
/// to the WAL. That held the write lock for the whole time, and the Logged Data pane waited for it.</para>
/// <para><b>What.</b> The delete records the session ID in <see cref="PendingTable"/>, in the same
/// transaction as the row delete. This class deletes the samples of each recorded ID in batches of
/// <see cref="BatchSize"/> rows, one transaction each, with a pause between batches so that a
/// recording or an import that waits for the write lock gets it. When no sample of the ID is left, it
/// removes the record. It runs one pass for each database at a time; a request during a pass makes
/// the pass run again at its end.</para>
/// <para><b>Only confirmed deletes.</b> A sample with no session row and no record (a crash before
/// #1138, say) is not removed: a missing row alone does not show that the user deleted the recording
/// (Codex review of #1138).</para>
/// <para><b>Safety.</b> Each batch deletes only while no <c>Sessions</c> row has the ID, in the
/// same statement. The samples of a session can only be written while its row exists (the foreign
/// key), so a batch never deletes the samples of a new session that took the ID. The ID itself is
/// not given again while samples hold it (<see cref="SessionIdAllocator"/>). A reader checks the
/// session row in the snapshot it reads the samples in
/// (<see cref="SessionDataRepository.TryBeginSessionSnapshot"/>), so it never sees a part of a
/// session.</para>
/// <para><b>Converted recordings.</b> <see cref="RecordingConverter"/> also records an ID here. That session has its
/// row, and its samples are in <see cref="SampleChunkStore"/>, so its rows of <c>Samples</c> go too.</para>
/// <para><b>Restart.</b> The records are in the database: the start-up calls <see cref="Request"/>,
/// so a purge that a quit stopped goes on at the next start. A batch that a quit cuts rolls back.</para>
/// <para><b>Space (#1039).</b> The end of each pass gives the free pages back in small steps, and cuts
/// the WAL (<see cref="FreePages"/>). A database from before #1039 cannot do that: it needs one rewrite
/// first (<see cref="DatabaseMigrator.EnableIncrementalVacuum"/>). The pass does it only when a caller
/// gave it an <see cref="IdleStore"/> and nothing writes, and it stops when something wants to write.
/// It then waits for the next delete or the next start of the app.</para>
/// <para><b>No migration.</b> The delete makes <see cref="PendingTable"/> when it is not there
/// (<see cref="RecordPending"/>). So every database that takes a delete has it: one made by
/// <c>EnsureCreated()</c>, an older one, and the empty one of DELETE ALL. Only this class reads it,
/// and it is not part of the EF model.</para>
/// </remarks>
internal static class DeletedSamplePurge
{
    /// <summary>
    /// The rows of one batch: about 75 ms on a Mac (average over 9.6 million rows, 0.35 s at the
    /// most), so a waiting writer waits for a short time.
    /// </summary>
    internal const int BatchSize = 50_000;

    /// <summary>
    /// The pause after a full batch. Microsoft.Data.Sqlite tries a busy command again every 150 ms,
    /// so a longer pause lets a waiting writer in before the next batch.
    /// </summary>
    internal static readonly TimeSpan PauseBetweenBatches = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// A database from before #1039 is rewritten when this much of it is free, or when this or less is
    /// in use, which takes less than 0.2 s. So a small delete does not rewrite a large database.
    /// </summary>
    internal const long RewriteThresholdBytes = 32L << 20;

    /// <summary>
    /// How long a pass waits for a reader (an export, say) to leave the WAL, so that it can cut it. A new
    /// request ends the wait, and the next pass cuts the WAL too.
    /// </summary>
    private static readonly TimeSpan CutWait = TimeSpan.FromMinutes(5);

    private static readonly Lock Sync = new();
    private static readonly Dictionary<string, Pass> Passes = new(StringComparer.Ordinal);

    /// <summary>
    /// Starts a pass over the database of <paramref name="contexts"/>, or makes the running pass run
    /// again at its end. Never throws.
    /// </summary>
    /// <param name="idle">Lets the pass rewrite a database from before #1039 while nothing writes.</param>
    /// <returns>A task that ends when a pass that started after this call has ended.</returns>
    internal static Task Request(IDbContextFactory<LoggingContext> contexts, IAppLogger logger, IdleStore? idle = null)
    {
        try
        {
            var key = DatabaseKey(contexts);
            lock (Sync)
            {
                if (Passes.TryGetValue(key, out var running))
                {
                    running.Idle ??= idle;
                    running.Again = true;
                    return running.Task;
                }

                var pass = new Pass { Idle = idle };
                Passes[key] = pass;
                pass.Task = Task.Run(() => Run(key, pass, contexts, logger));
                return pass.Task;
            }
        }
        catch (Exception ex)
        {
            logger.Warning(ex, "Could not start the removal of deleted sessions' samples");
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Stops the pass over the database at <paramref name="databasePath"/>, if one runs, and waits
    /// until its batch has ended. DELETE ALL calls this before it replaces the file, so no purge
    /// connection is open on it. A later <see cref="Request"/> starts a new pass.
    /// </summary>
    internal static void Stop(string databasePath)
    {
        Pass? running;
        lock (Sync)
        {
            Passes.TryGetValue(Path.GetFullPath(databasePath), out running);
            if (running is null) { return; }
            running.Stopped = true;
            running.Rewrite?.Stop();
        }

        try { running.Task.Wait(); } catch { /* Run logs its own faults. */ }
    }

    /// <summary>
    /// Tells a rewrite of the database at <paramref name="databasePath"/> to stop, if one runs. For a
    /// short write that does not claim the <see cref="SessionStoreGate"/>: a delete or a new name.
    /// </summary>
    /// <returns>Completes when no rewrite runs. Until then a write waits for SQLite.</returns>
    internal static Task StopRewrite(string databasePath)
    {
        lock (Sync)
        {
            return Passes.TryGetValue(Path.GetFullPath(databasePath), out var running) && running.Rewrite is { } rewrite
                ? rewrite.Stop()
                : Task.CompletedTask;
        }
    }

    private static void Run(string key, Pass pass, IDbContextFactory<LoggingContext> contexts, IAppLogger logger)
    {
        try
        {
            while (true)
            {
                lock (Sync)
                {
                    // Again is true the first time (see Pass). After that, the pass ends here unless
                    // a request came during it. A request after Stop is not run: Stop is for DELETE
                    // ALL, which leaves no sample to remove.
                    if (!pass.Again || pass.Stopped)
                    {
                        Passes.Remove(key);
                        return;
                    }

                    pass.Again = false;
                }

                try
                {
                    PurgePendingDeletions(contexts, logger, () => pass.Stopped);
                }
                catch (Exception ex)
                {
                    // The rows stay hidden (no session row), and the next request or start goes on.
                    logger.Warning(ex, "The samples of a deleted session could not all be removed yet");
                }

                try
                {
                    GiveSpaceBack(contexts, pass, logger);
                }
                catch (Exception ex)
                {
                    logger.Warning(ex, "The space of deleted sessions could not all be given back yet");
                }
            }
        }
        finally
        {
            lock (Sync)
            {
                if (Passes.TryGetValue(key, out var current) && ReferenceEquals(current, pass))
                {
                    Passes.Remove(key);
                }
            }
        }
    }

    /// <summary>The last part of a pass: makes the file and its WAL smaller (#1039).</summary>
    private static void GiveSpaceBack(IDbContextFactory<LoggingContext> contexts, Pass pass, IAppLogger logger)
    {
        using var context = contexts.CreateDbContext();
        var connection = context.Database.GetDbConnection();
        connection.Open();

        // Not beside a long read: its snapshot keeps all that this writes in the WAL.
        if (!CutWriteAheadLog(connection, pass)) { return; }

        var before = FreePages.Read(connection);
        if (!before.CanGiveBack && pass.Idle is { } idle && !pass.Stopped
            && (before.FreeBytes >= RewriteThresholdBytes || before.BytesInUse <= RewriteThresholdBytes))
        {
            RewriteWhileIdle(connection.DataSource, pass, idle);
        }
        else if (before.CanGiveBack && before.FreeBytes > 0)
        {
            var stopwatch = Stopwatch.StartNew();
            // An export or a plot can start between two steps. Its snapshot would keep each later step in the WAL.
            FreePages.GiveBack(connection, () => WaitForReaders(() => FreePages.CopyWriteAheadLog(connection), pass));
            logger.Information($"Gave back {(before.FreeBytes - FreePages.Read(connection).FreeBytes) >> 20} MB "
                               + $"of deleted sessions in {stopwatch.ElapsedMilliseconds}ms");
        }

        CutWriteAheadLog(connection, pass);
    }

    private static bool CutWriteAheadLog(DbConnection connection, Pass pass) =>
        WaitForReaders(() => FreePages.CutWriteAheadLog(connection), pass);

    /// <summary>
    /// Tries <paramref name="checkpoint"/> until no reader needs the WAL. <c>false</c> when the pass must go on with
    /// something else: it was stopped, another delete came (its samples go first), or the wait was too long.
    /// </summary>
    private static bool WaitForReaders(Func<bool> checkpoint, Pass pass)
    {
        var wait = Stopwatch.StartNew();
        while (!pass.Stopped && !pass.Again && wait.Elapsed < CutWait)
        {
            if (checkpoint()) { return true; }
            Thread.Sleep(PauseBetweenBatches);
        }

        return false;
    }

    /// <summary>
    /// Rewrites a database from before #1039, when nothing writes to it. The claim comes first: a
    /// recording start holds its own claim until <see cref="IdleStore.IsWriting"/> can see it (review of
    /// #1042).
    /// </summary>
    private static void RewriteWhileIdle(string databasePath, Pass pass, IdleStore idle)
    {
        using var rewrite = idle.Gate.TryBeginRewrite();
        if (rewrite is null) { return; }

        lock (Sync)
        {
            if (pass.Stopped) { return; }
            pass.Rewrite = rewrite;
        }

        try
        {
            if (!idle.IsWriting()) { DatabaseMigrator.EnableIncrementalVacuum(databasePath, rewrite.Stopping); }
        }
        finally
        {
            lock (Sync) { pass.Rewrite = null; }
        }
    }

    /// <summary>The table of session IDs whose samples wait for the purge.</summary>
    internal const string PendingTable = "PendingSampleDeletions";

    /// <summary>
    /// Records <paramref name="sessionId"/> for the purge, in the delete's
    /// <paramref name="transaction"/>, so the record and the row delete commit together.
    /// </summary>
    internal static void RecordPending(DbConnection connection, DbTransaction transaction, int sessionId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"CREATE TABLE IF NOT EXISTS {PendingTable} (LoggingSessionID INTEGER NOT NULL PRIMARY KEY); " +
            $"INSERT OR IGNORE INTO {PendingTable} (LoggingSessionID) VALUES (@id);";
        SessionDataRepository.AddParameter(command, "@id", sessionId);
        command.ExecuteNonQuery();
    }

    /// <summary>Deletes the samples of every recorded session ID, in batches.</summary>
    private static void PurgePendingDeletions(IDbContextFactory<LoggingContext> contexts, IAppLogger logger, Func<bool> stopped)
    {
        using var context = contexts.CreateDbContext();
        var connection = context.Database.GetDbConnection();
        connection.Open();

        foreach (var sessionId in PendingSessionIds(connection))
        {
            // A row with the ID: the session is not deleted, so its samples stay. The record stays
            // too, and does no harm: it goes when that session is deleted and purged.
            if (stopped() || (SessionRowExists(connection, sessionId) && !SampleChunkStore.Holds(connection, sessionId))) { continue; }

            var stopwatch = Stopwatch.StartNew();
            long removed = 0;
            while (!stopped())
            {
                var batch = DeleteBatch(connection, sessionId);
                removed += batch;
                if (batch < BatchSize) { break; }
                Thread.Sleep(PauseBetweenBatches);
            }

            if (stopped()) { return; }

            // Only when no sample of the ID is left, in one statement, so a record is never removed
            // while samples of the ID wait for it.
            using (var done = connection.CreateCommand())
            {
                done.CommandText = $"DELETE FROM {PendingTable} WHERE LoggingSessionID = @id " +
                                   $"AND NOT EXISTS (SELECT 1 FROM Samples WHERE LoggingSessionID = @id AND {NotKeptMarker})";
                SessionDataRepository.AddParameter(done, "@id", sessionId);
                done.ExecuteNonQuery();
            }

            logger.Information($"Removed {removed} samples of deleted session {sessionId} in {stopwatch.ElapsedMilliseconds}ms");
        }
    }

    /// <summary>The recorded session IDs, or none when no delete has made the table yet.</summary>
    private static List<int> PendingSessionIds(DbConnection connection)
    {
        var ids = new List<int>();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{PendingTable}'";
        if (command.ExecuteScalar() is not long tables || tables == 0) { return ids; }

        command.CommandText = $"SELECT LoggingSessionID FROM {PendingTable} ORDER BY LoggingSessionID";
        using var reader = command.ExecuteReader();
        while (reader.Read()) { ids.Add(reader.GetInt32(0)); }
        return ids;
    }

    private static bool SessionRowExists(DbConnection connection, int sessionId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM Sessions WHERE ID = @id)";
        SessionDataRepository.AddParameter(command, "@id", sessionId);
        return command.ExecuteScalar() is long exists && exists != 0;
    }

    /// <summary>The marker of a recording in <see cref="SampleChunkStore"/> stays while the recording is there.</summary>
    private const string NotKeptMarker =
        $"(ChannelName <> '{SampleChunkStore.MarkerChannel}' OR NOT EXISTS (SELECT 1 FROM Sessions WHERE ID = @id))";

    /// <summary>
    /// Deletes up to <see cref="BatchSize"/> samples of <paramref name="sessionId"/>, only while no
    /// session row has that ID, or while the session has its samples in <see cref="SampleChunkStore"/>. The check and the
    /// delete are one statement, so one write lock.
    /// </summary>
    internal static int DeleteBatch(DbConnection connection, int sessionId)
    {
        var orInChunks = SampleChunkStore.Exists(connection)
            ? $" OR EXISTS (SELECT 1 FROM {SampleChunkStore.ChannelTable} WHERE LoggingSessionID = @id)"
            : "";
        using var command = connection.CreateCommand();
        command.CommandText =
            $"DELETE FROM Samples WHERE ID IN (SELECT ID FROM Samples WHERE LoggingSessionID = @id AND {NotKeptMarker} LIMIT @limit) " +
            $"AND (NOT EXISTS (SELECT 1 FROM Sessions WHERE ID = @id){orInChunks})";
        SessionDataRepository.AddParameter(command, "@id", sessionId);
        SessionDataRepository.AddParameter(command, "@limit", BatchSize);
        return command.ExecuteNonQuery();
    }

    /// <summary>One key for each database file, however its path was written.</summary>
    private static string DatabaseKey(IDbContextFactory<LoggingContext> contexts)
    {
        using var context = contexts.CreateDbContext();
        return Path.GetFullPath(context.Database.GetDbConnection().DataSource);
    }

    /// <summary>The state of one pass. <see cref="Again"/> starts true: it is the first request.</summary>
    private sealed class Pass
    {
        public volatile bool Again = true;
        public volatile bool Stopped;
        public Task Task = Task.CompletedTask;
        public IdleStore? Idle;
        public SessionStoreGate.Rewrite? Rewrite;
    }

    /// <summary>What a pass needs to know before it rewrites the file (#1039).</summary>
    /// <param name="Gate">The app's one gate.</param>
    /// <param name="IsWriting">True while a recording, or the save after it, writes. Read on a pool thread.</param>
    internal sealed record IdleStore(SessionStoreGate Gate, Func<bool> IsWriting);
}
