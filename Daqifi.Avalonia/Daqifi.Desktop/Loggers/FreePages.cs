// Downstream addition — no upstream counterpart, so no `// @port:` marker.

using System.Data.Common;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Gives the pages that deletes freed back to the disk (#1039). SQLite keeps them in its file for later
/// data: on a phone, Delete all of 31 sessions left a 1.25 GB file and an 831 MB WAL with no session.
/// </summary>
/// <remarks>
/// <see cref="DeletedSamplePurge"/> calls this when it has removed the rows. It looks only at the state
/// of the file, not at what was deleted, so it does the same for each table, and it goes on after a
/// restart.
/// </remarks>
internal static class FreePages
{
    /// <summary>
    /// The pages (4 KB) of one step. A step is one write transaction, so a recording that writes waits
    /// for it.
    /// </summary>
    internal const int PagesPerStep = 1_000;

    /// <summary>The state of the file.</summary>
    /// <param name="CanGiveBack">Incremental auto-vacuum is on, so <see cref="GiveBack"/> works.</param>
    internal readonly record struct State(bool CanGiveBack, bool IsWriteAheadLog, long BytesInUse, long FreeBytes);

    internal static State Read(DbConnection connection)
    {
        var pageSize = Pragma(connection, "page_size");

        // First, because it reads the file. "auto_vacuum" alone gives what this connection saw last, and
        // the rewrite uses another connection.
        var free = Pragma(connection, "freelist_count");
        return new State(
            Pragma(connection, "auto_vacuum") == 2,
            Scalar(connection, "PRAGMA journal_mode") is "wal",
            (Pragma(connection, "page_count") - free) * pageSize,
            free * pageSize);
    }

    /// <summary>
    /// Moves the last pages of the file into the free ones, and so makes the file shorter, in steps of
    /// <see cref="PagesPerStep"/> with a pause after each, until no page is free. Needs no more space on
    /// the disk. Does nothing without incremental auto-vacuum.
    /// </summary>
    /// <param name="mayGoOn">Asked before each step after the first. It can wait. <c>false</c> ends the work.</param>
    internal static void GiveBack(DbConnection connection, Func<bool> mayGoOn)
    {
        var free = Pragma(connection, "freelist_count");
        while (free > 0)
        {
            using (var command = connection.CreateCommand())
            {
                // SQLite moves one page for each row that is read.
                command.CommandText = $"PRAGMA incremental_vacuum({PagesPerStep})";
                using var reader = command.ExecuteReader();
                while (reader.Read()) { }
            }

            var left = Pragma(connection, "freelist_count");
            if (left >= free) { return; }
            free = left;
            if (free > 0)
            {
                Thread.Sleep(DeletedSamplePurge.PauseBetweenBatches);
                if (!mayGoOn()) { return; }
            }
        }
    }

    /// <summary>
    /// Copies what it can of the WAL into the main file. <c>false</c> when a reader still needs the state
    /// before the last write: SQLite then cannot use the WAL again from its start, and each write makes it longer.
    /// </summary>
    internal static bool CopyWriteAheadLog(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
        using var reader = command.ExecuteReader();
        return reader.Read() && reader.GetInt64(2) >= reader.GetInt64(1); // the copied pages, and all pages in the WAL
    }

    /// <summary>
    /// Copies the WAL into the main file and makes the WAL empty. The main file gets shorter only here.
    /// </summary>
    /// <remarks>
    /// The first checkpoint does nearly all of the copy, and a writer does not wait for a passive one.
    /// Only the second makes the WAL file shorter, and it holds the write lock for its short rest.
    /// </remarks>
    /// <returns><c>false</c> while a reader or a writer still needs the WAL.</returns>
    internal static bool CutWriteAheadLog(DbConnection connection)
    {
        CopyWriteAheadLog(connection);
        return Pragma(connection, "wal_checkpoint(TRUNCATE)") == 0;
    }

    /// <summary>The first column of the first row: for a checkpoint, 1 when it could not end.</summary>
    private static long Pragma(DbConnection connection, string pragma) =>
        Convert.ToInt64(Scalar(connection, $"PRAGMA {pragma}"));

    private static object? Scalar(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
