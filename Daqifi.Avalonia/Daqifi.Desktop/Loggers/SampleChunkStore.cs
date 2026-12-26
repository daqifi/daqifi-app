// Downstream addition — no upstream counterpart, so no `// @port:` marker.

using Daqifi.Desktop.Channel;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using System.Runtime.InteropServices;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// The compact store for the samples of a recording: chunks of packed rows
/// (<see cref="SampleChunkEncoder"/>) in the app's database, in place of one row of <c>Samples</c> for
/// each sample. A recording is in one of the two stores, never in both. <see cref="ChunkedSession"/>
/// reads it.
/// </summary>
/// <remarks>
/// <para><b>Write.</b> Each commit of the writer adds one small chunk for each device
/// (<see cref="Append"/>), so a crash loses what it lost before: only the samples that no commit had.
/// Small chunks pack badly, so <see cref="Merge"/> then replaces them by one large chunk, in a
/// transaction of its own. The writer holds nothing between two commits, so there is nothing to repair
/// after a crash or a failed commit.</para>
/// <para><b>Tables.</b> The first commit of a recording in this format makes them
/// (<see cref="Schema"/>). They are not in the EF model and need no migration, so a database with no such
/// recording does not change, and its user does not wait for the copy that a migration makes.
/// <see cref="DeletedSamplePurge.PendingTable"/> does the same.</para>
/// <para><b>Older builds.</b> A build that does not know this format looks only in <c>Samples</c>. Without a row
/// there, its start-up deletes the <c>Sessions</c> row, as of a recording that a crash left empty. So each recording has
/// one row there, the marker, whose channel has the name <see cref="MarkerChannel"/>: the older build lists the
/// recording, and its plot shows that name. No reader of this build looks at it. When the user deletes the recording
/// in the older build, the trigger <see cref="KeepTrigger"/> keeps it and puts the marker back, and a second one keeps the
/// names of its devices, so nothing is lost.
/// <see cref="Delete"/> removes the channels and the chunks first, which lets the row go.</para>
/// </remarks>
internal static class SampleChunkStore
{
    internal const string ChannelTable = "ChunkedChannels", ChunkTable = "SampleChunks", KeepTrigger = "KeepChunkedSessions";

    /// <summary>What an older build shows of a recording in this store.</summary>
    internal const string MarkerChannel = "Update DAQiFi to see this recording";

    private static string InsertMarker(string session) =>
        "INSERT INTO Samples (LoggingSessionID, Value, TimestampTicks, Type, DeviceName, ChannelName, DeviceSerialNo, Color) " +
        $"SELECT {session}, 0, COALESCE((SELECT MIN(FirstTicks) FROM {ChunkTable} WHERE LoggingSessionID = {session}), 0), 0, '', '{MarkerChannel}', '', '#FF808080'";

    /// <summary>With its chunks only, the list of its channels is damaged, and it is still a recording.</summary>
    private static string IsHere(string session) =>
        $"EXISTS (SELECT 1 FROM {ChannelTable} WHERE LoggingSessionID = {session}) OR EXISTS (SELECT 1 FROM {ChunkTable} WHERE LoggingSessionID = {session})";

    /// <summary>
    /// The rows of a full chunk: 1.2 s of 16 channels at 3.5 kHz. A larger one is only a little smaller for
    /// each sample, and a zoom reads whole chunks.
    /// </summary>
    internal const int FullChunkRows = 65_536;

    /// <summary>How many small chunks one device can have before some of them become one.</summary>
    internal const int MaxSmallChunks = 16;

    // Stream: the number of the device in the recording. A chunk has the rows of one device, whose
    // times have one step, and not a mix of two clocks.
    // AUTOINCREMENT: the ID gives the order of rows with one time, so a deleted one must not come again.
    private static readonly string Schema =
        $"""
        CREATE TABLE IF NOT EXISTS {ChannelTable} (
            ID INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, LoggingSessionID INTEGER NOT NULL, Stream INTEGER NOT NULL,
            DeviceSerialNo TEXT NOT NULL, DeviceName TEXT NOT NULL, ChannelName TEXT NOT NULL,
            Type INTEGER NOT NULL, Color TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS IX_{ChannelTable}_Session ON {ChannelTable} (LoggingSessionID);
        CREATE TABLE IF NOT EXISTS {ChunkTable} (
            ID INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, LoggingSessionID INTEGER NOT NULL, Stream INTEGER NOT NULL,
            Rows INTEGER NOT NULL, FirstTicks INTEGER NOT NULL, LastTicks INTEGER NOT NULL,
            Summary BLOB NOT NULL, Data BLOB NOT NULL);
        CREATE INDEX IF NOT EXISTS IX_{ChunkTable}_Session ON {ChunkTable} (LoggingSessionID, Stream, ID, Rows, FirstTicks, LastTicks);
        CREATE TRIGGER IF NOT EXISTS {KeepTrigger} BEFORE DELETE ON Sessions
            WHEN {IsHere("OLD.ID")}
            BEGIN
                {InsertMarker("OLD.ID")} WHERE NOT EXISTS (SELECT 1 FROM Samples WHERE LoggingSessionID = OLD.ID AND ChannelName = '{MarkerChannel}');
                SELECT RAISE(IGNORE);
            END;
        CREATE TRIGGER IF NOT EXISTS {KeepTrigger}Metadata BEFORE DELETE ON SessionDeviceMetadata
            WHEN {IsHere("OLD.LoggingSessionID")}
            BEGIN SELECT RAISE(IGNORE); END;
        """;

    /// <summary>Whether the database has the tables, so whether it ever had a recording in this format.</summary>
    internal static bool Exists(DbConnection connection)
    {
        using var command = Command(connection, "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name)", ("@name", ChunkTable));
        return command.ExecuteScalar() is long and not 0;
    }

    /// <summary>Whether the samples of this recording are in this store.</summary>
    internal static bool Holds(DbConnection connection, int sessionId)
    {
        if (!Exists(connection)) { return false; }
        using var command = Command(
            connection, $"SELECT EXISTS (SELECT 1 FROM {ChannelTable} WHERE LoggingSessionID = @session)", ("@session", sessionId));
        return command.ExecuteScalar() is long and not 0;
    }

    /// <summary>
    /// Whether samples of a recording that <see cref="Holds"/> does not find are missing. Either its chunks are there and their
    /// channels are not, and then rows of it are only what a purge has not removed yet. Or it has a count of samples and no rows but the marker.
    /// </summary>
    internal static bool IsLost(DbConnection connection, int sessionId)
    {
        if (!Exists(connection)) { return false; }
        using var command = Command(
            connection,
            // The channels again: a conversion can have ended since Holds.
            $"SELECT NOT EXISTS (SELECT 1 FROM {ChannelTable} WHERE LoggingSessionID = @session) " +
            $"AND (EXISTS (SELECT 1 FROM {ChunkTable} WHERE LoggingSessionID = @session) " +
            "OR (EXISTS (SELECT 1 FROM Sessions WHERE ID = @session AND SampleCount > 0) " +
            "AND NOT EXISTS (SELECT 1 FROM Samples WHERE LoggingSessionID = @session AND ChannelName <> @marker)))",
            ("@session", sessionId), ("@marker", MarkerChannel));
        return command.ExecuteScalar() is long and not 0;
    }

    /// <summary>The number of samples of a recording and its first and last time.</summary>
    internal readonly record struct Totals(long Rows, long FirstTicks, long LastTicks);

    /// <summary>
    /// The totals of each recording in this store, or of <paramref name="sessionId"/> only. From one index,
    /// which has an entry for each chunk: 3,000 for one hour of 16 channels at 3.5 kHz.
    /// </summary>
    internal static Dictionary<int, Totals> ReadTotals(DbConnection connection, int? sessionId = null)
    {
        var totals = new Dictionary<int, Totals>();
        var wasClosed = connection.State != System.Data.ConnectionState.Open;
        if (wasClosed) { connection.Open(); }
        try
        {
            if (!Exists(connection)) { return totals; }
            using var command = Command(
                connection,
                $"SELECT LoggingSessionID, SUM(Rows), MIN(FirstTicks), MAX(LastTicks) FROM {ChunkTable} " +
                (sessionId is null ? "" : "WHERE LoggingSessionID = @session ") + "GROUP BY LoggingSessionID",
                ("@session", sessionId ?? 0));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                totals[reader.GetInt32(0)] = new(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
            }

            return totals;
        }
        finally
        {
            if (wasClosed) { connection.Close(); }
        }
    }

    /// <summary>The IDs of the recordings in this store, also of one whose channels are lost: the start of the app deletes an empty recording.</summary>
    internal static List<int> ReadSessionIds(LoggingContext context)
    {
        context.Database.OpenConnection();
        try
        {
            var connection = context.Database.GetDbConnection();
            var ids = new List<int>();
            if (!Exists(connection)) { return ids; }
            using var command = Command(
                connection,
                $"SELECT LoggingSessionID FROM {ChannelTable} WHERE LoggingSessionID >= 0 " +
                $"UNION SELECT LoggingSessionID FROM {ChunkTable} WHERE LoggingSessionID >= 0");
            using var reader = command.ExecuteReader();
            while (reader.Read()) { ids.Add(reader.GetInt32(0)); }
            return ids;
        }
        finally
        {
            context.Database.CloseConnection();
        }
    }

    /// <summary>The number of samples that the database has of a recording, whichever store they are in.</summary>
    internal static long CountSamples(LoggingContext context, int sessionId) =>
        ReadTotals(context.Database.GetDbConnection(), sessionId).TryGetValue(sessionId, out var chunked)
            ? chunked.Rows
            : context.Samples.LongCount(s => s.LoggingSessionID == sessionId);

    /// <summary>
    /// Adds the samples of one recording, in the transaction that the caller started and commits. After an
    /// exception, the caller must roll back. Call <see cref="Merge"/> after the commit.
    /// </summary>
    /// <remarks>A chunk has its rows in time order, and rows of one time in the order that they came: the
    /// order in which every reader of <c>Samples</c> gets them.</remarks>
    /// <param name="connection">The connection with the transaction.</param>
    /// <param name="sessionId">The recording.</param>
    /// <param name="samples">The samples, in the order that they came.</param>
    /// <param name="copyId">The <see cref="CopyId"/> when they are for the copy of a conversion.</param>
    /// <exception cref="InvalidOperationException">The recording has no <c>Sessions</c> row: it was deleted.</exception>
    internal static void Append(SqliteConnection connection, int sessionId, List<DataSample> samples, int? copyId = null)
    {
        // The ID of a deleted recording is used again. Samples that came late must not be there for the next one.
        using (var exists = Command(connection, "SELECT EXISTS (SELECT 1 FROM Sessions WHERE ID = @session)", ("@session", sessionId)))
        {
            if (exists.ExecuteScalar() is not (long and not 0)) { throw new InvalidOperationException($"Recording {sessionId} is not there."); }
        }

        Run(connection, Schema);
        var isFirst = copyId is null && !Holds(connection, sessionId);
        sessionId = copyId ?? sessionId;
        var channels = new ChannelIds(connection, sessionId);
        var streams = new SortedDictionary<int, List<(long Ticks, int Channel, double Value)>>();
        foreach (var sample in samples)
        {
            if (!CanStore(sample))
            {
                throw new InvalidOperationException("Cannot store a sample with no value or no time.");
            }

            var (id, stream) = channels.Of(sample);
            if (!streams.TryGetValue(stream, out var rows)) { streams[stream] = rows = []; }
            // SQLite stores -0 as 0 in a row. An export must not say "-0" in only one of the formats.
            rows.Add((sample.TimestampTicks, id, sample.Value + 0.0));
        }

        var encoder = new SampleChunkEncoder();
        var check = new SampleChunkDecoder();
        foreach (var (stream, unordered) in streams)
        {
            var rows = InTimeOrder(unordered);
            for (var from = 0; from < rows.Count; from += FullChunkRows)
            {
                encoder.Clear();
                foreach (var (ticks, channel, value) in CollectionsMarshal.AsSpan(rows)[from..Math.Min(rows.Count, from + FullChunkRows)])
                {
                    encoder.Add(ticks, channel, value);
                }

                Insert(connection, sessionId, stream, encoder, check);
            }
        }

        if (isFirst && samples.Count > 0) { Run(connection, InsertMarker("@session"), ("@session", sessionId)); }
    }

    /// <summary>Every reader makes a <see cref="DateTime"/> of a stored time. No time of the app can be outside of its range.</summary>
    internal static bool CanStore(DataSample sample) =>
        sample.TimestampTicks >= DateTime.MinValue.Ticks && sample.TimestampTicks <= DateTime.MaxValue.Ticks && !double.IsNaN(sample.Value);

    private static List<(long Ticks, int Channel, double Value)> InTimeOrder(List<(long Ticks, int Channel, double Value)> rows)
    {
        for (var i = 1; i < rows.Count; i++)
        {
            // OrderBy keeps the order of equal times. List.Sort does not.
            if (rows[i].Ticks < rows[i - 1].Ticks) { return rows.OrderBy(row => row.Ticks).ToList(); }
        }

        return rows;
    }

    private static void Insert(SqliteConnection connection, int sessionId, int stream, SampleChunkEncoder encoder, SampleChunkDecoder check)
    {
        var data = encoder.Encode(check);
        Run(connection,
            $"INSERT INTO {ChunkTable} (LoggingSessionID, Stream, Rows, FirstTicks, LastTicks, Summary, Data) " +
            "VALUES (@session, @stream, @rows, @first, @last, @summary, @data)",
            ("@session", sessionId), ("@stream", stream), ("@rows", encoder.Rows), ("@first", encoder.MinTicks),
            ("@last", encoder.MaxTicks), ("@summary", encoder.Summary()), ("@data", data));
    }

    /// <summary>
    /// Replaces small chunks of the recording by one, for each device that has enough of them. In a
    /// transaction of its own. A failure loses nothing: the small chunks stay and are read as they are.
    /// </summary>
    /// <remarks>
    /// All of them become one when they fill a chunk. A slow recording fills one after hours, and each commit has only
    /// some rows. Then, at <see cref="MaxSmallChunks"/>, the newest ones become one, together with each older one that
    /// is less than two times as large as those after it. So a row is packed again only a few times, and a
    /// recording has at most <see cref="MaxSmallChunks"/> small chunks for each device.
    /// </remarks>
    internal static void Merge(SqliteConnection connection, int sessionId)
    {
        if (!Exists(connection)) { return; }
        foreach (var stream in StreamsOf(connection, sessionId))
        {
            var ids = ChunksToMerge(connection, sessionId, stream);
            if (ids.Count < 2) { continue; }

            // It takes the write lock first. Nothing else changes the chunks of a recording that is being
            // written, but a delete can have removed them since the read above.
            using var transaction = connection.BeginTransaction();
            var rows = new List<(long Ticks, int Channel, double Value)>();
            var decoder = new SampleChunkDecoder();
            var isGone = false;
            foreach (var id in ids)
            {
                if (ReadChunk(connection, id) is not { } data) { isGone = true; break; }
                decoder.Decode(data);
                decoder.AddRowsTo(rows);
            }

            if (isGone) { continue; }
            var encoder = new SampleChunkEncoder();
            foreach (var (ticks, channel, value) in InTimeOrder(rows)) { encoder.Add(ticks, channel, value); }
            Insert(connection, sessionId, stream, encoder, decoder);
            // The IDs are the newest of the stream, with nothing between them but other streams.
            Run(connection,
                $"DELETE FROM {ChunkTable} WHERE LoggingSessionID = @session AND Stream = @stream AND ID BETWEEN @first AND @last",
                ("@session", sessionId), ("@stream", stream), ("@first", ids[0]), ("@last", ids[^1]));
            transaction.Commit();
        }
    }

    private static List<int> StreamsOf(SqliteConnection connection, int sessionId)
    {
        using var command = Command(
            connection, $"SELECT DISTINCT Stream FROM {ChannelTable} WHERE LoggingSessionID = @session", ("@session", sessionId));
        using var reader = command.ExecuteReader();
        var streams = new List<int>();
        while (reader.Read()) { streams.Add(reader.GetInt32(0)); }
        return streams;
    }

    /// <summary>The chunks that <see cref="Merge"/> makes one of, in their order. Fewer than two when there is nothing to do.</summary>
    private static List<long> ChunksToMerge(SqliteConnection connection, int sessionId, int stream)
    {
        // The newest first, up to the last full one. A small chunk before a full one stays: to move its rows
        // behind the full one would change the order of rows with one time.
        var small = new List<(long Id, long Rows)>();
        using (var command = Command(
            connection,
            $"SELECT ID, Rows FROM {ChunkTable} WHERE LoggingSessionID = @session AND Stream = @stream ORDER BY ID DESC LIMIT @limit",
            ("@session", sessionId), ("@stream", stream), ("@limit", 4 * MaxSmallChunks)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read() && reader.GetInt64(1) < FullChunkRows) { small.Add((reader.GetInt64(0), reader.GetInt64(1))); }
        }

        var count = small.Count;
        if (small.Sum(chunk => chunk.Rows) < FullChunkRows)
        {
            if (count < MaxSmallChunks) { return []; }
            count = 0;
            for (var rows = 0L; count < small.Count && (count < 2 || small[count].Rows < 2 * rows); count++) { rows += small[count].Rows; }
        }

        var ids = small.Take(count).Select(chunk => chunk.Id).ToList();
        ids.Reverse();
        return ids;
    }

    /// <summary>The bytes of a chunk, or null when it is not there any more.</summary>
    internal static byte[]? ReadChunk(DbConnection connection, long id)
    {
        using var command = Command(connection, $"SELECT Data FROM {ChunkTable} WHERE ID = @id", ("@id", id));
        return command.ExecuteScalar() as byte[];
    }

    /// <summary>
    /// Deletes the samples of a recording, in the caller's transaction, if they are in this store. Call it
    /// before the delete of the <c>Sessions</c> row, which <see cref="KeepTrigger"/> refuses until then.
    /// </summary>
    /// <remarks>
    /// One hour of 16 channels at 3.5 kHz takes 13 ms on a desktop and 50 ms on a phone, so it needs no work
    /// in the background as the rows of <c>Samples</c> do (<see cref="DeletedSamplePurge"/>).
    /// </remarks>
    internal static void Delete(DbConnection connection, int sessionId)
    {
        if (!Exists(connection)) { return; }
        Run(connection,
            $"DELETE FROM {ChannelTable} WHERE LoggingSessionID IN (@session, @copy); " +
            $"DELETE FROM {ChunkTable} WHERE LoggingSessionID IN (@session, @copy)",
            ("@session", sessionId), ("@copy", CopyId(sessionId)));
    }

    /// <summary>
    /// The ID that the copy of a recording has while <see cref="RecordingConverter"/> makes it. It is negative, and the
    /// ID of a recording is not, so no reader takes the copy for a recording.
    /// </summary>
    internal static int CopyId(int sessionId) => -1 - sessionId;

    /// <summary>
    /// What identifies the chunks of a copy: their number, their rows and the last ID. An ID is never used again, so
    /// the same answer means the same chunks.
    /// </summary>
    internal static (long Chunks, long Rows, long LastId) CopyState(DbConnection connection, int sessionId)
    {
        if (!Exists(connection)) { return default; }
        using var command = Command(
            connection, $"SELECT COUNT(*), COALESCE(SUM(Rows), 0), COALESCE(MAX(ID), 0) FROM {ChunkTable} WHERE LoggingSessionID = @copy",
            ("@copy", CopyId(sessionId)));
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    /// <summary>Removes the copy that a conversion left, in a transaction of its own.</summary>
    internal static void DeleteCopy(DbConnection connection, int sessionId)
    {
        // Not Delete: it removes the recording too.
        if (!Exists(connection)) { return; }
        using var transaction = connection.BeginTransaction();
        Run(connection,
            $"DELETE FROM {ChannelTable} WHERE LoggingSessionID = @copy; DELETE FROM {ChunkTable} WHERE LoggingSessionID = @copy",
            ("@copy", CopyId(sessionId)));
        transaction.Commit();
    }

    /// <summary>Removes each copy that a conversion left, for when nothing goes on with them.</summary>
    internal static void DeleteCopies(DbConnection connection)
    {
        if (!Exists(connection)) { return; }
        using (var any = Command(connection, $"SELECT EXISTS (SELECT 1 FROM {ChannelTable} WHERE LoggingSessionID < 0)"))
        {
            if (any.ExecuteScalar() is not (long and not 0)) { return; }
        }

        using var transaction = connection.BeginTransaction();
        Run(connection, $"DELETE FROM {ChannelTable} WHERE LoggingSessionID < 0; DELETE FROM {ChunkTable} WHERE LoggingSessionID < 0");
        transaction.Commit();
    }

    /// <summary>Makes the copy the recording, in the caller's transaction.</summary>
    /// <remarks>
    /// SQLite writes only the first page of a row whose size stays the same. The numbers 0 and 1 have no byte in a row, and
    /// their copies, -1 and -2, have one. All bytes of the recording would then be written again, with the write lock:
    /// 7 s for 0.5 GB. So the stream of these two recordings gets the byte: 0 and 1 (no byte) become 2 and 3 (one byte), and
    /// 2, 3 and so on (one byte) become 128, 129 and so on (two bytes).
    /// </remarks>
    internal static void UseCopy(DbConnection connection, int sessionId)
    {
        var more = sessionId > 1 ? "0" : "CASE WHEN Stream <= 1 THEN 2 ELSE 126 END";
        Run(connection,
            $"UPDATE {ChannelTable} SET LoggingSessionID = @session, Stream = Stream + {more} WHERE LoggingSessionID = @copy; " +
            $"UPDATE {ChunkTable} SET LoggingSessionID = @session, Stream = Stream + {more} WHERE LoggingSessionID = @copy; " + InsertMarker("@session"),
            ("@session", sessionId), ("@copy", CopyId(sessionId)));
    }

    internal static DbCommand Command(DbConnection connection, string sql, params ReadOnlySpan<(string Name, object Value)> parameters)
    {
        // SqliteConnection gives the command the open transaction, if there is one.
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) { SessionDataRepository.AddParameter(command, name, value); }
        return command;
    }

    private static void Run(DbConnection connection, string sql, params ReadOnlySpan<(string Name, object Value)> parameters)
    {
        using var command = Command(connection, sql, parameters);
        command.ExecuteNonQuery();
    }

    /// <summary>The channel IDs of one recording. A channel gets its row at its first sample.</summary>
    private sealed class ChannelIds
    {
        private readonly SqliteConnection _connection;
        private readonly int _sessionId;
        private readonly Dictionary<ChunkedChannel.Labels, (int Id, int Stream)> _known = [];
        private readonly Dictionary<(string Serial, string Device), int> _streams = [];

        // Nearly every sample has the labels of the sample one frame before it.
        private readonly List<(DataSample Sample, (int Id, int Stream) Channel)> _seen = [];
        private int _next;

        public ChannelIds(SqliteConnection connection, int sessionId)
        {
            (_connection, _sessionId) = (connection, sessionId);
            foreach (var channel in ChunkedChannel.ReadAll(connection, sessionId))
            {
                _known[channel.Label] = (channel.Id, channel.Stream);
                _streams[(channel.Label.DeviceSerialNo, channel.Label.DeviceName)] = channel.Stream;
            }
        }

        public (int Id, int Stream) Of(DataSample sample)
        {
            for (var i = 0; i < _seen.Count; i++)
            {
                if (_next >= _seen.Count) { _next = 0; }
                var (seen, known) = _seen[_next++];
                if (seen.ChannelName == sample.ChannelName && seen.DeviceSerialNo == sample.DeviceSerialNo
                    && seen.DeviceName == sample.DeviceName && seen.Type == sample.Type && seen.Color == sample.Color)
                {
                    return known;
                }
            }

            var label = new ChunkedChannel.Labels(sample.DeviceSerialNo, sample.DeviceName, sample.ChannelName, sample.Type, sample.Color);
            if (!_known.TryGetValue(label, out var channel)) { _known[label] = channel = Add(label); }
            _seen.Add((sample, channel));
            _next = _seen.Count;
            return channel;
        }

        private (int Id, int Stream) Add(ChunkedChannel.Labels label)
        {
            if (!_streams.TryGetValue((label.DeviceSerialNo, label.DeviceName), out var stream))
            {
                _streams[(label.DeviceSerialNo, label.DeviceName)] = stream = _streams.Values.DefaultIfEmpty(-1).Max() + 1;
            }

            using var command = Command(
                _connection,
                $"INSERT INTO {ChannelTable} (LoggingSessionID, Stream, DeviceSerialNo, DeviceName, ChannelName, Type, Color) " +
                "VALUES (@session, @stream, @serial, @device, @name, @type, @color) RETURNING ID",
                ("@session", _sessionId), ("@stream", stream), ("@serial", label.DeviceSerialNo), ("@device", label.DeviceName),
                ("@name", label.ChannelName), ("@type", (int)label.Type), ("@color", label.Color));
            return (Convert.ToInt32(command.ExecuteScalar()), stream);
        }
    }
}
