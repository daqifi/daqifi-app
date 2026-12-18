// Downstream addition — no upstream counterpart, so no `// @port:` marker.

using System.Data.Common;
using System.Diagnostics;
using Daqifi.Desktop.Common.Loggers;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Removes, in the background, the samples of sessions that a delete took out of the list (#1138).
/// </summary>
/// <remarks>
/// <para><b>Why.</b> A session delete removes its <c>Sessions</c> row at once
/// (<see cref="SessionDataRepository.DeleteSession"/>). Its samples can be millions of rows: one
/// <c>DELETE</c> of a 10-minute, 16-channel, 1 kHz session (9.6 million rows) took 15 to 18 s,
/// because SQLite removes each row from the table and from the index, and writes each changed page
/// to the WAL. That held the write lock for the whole time, and the Logged Data pane waited for it.</para>
/// <para><b>What.</b> A sample whose session row is gone belongs to no session: no list, plot or
/// export reads it. This class deletes such samples in batches of <see cref="BatchSize"/> rows, one
/// transaction each, with a pause between batches so that a recording or an import that waits for
/// the write lock gets it. It runs one pass for each database at a time; a request during a pass
/// makes the pass run again at its end.</para>
/// <para><b>Safety.</b> Each batch deletes only while no <c>Sessions</c> row has the ID, in the
/// same statement. The samples of a session can only be written while its row exists (the foreign
/// key), so a batch never deletes the samples of a new session that took the ID. The ID itself is
/// not given again while orphan samples hold it (<see cref="SessionIdAllocator"/>).</para>
/// <para><b>Restart.</b> The list of work is the database itself: the start-up calls
/// <see cref="Request"/>, so a purge that a quit stopped goes on at the next start. A batch that a
/// quit cuts rolls back.</para>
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

    private static readonly Lock Sync = new();
    private static readonly Dictionary<string, Pass> Passes = new(StringComparer.Ordinal);

    /// <summary>
    /// Starts a pass over the database of <paramref name="contexts"/>, or makes the running pass run
    /// again at its end. Never throws.
    /// </summary>
    /// <returns>A task that ends when a pass that started after this call has ended.</returns>
    internal static Task Request(IDbContextFactory<LoggingContext> contexts, IAppLogger logger)
    {
        try
        {
            var key = DatabaseKey(contexts);
            lock (Sync)
            {
                if (Passes.TryGetValue(key, out var running))
                {
                    running.Again = true;
                    return running.Task;
                }

                var pass = new Pass();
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
        }

        try { running.Task.Wait(); } catch { /* Run logs its own faults. */ }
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
                    PurgeOrphanSamples(contexts, logger, () => pass.Stopped);
                }
                catch (Exception ex)
                {
                    // The rows stay hidden (no session row), and the next request or start goes on.
                    logger.Warning(ex, "The samples of a deleted session could not all be removed yet");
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

    /// <summary>Deletes every sample whose session row is gone, in batches.</summary>
    private static void PurgeOrphanSamples(IDbContextFactory<LoggingContext> contexts, IAppLogger logger, Func<bool> stopped)
    {
        using var context = contexts.CreateDbContext();
        var connection = context.Database.GetDbConnection();
        connection.Open();

        var after = int.MinValue;
        while (!stopped() && NextSessionIdOfSamples(connection, after) is { } sessionId)
        {
            after = sessionId;
            if (SessionRowExists(connection, sessionId)) { continue; }

            var stopwatch = Stopwatch.StartNew();
            long removed = 0;
            while (!stopped())
            {
                var batch = DeleteBatch(connection, sessionId);
                removed += batch;
                if (batch < BatchSize) { break; }
                Thread.Sleep(PauseBetweenBatches);
            }

            logger.Information($"Removed {removed} samples of deleted session {sessionId} in {stopwatch.ElapsedMilliseconds}ms");
        }
    }

    /// <summary>The lowest session ID above <paramref name="after"/> that samples use, or null.</summary>
    private static int? NextSessionIdOfSamples(DbConnection connection, int after)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT MIN(LoggingSessionID) FROM Samples WHERE LoggingSessionID > @after";
        SessionDataRepository.AddParameter(command, "@after", after);
        return command.ExecuteScalar() is long id ? (int)id : null;
    }

    private static bool SessionRowExists(DbConnection connection, int sessionId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM Sessions WHERE ID = @id)";
        SessionDataRepository.AddParameter(command, "@id", sessionId);
        return command.ExecuteScalar() is long exists && exists != 0;
    }

    /// <summary>
    /// Deletes up to <see cref="BatchSize"/> samples of <paramref name="sessionId"/>, only while no
    /// session row has that ID. The check and the delete are one statement, so one write lock.
    /// </summary>
    internal static int DeleteBatch(DbConnection connection, int sessionId)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "DELETE FROM Samples WHERE ID IN (SELECT ID FROM Samples WHERE LoggingSessionID = @id LIMIT @limit) " +
            "AND NOT EXISTS (SELECT 1 FROM Sessions WHERE ID = @id)";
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
    }
}
