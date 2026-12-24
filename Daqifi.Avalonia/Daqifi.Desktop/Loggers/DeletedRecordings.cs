// Downstream addition — no upstream counterpart, so no `// @port:` marker.

using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// The IDs of the sessions that this process deleted, for each database.
/// </summary>
/// <remarks>
/// <para>After a failed commit, <see cref="SessionSampleWriter"/> keeps the samples of a recording and tries again. The
/// user can delete that recording meanwhile. A sample has only the session's ID, and a deleted ID can be given again.
/// So the old samples went into the next recording, or, with no row for the ID, each commit failed and no later
/// recording was stored.</para>
/// <para>The writer drops the samples of an ID that is here. That is safe because a new recording does not
/// get such an ID (<see cref="NextRecordingId"/>). An import can get one: it does not use the writer.</para>
/// <para>A missing row alone does not show a delete: a recording can send samples before its row is saved.</para>
/// </remarks>
internal static class DeletedRecordings
{
    // The value: whether the delete is committed. False while it runs.
    private static readonly ConcurrentDictionary<(string Database, int Id), bool> Ids = new();

    /// <summary>
    /// Call it before the transaction of a delete. No recording gets the ID from now on, and the writer stores nothing for it.
    /// If the delete does not commit, the end of the result takes that back.
    /// </summary>
    internal static Deletion Begin(DbConnection connection, int sessionId) => new((Database(connection), sessionId));

    /// <summary>
    /// The deleted ones of <paramref name="sessionIds"/>, or null while a delete of one of them runs. Call it in the
    /// write transaction that stores their samples: then no delete can commit, and no import can take an ID, before
    /// the samples are stored.
    /// </summary>
    internal static HashSet<int>? Among(DbConnection connection, IEnumerable<int> sessionIds)
    {
        if (Ids.IsEmpty) { return []; }
        var database = Database(connection);
        var deleted = new HashSet<int>();
        foreach (var id in sessionIds)
        {
            if (!Ids.TryGetValue((database, id), out var isCommitted)) { continue; }
            if (!isCommitted) { return null; }
            deleted.Add(id);
        }

        return deleted;
    }

    /// <summary>The ID for a new recording: <paramref name="free"/>, or the first one after it that is not here.</summary>
    internal static int NextRecordingId(DbConnection connection, int free)
    {
        var database = Database(connection);
        while (Ids.ContainsKey((database, free))) { free++; }
        return free;
    }

    internal sealed class Deletion : IDisposable
    {
        private readonly (string Database, int Id) _key;
        private readonly bool _wasDeleted;
        private bool _isCommitted;

        internal Deletion((string Database, int Id) key)
        {
            _key = key;
            _wasDeleted = Ids.TryGetValue(key, out var isCommitted) && isCommitted; // and an import got the ID after that
            Ids[key] = false;
        }

        /// <summary>Call it after the commit of the delete.</summary>
        internal void Committed()
        {
            _isCommitted = true;
            Ids[_key] = true;
        }

        public void Dispose()
        {
            if (_isCommitted) { return; }
            if (_wasDeleted) { Ids[_key] = true; }
            else { Ids.TryRemove(_key, out _); }
        }
    }

    // Not connection.DataSource: an open connection gives the path that SQLite resolved, and a closed one the path that
    // it was made with. With a symbolic link in the path, they differ.
    private static string Database(DbConnection connection) =>
        Path.GetFullPath(new SqliteConnectionStringBuilder(connection.ConnectionString).DataSource);
}
