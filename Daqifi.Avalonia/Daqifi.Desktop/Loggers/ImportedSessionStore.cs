using System.Globalization;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Loggers;

/// <summary>A log on the SD card of a device (#1209).</summary>
/// <param name="DeviceSerial">The serial number of the device.</param>
/// <param name="Path">The path on the card, <see cref="Models.SdCardFile.RelativePath"/>: two folders can hold logs of one name (#1085).</param>
/// <param name="Bytes">The size of the downloaded log. The list of the card gives the same number, until the log changes (#1286).</param>
internal sealed record SdCardLogSource(string DeviceSerial, string Path, long Bytes)
{
    /// <summary>The later logs of the same recording that are in the same session, in their order.</summary>
    internal IReadOnlyList<(string Path, long Bytes)> LaterParts { get; init; } = [];

    /// <summary><see cref="LaterParts"/> as <see cref="LoggingSession.SourceLogLaterParts"/> keeps them, or null without one.</summary>
    internal string? LaterPartsText => LaterParts.Count == 0
        ? null
        : string.Join('\n', LaterParts.Select(part => string.Create(CultureInfo.InvariantCulture, $"{part.Bytes} {part.Path}")));

    /// <summary>Reads <see cref="LaterPartsText"/>. A line that it cannot read is left out: that log then counts as not imported.</summary>
    internal static IEnumerable<(string Path, long Bytes)> ReadLaterParts(string? text)
    {
        foreach (var line in (text ?? string.Empty).Split('\n'))
        {
            if (line.Split(' ', 2) is [var size, { Length: > 0 } path]
                && long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
            {
                yield return (path, bytes);
            }
        }
    }
}

/// <summary>
/// The database side of an import, of an SD card log or of a CSV export: it makes the session row,
/// commits the samples in batches, and at the end marks the session as finished or removes it.
/// </summary>
/// <remarks>
/// An import is not atomic. Its session row is committed before the first sample, and each batch
/// commits on its own. So the row says <see cref="SessionStatus.Importing"/> until <see cref="Finish"/>
/// or <see cref="Remove"/>, and the startup cleanup marks a row that still says it as a failed import.
/// </remarks>
internal sealed class ImportedSessionStore(IDbContextFactory<LoggingContext> loggingContext, IAppLogger logger)
{
    /// <summary>How the end of an import reaches the session object, which a view shows.</summary>
    internal UiThread UiThread { get; init; } = UiThread.App;

    /// <summary>Whether an import is stored in chunks (<see cref="SampleStorage"/>).</summary>
    internal Func<bool> NewRecordingsInChunks { get; init; } = () => Models.DaqifiSettings.Instance.CompactRecordings;

    /// <summary>
    /// Marks an import as running until the result is disposed. While it is held, no copy of the app's
    /// startup cleanup flags the <see cref="SessionStatus.Importing"/> row of the import as abandoned
    /// (#510; see <see cref="ImportLease"/>). Take it before <see cref="Create"/>.
    /// </summary>
    internal IDisposable HoldLease()
    {
        string? databasePath;
        using (var context = loggingContext.CreateDbContext())
        {
            databasePath = context.Database.GetDbConnection().DataSource;
        }

        return ImportLease.HoldLive(databasePath);
    }

    /// <summary>
    /// Commits the <c>Sessions</c> row that this import will write into, with
    /// <paramref name="devices"/>, whose session ID it sets.
    /// </summary>
    /// <remarks>
    /// Two imports of one file produce the same session name, and nothing selects a session by name:
    /// re-importing a file adds a second session. The one session that goes is an incomplete import of the
    /// same log, after the new import completed (<see cref="RemoveIncompleteImportsOf"/>).
    /// </remarks>
    internal LoggingSession Create(string name, DateTime start, IReadOnlyCollection<SessionDeviceMetadata>? devices = null,
        TimeSpan? utcOffset = null, SdCardLogSource? source = null)
    {
        using var context = loggingContext.CreateDbContext();
        // A recording that starts now waits, so it cannot take the same ID.
        using var transaction = context.Database.BeginTransaction();
        var session = new LoggingSession(SessionIdAllocator.NextSessionId(context), name)
        {
            SessionStart = start,
            SourceDeviceSerial = source?.DeviceSerial,
            SourceLogPath = source?.Path,
            SourceLogBytes = source?.Bytes,
            SourceLogLaterParts = source?.LaterPartsText,
            UtcOffsetMinutes = LoggingSession.ToOffsetMinutes(utcOffset),

            // Committed before a single sample is parsed, so from this moment until the import
            // finishes the row must not read as a finished session. The startup purge leaves the row
            // alone while it says Importing, and startup flags any row still saying it as failed.
            Status = SessionStatus.Importing
        };
        context.Sessions.Add(session);

        foreach (var device in devices ?? [])
        {
            device.LoggingSessionID = session.ID;
            context.SessionDeviceMetadata.Add(device);
        }

        context.SaveChanges();
        transaction.Commit();
        return session;
    }

    /// <summary>
    /// The label that the newest session of the device <paramref name="serial"/> stored, or <c>null</c>.
    /// Newest by its ID: that is the order the labels were stored in. The start of an imported session
    /// is the time of its log.
    /// </summary>
    internal string? LastLabelOf(string serial)
    {
        using var context = loggingContext.CreateDbContext();
        return context.SessionDeviceMetadata
            .Where(m => m.DeviceSerialNo == serial && m.DeviceLabel != null && m.DeviceLabel != "")
            .OrderByDescending(m => m.LoggingSessionID)
            .Select(m => m.DeviceLabel)
            .FirstOrDefault();
    }

    /// <summary>
    /// The logs on the SD card of the device <paramref name="serial"/> that a complete session holds (#1286):
    /// the path on the card, the time in the name, which is the start of the session, and the size. A log of another size
    /// has readings that the session has not. A session from before the app kept the log or its size, and one of a log
    /// with no time in its name, is not in it. Nor is one with
    /// less than the card has: with raw counts, or with data left out (<see cref="Finish"/>). The user deletes
    /// a log from the card when the app says that it is imported.
    /// </summary>
    internal IReadOnlySet<(string Path, DateTime Start, long Bytes)> CompleteImportsFrom(string serial)
    {
        // Two devices that state no serial are not known to be one device.
        if (!DeviceSerials.NamesADevice(serial))
        {
            return new HashSet<(string Path, DateTime Start, long Bytes)>();
        }

        using var context = loggingContext.CreateDbContext();
        return context.Sessions
            .Where(s => s.Status == SessionStatus.Complete && !s.AnalogValuesAreRawCounts && s.SourceLogPath != null && s.SourceLogBytes != null)
            .Select(s => new { s.SourceDeviceSerial, s.SourceLogPath, s.SessionStart, s.SourceLogBytes, s.SourceLogLaterParts })
            .AsEnumerable()
            .Where(s => DeviceSerials.SameDevice(s.SourceDeviceSerial, serial))
            .SelectMany(s => LogsOf(s.SourceLogPath!, s.SessionStart, s.SourceLogBytes!.Value, s.SourceLogLaterParts))
            .ToHashSet();
    }

    /// <summary>
    /// As <see cref="CompleteImportsFrom"/>, for the logs that were read to their end and hold data that the session
    /// has not, such as a last record that was cut (<see cref="LoggingSession.PartialSourceLogPath"/>). The user must keep such a
    /// log. But to import it again gives the same readings one more time. A session from before the app kept that
    /// path is not in it: another folder can hold a log of the same name.
    /// </summary>
    internal IReadOnlySet<(string Path, DateTime Start, long Bytes)> PartialImportsFrom(string serial)
    {
        if (!DeviceSerials.NamesADevice(serial))
        {
            return new HashSet<(string Path, DateTime Start, long Bytes)>();
        }

        using var context = loggingContext.CreateDbContext();
        return context.Sessions
            .Where(s => s.Status == SessionStatus.Complete && !s.AnalogValuesAreRawCounts && s.PartialSourceLogPath != null && s.SourceLogBytes != null)
            .Select(s => new { s.SourceDeviceSerial, s.PartialSourceLogPath, s.SessionStart, s.SourceLogBytes, s.SourceLogLaterParts })
            .AsEnumerable()
            .Where(s => DeviceSerials.SameDevice(s.SourceDeviceSerial, serial))
            .SelectMany(s => LogsOf(s.PartialSourceLogPath!, s.SessionStart, s.SourceLogBytes!.Value, s.SourceLogLaterParts))
            .ToHashSet();
    }

    /// <summary>Each log that one session holds. The name of a later part has the start of the recording too.</summary>
    private static IEnumerable<(string Path, DateTime Start, long Bytes)> LogsOf(string path, DateTime start, long bytes, string? laterParts) =>
        SdCardLogSource.ReadLaterParts(laterParts).Select(part => (part.Path, start, part.Bytes)).Prepend((path, start, bytes));

    /// <summary>Commits <paramref name="batch"/> and what it changes in the session, in one transaction.</summary>
    /// <param name="session">The session the import created.</param>
    /// <param name="batch">The samples.</param>
    /// <param name="ct">A cancelled import commits no batch.</param>
    /// <param name="rawCounts">
    /// When set, whether the analog values of the session are raw ADC counts, so the batch is never
    /// committed under the wrong unit (#801).
    /// </param>
    /// <param name="channelList">When set, the channel list, for the same reason (#1345).</param>
    internal void CommitBatch(
        LoggingSession session, List<DataSample> batch, CancellationToken ct, bool? rawCounts = null,
        SessionDeviceMetadata? channelList = null)
    {
        ct.ThrowIfCancellationRequested();

        using var context = loggingContext.CreateDbContext();
        using var transaction = context.Database.BeginTransaction();
        if (rawCounts is { } raw)
        {
            context.Sessions.Where(s => s.ID == session.ID)
                .ExecuteUpdate(set => set.SetProperty(s => s.AnalogValuesAreRawCounts, raw));
        }

        if (channelList != null)
        {
            ReplaceChannelList(context, channelList);
        }

        var inChunks = SampleStorage.Insert(context, batch, NewRecordingsInChunks());
        transaction.Commit();
        SampleStorage.AfterCommit(context, inChunks, logger);
    }

    /// <summary>
    /// Writes the session's device row with the list of the channels that the import committed rows
    /// for (#1158). Without a list, Logged Data finds the channels of a session larger than its first
    /// batch with a DISTINCT read of every later row, about 2 s for a 10-minute 16-channel log. A
    /// failure here costs only that time, so it is a warning and the import goes on.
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
            using (var context = loggingContext.CreateDbContext())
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
            logger.Warning($"Could not store the channel list of imported session {session.ID}: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes the rate of each device of a CSV import on its device row, which <see cref="Create"/> made
    /// before a row of the file was read (#1450), and on the session object, which nothing binds to yet.
    /// Without a rate only the breaks at a gap and the text of the rate are missing, so a failure is a
    /// warning and the import goes on.
    /// </summary>
    /// <param name="session">The session the import created.</param>
    /// <param name="hzBySerial">The rate by the stored serial of the device. 0 is not known.</param>
    internal void StoreRates(LoggingSession session, IReadOnlyDictionary<string, int> hzBySerial)
    {
        try
        {
            using (var context = loggingContext.CreateDbContext())
            using (var transaction = context.Database.BeginTransaction())
            {
                foreach (var (serial, hz) in hzBySerial)
                {
                    context.SessionDeviceMetadata
                        .Where(m => m.LoggingSessionID == session.ID && m.DeviceSerialNo == serial)
                        .ExecuteUpdate(set => set.SetProperty(m => m.SamplingFrequencyHz, hz));
                }

                transaction.Commit();
            }

            foreach (var device in session.DeviceMetadata)
            {
                device.SamplingFrequencyHz = hzBySerial.GetValueOrDefault(device.DeviceSerialNo);
            }
        }
        catch (Exception ex)
        {
            logger.Warning($"Could not store the sample rate of imported session {session.ID}: {ex.Message}");
        }
    }

    /// <summary>Writes <paramref name="metadata"/> over the row a batch of the same import wrote before, if any.</summary>
    /// <remarks>
    /// It changes the row and does not delete it: the database refuses to delete the device row of a compact
    /// recording, because an older version of the app would do that (<see cref="SampleChunkStore"/>).
    /// </remarks>
    private static void ReplaceChannelList(LoggingContext context, SessionDeviceMetadata metadata)
    {
        if (context.SessionDeviceMetadata.Find(metadata.LoggingSessionID, metadata.DeviceSerialNo) is { } stored)
        {
            context.Entry(stored).CurrentValues.SetValues(metadata);
        }
        else
        {
            context.SessionDeviceMetadata.Add(metadata);
        }

        context.SaveChanges();
    }

    /// <summary>
    /// Records how an import ended on its own session row: the sample count it actually wrote and
    /// whether it finished.
    /// </summary>
    /// <param name="session">The session the import created.</param>
    /// <param name="samples">Samples committed for it.</param>
    /// <param name="status">
    /// <see cref="SessionStatus.Complete"/> when the parse ran to the end of the file,
    /// <see cref="SessionStatus.ImportFailed"/> when it did not.
    /// </param>
    /// <param name="name">The name the session keeps.</param>
    /// <param name="rawCounts">Whether its analog values are raw ADC counts, not volts (#801).</param>
    /// <param name="leftOutOf">The name of the file when it has data that the session has not. The row then names the log as
    /// <see cref="LoggingSession.PartialSourceLogPath"/> (#1286), or this file when it names no log.</param>
    /// <returns>
    /// <c>false</c> when the row was gone or the database refused the write. The caller must then not
    /// report a finished import: the row still says <see cref="SessionStatus.Importing"/>, which the
    /// next launch flags as failed.
    /// </returns>
    internal bool Finish(LoggingSession session, long samples, SessionStatus status, string name, bool rawCounts, string? leftOutOf = null)
    {
        var leftOutData = leftOutOf != null;
        try
        {
            // One UPDATE rather than read-modify-write, so nothing is lost to a concurrent writer
            // between the read and the save, and the row count says whether it happened.
            using var context = loggingContext.CreateDbContext();
            var recorded = context.Sessions
                .Where(s => s.ID == session.ID)
                .ExecuteUpdate(setters => setters
                    .SetProperty(s => s.SampleCount, samples)
                    .SetProperty(s => s.Status, status)
                    .SetProperty(s => s.Name, name)
                    .SetProperty(s => s.AnalogValuesAreRawCounts, rawCounts)
                    .SetProperty(s => s.PartialSourceLogPath, s => leftOutData ? s.SourceLogPath ?? leftOutOf : null)
                    .SetProperty(s => s.SourceLogPath, s => leftOutData ? null : s.SourceLogPath)) > 0;

            if (!recorded)
            {
                // A warning: the user, or another copy of the app, can delete a session at any time.
                logger.Warning(
                    $"Session {session.ID} was gone by the time its import finished; " +
                    $"{samples} sample(s) may be left without a session.");
                return false;
            }
        }
        catch (Exception ex)
        {
            logger.Error(ex, $"Failed to record the outcome of the import into session {session.ID}");
            return false;
        }

        // Only once the database agrees, and outside the try: the in-memory copy must not claim an
        // outcome the row does not have, and a dispatcher fault is not a reason to call a
        // successful, committed import unrecorded.
        //
        // On the UI thread: an import runs on a background task, and these properties raise
        // PropertyChanged for bindings. It does not wait: the caller adds the session to the session
        // list after this method returns, itself on the UI thread, so the queued change is applied first.
        void Apply()
        {
            session.SampleCount = samples;
            session.Status = status;
            session.Name = name;
            session.AnalogValuesAreRawCounts = rawCounts;
        }

        try
        {
            UiThread.RunOrPost(Apply);
        }
        catch (Exception ex)
        {
            logger.Warning(
                $"Imported session {session.ID} was recorded, but its in-memory copy could not be " +
                $"refreshed: {ex}");
        }

        return true;
    }

    /// <summary>
    /// Removes the incomplete imports of the log of <paramref name="complete"/> whose every sample it holds (#1209).
    /// </summary>
    /// <remarks>
    /// The device, the path and the start only say that it can be the same log. A file can be replaced under its name,
    /// and an import can leave out readings that an earlier one stored. So the samples decide
    /// (<see cref="HoldsEverySampleOf"/>), and when that is not sure, both sessions stay.
    /// A session that still says <see cref="SessionStatus.Importing"/> stays too: another window can write to it.
    /// A failure here is a warning: the new session is good.
    /// </remarks>
    /// <returns>The sessions that were removed.</returns>
    internal IReadOnlyList<LoggingSession> RemoveIncompleteImportsOf(LoggingSession complete, bool rawCounts, CancellationToken ct)
    {
        var removed = new List<LoggingSession>();
        if (complete.SourceLogPath is null)
        {
            return removed;
        }

        try
        {
            List<LoggingSession> incomplete;
            using (var context = loggingContext.CreateDbContext())
            {
                // The time in the name of the log is the start of each import of it.
                incomplete = [.. context.Sessions.AsNoTracking()
                    .Where(s => s.ID != complete.ID && s.Status == SessionStatus.ImportFailed
                        && s.SourceLogPath == complete.SourceLogPath && s.SessionStart == complete.SessionStart)
                    .ToList() // No open reader while the comparison takes its own snapshot.
                    .Where(s => DeviceSerials.SameDevice(s.SourceDeviceSerial, complete.SourceDeviceSerial)
                        && s.AnalogValuesAreRawCounts == rawCounts
                        && HoldsEverySampleOf(context, complete.ID, s, ct))];
            }

            var repository = new SessionDataRepository(loggingContext, logger);
            foreach (var session in incomplete)
            {
                repository.DeleteSession(session);
                removed.Add(session);
                logger.Information($"Removed session {session.ID}, an incomplete import of the log that session {complete.ID} has completely.");
            }
        }
        catch (OperationCanceledException)
        {
            // The new session is complete, so the import does not fail. The incomplete one stays.
        }
        catch (Exception ex)
        {
            logger.Warning($"Could not remove an incomplete import of the log of session {complete.ID}: {ex.Message}");
        }

        return removed;
    }

    /// <summary>
    /// Whether each stored sample of <paramref name="part"/> is in the session <paramref name="wholeId"/> too: the same
    /// time, device, channel and type, and exactly the same value.
    /// </summary>
    /// <remarks>
    /// Both are read one time, in the order of the index, so the memory that this needs does not grow with the log.
    /// Two imports of one log store its samples in the same order, also when one is in chunks and the other is in rows
    /// (<see cref="SampleStorage"/>): the setting can change between them. A part with another number of rows than its stored
    /// count, or with none, is not compared: the rows that this finds are then not all of its data.
    /// </remarks>
    private static bool HoldsEverySampleOf(LoggingContext context, int wholeId, LoggingSession part, CancellationToken ct)
    {
        // One snapshot for both when at least one is in chunks. The enumerators end before it.
        context.Database.OpenConnection();
        using var wholeChunks = ChunkedSession.TryOpen(context.Database.GetDbConnection(), wholeId);
        using var partChunks = ChunkedSession.TryOpen(context.Database.GetDbConnection(), part.ID);
        using var whole = Readings(wholeId, wholeChunks).GetEnumerator();
        long stored = 0;
        long read = 0;
        foreach (var row in Readings(part.ID, partChunks))
        {
            stored++;
            do
            {
                if (!whole.MoveNext() || whole.Current.Ticks > row.Ticks) { return false; }
                if ((++read & 0xFFFF) == 0) { ct.ThrowIfCancellationRequested(); }
            }
            while (whole.Current != row);
        }

        return stored > 0 && (part.SampleCount is null || part.SampleCount == stored);

        IEnumerable<(long Ticks, double Value, ChannelType Type, string Channel, string Device)> Readings(int id, ChunkedSession? chunks) =>
            chunks is null ? Rows(id) : Chunks(chunks);

        static IEnumerable<(long, double, ChannelType, string, string)> Chunks(ChunkedSession session)
        {
            for (var rows = session.ReadRows(); rows.Read();)
            {
                var label = session.Channels[rows.Channel].Label;
                yield return (rows.Ticks, rows.Value, label.Type, label.ChannelName, label.DeviceSerialNo);
            }
        }

        IEnumerable<(long, double, ChannelType, string, string)> Rows(int id) => context.Samples
            .AsNoTracking()
            .Where(s => s.LoggingSessionID == id)
            .OrderBy(s => s.TimestampTicks).ThenBy(s => s.ID)
            .Select(s => new { s.TimestampTicks, s.Value, s.Type, s.ChannelName, s.DeviceSerialNo })
            .AsEnumerable()
            .Select(s => (s.TimestampTicks, s.Value, s.Type, s.ChannelName, s.DeviceSerialNo));
    }

    /// <summary>Deletes the session this import created, for an import that the user cancelled or that stored no sample.</summary>
    /// <returns><c>true</c> when the rows are gone, also when another process removed them. <c>false</c>
    /// when the delete failed: the caller must then not tell the user that the session does not exist.</returns>
    /// <remarks>
    /// All three tables, in one transaction, even for a session with no samples: SQLite's cascade only
    /// fires with <c>PRAGMA foreign_keys=ON</c> for the connection, and an orphan <c>Samples</c> or
    /// <c>SessionDeviceMetadata</c> row is exactly what makes a later session ID collide (see
    /// <see cref="SessionIdAllocator"/>).
    /// </remarks>
    internal bool Remove(LoggingSession session)
    {
        try
        {
            using var context = loggingContext.CreateDbContext();
            using var transaction = context.Database.BeginTransaction();

            SampleChunkStore.Delete(context.Database.GetDbConnection(), session.ID);
            context.Samples.Where(s => s.LoggingSessionID == session.ID).ExecuteDelete();
            context.SessionDeviceMetadata.Where(m => m.LoggingSessionID == session.ID).ExecuteDelete();
            context.Sessions.Where(s => s.ID == session.ID).ExecuteDelete();

            transaction.Commit();
            return true;
        }
        catch (Exception ex)
        {
            logger.Error(ex, $"Failed to remove session(s) {session.ID} left behind by an import");
            return false;
        }
    }
}
