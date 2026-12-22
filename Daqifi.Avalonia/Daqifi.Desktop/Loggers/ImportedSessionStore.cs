using Avalonia.Threading;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;
using EFCore.BulkExtensions;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Loggers;

/// <summary>The database side of an import: what it writes, how it ends and what it removes.</summary>
internal sealed class ImportedSessionStore
{
    private readonly IDbContextFactory<LoggingContext> _loggingContext;
    private readonly IAppLogger _logger;

    internal ImportedSessionStore(IDbContextFactory<LoggingContext> loggingContext, IAppLogger logger)
    {
        _loggingContext = loggingContext;
        _logger = logger;
    }

    /// <summary>
    /// Writes the session's device row with the list of the channels that the import committed rows
    /// for (#1158). Without a list, Logged Data finds the channels of a session larger than its first
    /// batch with a DISTINCT read of every later row, about 2 s for a 10-minute 16-channel log. A
    /// recorded session writes its list when it starts (<c>LoggingManager</c>); an import knows its
    /// channels only at the end.
    /// <para>
    /// The log states its timestamp clock, not the rate it was recorded at, so the rate comes from the steps between its timestamps
    /// (<see cref="ImportedSampleRate"/>, #1214); 0 when they are not regular, which every reader
    /// takes as not known. A failure here costs only load time, so it is a warning and the import
    /// goes on.
    /// </para>
    /// <para>The row is also put on the session object, which the caller adds to the session list
    /// after the import, so the list row shows the rate at once and not only after a restart.</para>
    /// </summary>
    internal void ListChannels(LoggingSession session, SessionDeviceMetadata? metadata)
    {
        // An import that wrote no row removes its session, so it needs no list.
        if (metadata is null)
        {
            return;
        }

        try
        {
            using (var context = _loggingContext.CreateDbContext())
            using (var transaction = context.Database.BeginTransaction())
            {
                ReplaceChannelList(context, metadata);
                transaction.Commit();
            }

            // Not published yet: nothing binds to the session until the caller lists it.
            session.DeviceMetadata.Add(metadata);
        }
        catch (Exception ex)
        {
            _logger.Warning($"Could not store the channel list of imported session {session.ID}: {ex.Message}");
        }
    }

    /// <summary>Writes <paramref name="metadata"/> over the row a batch of the same import wrote before, if any.</summary>
    private static void ReplaceChannelList(LoggingContext context, SessionDeviceMetadata metadata)
    {
        context.SessionDeviceMetadata
            .Where(m => m.LoggingSessionID == metadata.LoggingSessionID && m.DeviceSerialNo == metadata.DeviceSerialNo)
            .ExecuteDelete();
        context.SessionDeviceMetadata.Add(metadata);
        context.SaveChanges();
    }

    /// <summary>
    /// Records how an import ended on its own session row: the sample count it actually wrote and
    /// whether it finished. Downstream addition.
    /// </summary>
    /// <param name="session">The session the import created.</param>
    /// <param name="samplesProcessed">Samples committed for it.</param>
    /// <param name="status">
    /// <see cref="SessionStatus.Complete"/> when the parse ran to the end of the file,
    /// <see cref="SessionStatus.ImportFailed"/> when it did not.
    /// </param>
    /// <param name="name">The name the session keeps.</param>
    /// <param name="rawCounts">Whether its analog values are raw ADC counts, not volts (#801).</param>
    /// <returns>
    /// <c>true</c> when the row was found and updated. <c>false</c> means the write did not land —
    /// the row was gone, or the database refused it — and the caller must not report a finished
    /// import: a row whose status write does not land stays <see cref="SessionStatus.Importing"/>,
    /// which the next launch flags as failed, and the samples belong to a session nobody has been
    /// told is incomplete.
    /// </returns>
    /// <remarks>
    /// A single conditional UPDATE rather than read-modify-write, so nothing can be lost to a
    /// concurrent writer between the read and the save, and the row count answers the "did it
    /// actually happen" question the return value reports.
    /// </remarks>
    internal bool FinalizeSession(
        LoggingSession session, long samplesProcessed, SessionStatus status, string name, bool rawCounts)
    {
        var recorded = false;

        try
        {
            using var ctx = _loggingContext.CreateDbContext();
            recorded = ctx.Sessions
                .Where(s => s.ID == session.ID)
                .ExecuteUpdate(setters => setters
                    .SetProperty(s => s.SampleCount, samplesProcessed)
                    .SetProperty(s => s.Status, status)
                    .SetProperty(s => s.Name, name)
                    .SetProperty(s => s.AnalogValuesAreRawCounts, rawCounts)) > 0;

            if (!recorded)
            {
                _logger.Error(null,
                    $"Session {session.ID} was gone by the time its import finished; " +
                    $"{samplesProcessed} sample(s) may be left without a session.");
                return false;
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, $"Failed to record the outcome of the import into session {session.ID}");
            return false;
        }

        // Only once the database agrees, and outside the try: the in-memory copy must not claim an
        // outcome the row does not have, and a dispatcher fault is not a reason to call a
        // successful, committed import unrecorded.
        //
        // Marshal onto the UI thread: this importer is invoked from background tasks, and both
        // properties raise PropertyChanged for bindings (WPF Application.Current.Dispatcher ->
        // Dispatcher.UIThread).
        //
        // Post, not Invoke. Nothing waits on this — it is a notification for whatever ends up
        // bound to the session, and the caller only adds it to the session list AFTER this method
        // returns, itself on the UI thread, so the queued mutation is applied first either way.
        // Invoke blocks the importing thread until a dispatcher loop drains the job, which is a
        // hang wherever no loop is running: a headless test host is the obvious one, and it is
        // what made the import untestable at all.
        try
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => ApplyToSession(session, samplesProcessed, status, name, rawCounts));
            }
            else
            {
                ApplyToSession(session, samplesProcessed, status, name, rawCounts);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(
                $"Imported session {session.ID} was recorded, but its in-memory copy could not be " +
                $"refreshed: {ex}");
        }

        return true;
    }

    private static void ApplyToSession(
        LoggingSession session, long samplesProcessed, SessionStatus status, string name, bool rawCounts)
    {
        session.SampleCount = samplesProcessed;
        session.Status = status;
        session.Name = name;
        session.AnalogValuesAreRawCounts = rawCounts;
    }

    /// <summary>
    /// Deletes the session row this import created, for an import that ends with nothing in it.
    /// Downstream addition.
    /// </summary>
    /// <param name="sessionIds">The sessions to remove.</param>
    /// <returns><c>true</c> when the rows are gone; <c>false</c> when the delete failed, in which
    /// case the caller must not tell the user the session does not exist.</returns>
    /// <remarks>
    /// <para>Two callers, both leaving the database with no half-state. A parse that threw before
    /// the first batch landed has nothing worth keeping and no reason to leave a marker the user
    /// cannot act on — the failure dialog is the report. A log that parsed to zero entries is a
    /// legitimately empty file, and the caller is told so; what it must not do is persist a row
    /// that every reader in the app treats as nonexistent and the startup purge silently deletes
    /// at the next launch.</para>
    /// <para>All three tables, in one transaction, even for a session with no samples: SQLite's
    /// cascade only fires with <c>PRAGMA foreign_keys=ON</c> for the connection, so a delete must
    /// not assume it can leave orphans behind — an orphan <c>Samples</c> or
    /// <c>SessionDeviceMetadata</c> row is exactly what makes a later session ID collide (see
    /// <see cref="SessionIdAllocator"/>).</para>
    /// <para>Deleting nothing is success: the goal is that the rows are not there, and another
    /// process may have removed them already.</para>
    /// </remarks>
    internal bool RemoveSessions(IReadOnlyCollection<int> sessionIds)
    {
        if (sessionIds.Count == 0)
        {
            return true;
        }

        try
        {
            using var context = _loggingContext.CreateDbContext();
            using var transaction = context.Database.BeginTransaction();

            context.Samples.Where(s => sessionIds.Contains(s.LoggingSessionID)).ExecuteDelete();
            context.SessionDeviceMetadata.Where(m => sessionIds.Contains(m.LoggingSessionID)).ExecuteDelete();
            context.Sessions.Where(s => sessionIds.Contains(s.ID)).ExecuteDelete();

            transaction.Commit();
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(ex,
                $"Failed to remove session(s) {string.Join(", ", sessionIds)} left behind by an import");
            return false;
        }
    }

    // @port: Daqifi.Desktop.Loggers.SdCardSessionImporter.FlushBatchAsync
    /// <param name="units">
    /// When set, the session whose <c>AnalogValuesAreRawCounts</c> is written in the same
    /// transaction as the batch, so the batch is never committed under the wrong unit (#801).
    /// </param>
    /// <param name="channelList">When set, written in the same transaction, for the same reason (#1345).</param>
    internal async Task FlushBatchAsync(
        List<DataSample> batch, CancellationToken ct, (int SessionId, bool RawCounts)? units = null,
        SessionDeviceMetadata? channelList = null)
    {
        ct.ThrowIfCancellationRequested();

        using var context = _loggingContext.CreateDbContext();
        using var transaction = context.Database.BeginTransaction();
        if (units is { } u)
        {
            context.Sessions.Where(s => s.ID == u.SessionId)
                .ExecuteUpdate(set => set.SetProperty(s => s.AnalogValuesAreRawCounts, u.RawCounts));
        }
        if (channelList != null)
        {
            ReplaceChannelList(context, channelList);
        }
        context.BulkInsert(batch);
        transaction.Commit();
    }
}
