// Downstream addition — no upstream counterpart, so no `// @port:` marker.

using System.Numerics;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Logger;

/// <summary>What <see cref="RecordingConverter.Convert"/> did. Only <see cref="Converted"/> changed the recording.</summary>
internal enum ConversionResult
{
    Converted,

    /// <summary>It is in the compact format.</summary>
    AlreadyCompact,

    /// <summary>The app needed the database. The recording did not change, and the next call goes on with its copy.</summary>
    Paused,

    /// <summary>It is not there, it has no saved end, something writes to it or converts it, or <see cref="PreviousSessionImport"/> needs its rows.</summary>
    NotFinished,

    /// <summary>The disk does not have space for a second copy of it.</summary>
    NotEnoughSpace,

    /// <summary>It has a sample that the compact format cannot store, or the copy was not the same.</summary>
    NotPossible,
}

/// <summary>
/// Moves one finished recording from rows of <c>Samples</c> to <see cref="SampleChunkStore"/>. Only
/// <see cref="OldRecordings"/> calls it, and only when the user turned that on: the user decides if existing recordings
/// are ever converted.
/// </summary>
/// <remarks>
/// <para><b>Order.</b> It makes a copy beside the recording, reads the copy back and compares each sample. One
/// transaction then makes the copy the recording. The rows of <c>Samples</c> go only after that commit, in the
/// background (<see cref="DeletedSamplePurge"/>). Until then every reader uses the rows, and after it the chunks.</para>
/// <para><b>Stop.</b> It can end at any moment. Before the last transaction, the recording did not change. The copy
/// then has the first rows of the recording, because each part of it is one transaction. The next call writes only the
/// rows after them, but compares all. A copy that is not the same goes, and the next one starts at the first row. After the last
/// transaction, the start of the app goes on with the removal of the rows.</para>
/// <para><b>Lock.</b> Each part of the copy has a short transaction, so a recording or an import can write between two.</para>
/// <para><b>Before this is turned on.</b> An older build that opens the database while the rows are
/// removed lists the recording with only the rows that are left. The file does not get smaller, because SQLite keeps
/// the free pages for new recordings (#1039).</para>
/// </remarks>
internal sealed class RecordingConverter(IDbContextFactory<LoggingContext> contexts, IAppLogger logger)
{
    /// <summary>The largest size of a sample in a chunk is about 9 bytes, and the write-ahead log has each one a second time.</summary>
    internal const int BytesNeededPerSample = 20;

    private const string PauseProblem = "the app needs the database";

    private const string SameRecording =
        "SELECT EXISTS (SELECT 1 FROM Sessions WHERE ID = @session AND RecordingId = @recording AND SampleCount = @count AND Status = @status)";

    /// <summary>Free bytes on the drive holding a path. Replaceable in tests.</summary>
    internal Func<string, long> FreeSpace { get; init; } = DiskSpace.DiskSpaceMonitor.GetAvailableFreeSpaceForPath;

    /// <summary>Runs before the transaction that makes the copy the recording. For tests.</summary>
    internal Action? BeforeSwitch { get; init; }

    /// <exception cref="OperationCanceledException">It was cancelled. The recording did not change.</exception>
    /// <exception cref="Exception">A read or a write failed. The recording did not change.</exception>
    /// <param name="sessionId">The recording.</param>
    /// <param name="cancellationToken">Stops it and removes the copy.</param>
    /// <param name="mustPause">Asked after each part. True stops it and keeps the copy (<see cref="ConversionResult.Paused"/>).</param>
    internal ConversionResult Convert(int sessionId, CancellationToken cancellationToken, Func<bool>? mustPause = null)
    {
        using var context = contexts.CreateDbContext();
        var session = context.Sessions.AsNoTracking().FirstOrDefault(s => s.ID == sessionId);
        if (session is not { RecordingId: not null, SampleCount: > 0 } || session.Status == SessionStatus.Importing
            || session.PreviousFirstSampleId is not null)
        {
            return ConversionResult.NotFinished;
        }

        context.Database.OpenConnection();
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        if (SampleChunkStore.Holds(connection, sessionId)) { return ConversionResult.AlreadyCompact; }
        var copied = SampleChunkStore.CopyState(connection, sessionId).Rows;
        if (FreeSpace(connection.DataSource) < (session.SampleCount - copied) * BytesNeededPerSample)
        {
            // Not even a copy from before must stay: it uses the space that is missing.
            if (copied > 0) { DeleteCopy(connection, sessionId); }
            return ConversionResult.NotEnoughSpace;
        }

        // A reader of a database in another mode blocks each writer, so also the copy.
        using (var mode = SampleChunkStore.Command(connection, "PRAGMA journal_mode"))
        {
            if (mode.ExecuteScalar() is not "wal") { return ConversionResult.NotPossible; }
        }

        var copyId = SampleChunkStore.CopyId(sessionId);
        var keepsCopy = false;
        try
        {
            // One snapshot for the copy and the comparison.
            using var readContext = contexts.CreateDbContext();
            readContext.Database.OpenConnection();
            var readConnection = (SqliteConnection)readContext.Database.GetDbConnection();
            (long, long, long) compared;
            using (readConnection.BeginTransaction(deferred: true))
            {
                var problem = Copy(readConnection, connection, session, copyId, out compared, mustPause, cancellationToken);
                if (problem is not null and not PauseProblem && copied > 0)
                {
                    // It can be of a recording that had this ID before, or of a window that wrote it at the same time.
                    logger.Information($"The copy of recording {sessionId} from before cannot be used ({problem}). It starts again.");
                    SampleChunkStore.DeleteCopy(connection, sessionId);
                    problem = Copy(readConnection, connection, session, copyId, out compared, mustPause, cancellationToken);
                }

                if (problem == PauseProblem)
                {
                    keepsCopy = true;
                    return ConversionResult.Paused;
                }

                if (problem is not null)
                {
                    if (!IsSame(connection, session)) { return ConversionResult.NotFinished; }
                    logger.Warning($"Recording {sessionId} was not converted: {problem}");
                    return ConversionResult.NotPossible;
                }
            }

            BeforeSwitch?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            using (var transaction = connection.BeginTransaction())
            {
                // Another window can convert the same recording. Its copy is not the one that was compared.
                if (!IsSame(connection, session) || SampleChunkStore.CopyState(connection, sessionId) != compared)
                {
                    return ConversionResult.NotFinished;
                }

                SampleChunkStore.UseCopy(connection, sessionId);
                DeletedSamplePurge.RecordPending(connection, transaction, sessionId);
                transaction.Commit();
                keepsCopy = true; // it is the recording
            }
        }
        finally
        {
            if (!keepsCopy) { DeleteCopy(connection, sessionId); }
        }

        logger.Information($"Recording {sessionId} is in the compact format now ({session.SampleCount} samples)");
        DeletedSamplePurge.Request(contexts, logger);
        return ConversionResult.Converted;
    }

    /// <summary>
    /// Writes the rows that the copy does not have and compares it with all of them. Returns why the copy cannot be used, or null.
    /// </summary>
    private static string? Copy(
        SqliteConnection rowConnection, SqliteConnection connection, LoggingSession session, int copyId,
        out (long, long, long) compared, Func<bool>? mustPause, CancellationToken cancellationToken)
    {
        try
        {
            return WriteAndCompare(rowConnection, connection, session, copyId, out compared, mustPause, cancellationToken);
        }
        catch (InvalidDataException)
        {
            compared = default;
            return "its copy cannot be read";
        }
    }

    private static string? WriteAndCompare(
        SqliteConnection rowConnection, SqliteConnection connection, LoggingSession session, int copyId,
        out (long, long, long) compared, Func<bool>? mustPause, CancellationToken cancellationToken)
    {
        compared = default;
        var copied = SampleChunkStore.CopyState(connection, session.ID).Rows;
        var expected = new Digest();
        var samples = new List<DataSample>();
        foreach (var sample in ReadRows(rowConnection, session.ID))
        {
            if (!SampleChunkStore.CanStore(sample)) { return "it has a sample with no value or no time"; }
            expected.Add(new(sample.DeviceSerialNo, sample.DeviceName, sample.ChannelName, sample.Type, sample.Color), sample.TimestampTicks, sample.Value);
            if (expected.Rows % SampleChunkStore.FullChunkRows == 0 && MustPause()) { return PauseProblem; }
            if (expected.Rows <= copied) { continue; }
            samples.Add(sample);
            if (samples.Count == SampleChunkStore.FullChunkRows && !Write()) { return "it changed"; }
        }

        if (samples.Count > 0 && !Write()) { return "it changed"; }
        if (expected.Rows != session.SampleCount) { return $"it has {expected.Rows} samples, and its count is {session.SampleCount}"; }

        var actual = new Digest();
        using var copy = ChunkedSession.TryOpen(connection, copyId);
        compared = SampleChunkStore.CopyState(connection, session.ID); // in the snapshot of the copy
        for (var rows = copy?.ReadRows(); rows?.Read() == true;)
        {
            if (actual.Rows % SampleChunkStore.FullChunkRows == 0 && MustPause()) { return PauseProblem; }
            actual.Add(copy!.Channels[rows.Channel].Label, rows.Ticks, rows.Value);
        }

        return actual.IsSameAs(expected) ? null : "its copy was not the same";

        bool MustPause()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return mustPause?.Invoke() == true;
        }

        bool Write()
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (var transaction = connection.BeginTransaction())
            {
                // The user can delete it meanwhile, and a new recording can get its ID.
                if (!IsSame(connection, session)) { return false; }
                SampleChunkStore.Append(connection, session.ID, samples, copyId);
                transaction.Commit();
            }

            SampleChunkStore.Merge(connection, copyId);
            samples.Clear();
            return true;
        }
    }

    /// <summary>Whether it is still the recording that the conversion started with, and still in rows: another window can convert it too.</summary>
    private static bool IsSame(SqliteConnection connection, LoggingSession session)
    {
        if (SampleChunkStore.Holds(connection, session.ID)) { return false; }
        using var command = SampleChunkStore.Command(
            connection, SameRecording, ("@session", session.ID), ("@recording", session.RecordingId!.Value),
            ("@count", session.SampleCount!.Value), ("@status", (int)session.Status));
        return command.ExecuteScalar() is long and not 0;
    }

    /// <summary>The rows of a recording, in time order and rows of one time in the order that they came, as every reader gets them.</summary>
    private static IEnumerable<DataSample> ReadRows(SqliteConnection connection, int sessionId)
    {
        using var command = SampleChunkStore.Command(
            connection,
            "SELECT TimestampTicks, Value, DeviceSerialNo, DeviceName, ChannelName, Type, Color FROM Samples " +
            "WHERE LoggingSessionID = @session ORDER BY TimestampTicks, ID",
            ("@session", sessionId));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            yield return new DataSample
            {
                LoggingSessionID = sessionId, TimestampTicks = reader.GetInt64(0), Value = reader.IsDBNull(1) ? double.NaN : reader.GetDouble(1),
                DeviceSerialNo = reader.GetString(2), DeviceName = reader.GetString(3), ChannelName = reader.GetString(4),
                Type = (ChannelType)reader.GetInt32(5), Color = reader.GetString(6),
            };
        }
    }

    private void DeleteCopy(SqliteConnection connection, int sessionId)
    {
        try
        {
            SampleChunkStore.DeleteCopy(connection, sessionId);
        }
        catch (Exception ex)
        {
            // It uses space and nothing reads it. The next try, or the delete of the recording, removes it.
            logger.Warning(ex, $"The copy of recording {sessionId} could not be removed yet");
        }
    }

    /// <summary>
    /// The number of samples of each channel, and a hash of their times and values in their order. Not one hash for all,
    /// because the two stores can give two devices' samples of one time in another order.
    /// </summary>
    private sealed class Digest
    {
        private readonly Dictionary<ChunkedChannel.Labels, (long Rows, ulong Hash)> _channels = [];

        public long Rows { get; private set; }

        public void Add(ChunkedChannel.Labels channel, long ticks, double value)
        {
            var (rows, hash) = _channels.GetValueOrDefault(channel);
            _channels[channel] = (rows + 1, Mix(Mix(hash, (ulong)ticks), BitConverter.DoubleToUInt64Bits(value)));
            Rows++;
        }

        public bool IsSameAs(Digest other) =>
            _channels.Count == other._channels.Count
            && _channels.All(channel => other._channels.TryGetValue(channel.Key, out var same) && same == channel.Value);

        private static ulong Mix(ulong hash, ulong value) =>
            BitOperations.RotateLeft((hash ^ value) * 0x9E3779B97F4A7C15, 31) * 0xBF58476D1CE4E5B9;
    }
}
