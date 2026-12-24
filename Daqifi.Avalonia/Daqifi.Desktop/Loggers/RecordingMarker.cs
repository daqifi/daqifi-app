// Downstream addition (#1181) — no upstream counterpart, so no `// @port:` marker.

using System.Collections.Concurrent;
using Daqifi.Desktop.Common.Loggers;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Finds the recordings that a crash or a force-stop cut, so that the next start can say so one time.
/// </summary>
/// <remarks>
/// <para>
/// The database cannot answer this. A session with no sample count is also one that the user stopped
/// just before the app closed, and one that an earlier version cut. So each recording has a small file
/// beside the database, which carries the identity of the recording and is locked while it records. A
/// normal stop removes the file. A file that has no lock is a recording whose process ended. The system
/// releases the lock then, as for <see cref="ImportLease"/>, so a recording of another window that
/// still runs is not taken for a cut one.
/// </para>
/// <para>
/// A process can end between any two steps. The file is made after the row of the session is saved and
/// before the first sample, so without it there are no samples. It gets one byte before it is
/// removed: a file with content is done, also when the removal did not occur. A start marks the
/// file as done after the notice shows, so an end before that shows the notice at the next start.
/// </para>
/// </remarks>
internal static class RecordingMarker
{
    private static readonly ConcurrentDictionary<Guid, FileStream> Held = new();

    /// <summary>The folder of the markers of a database, or null for a database that is not a file.</summary>
    internal static string? DirectoryFor(string? databasePath) => ImportLease.LockPath(databasePath, ".recordings");

    /// <summary>Marks <paramref name="recording"/> as open. Never throws: a recording is worth more than its notice.</summary>
    public static void Hold(string? databasePath, Guid recording)
    {
        try
        {
            if (DirectoryFor(databasePath) is not { } directory) { return; }

            Directory.CreateDirectory(directory);
            Held[recording] = Open(Path.Combine(directory, recording.ToString("N")), FileMode.CreateNew);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Warning(ex, "Could not mark a recording as open. If the app closes during it, the next start does not say so.");
        }
    }

    /// <summary>The recording stopped, or it never started. Does nothing when it has no marker.</summary>
    public static void Release(Guid? recording)
    {
        if (recording is { } id && Held.TryRemove(id, out var marker))
        {
            Finish(marker);
        }
    }

    /// <summary>
    /// Gives <paramref name="show"/> one sentence for each recording that ended with its process and
    /// has samples, the oldest first. Each is given one time, unless <paramref name="show"/> throws.
    /// Never throws. It can count samples, so not on the UI thread of the phone.
    /// </summary>
    public static void ReportCut(IDbContextFactory<LoggingContext> contexts, Action<string> show)
    {
        var markers = new Dictionary<Guid, FileStream>();
        try
        {
            using var context = contexts.CreateDbContext();
            var directory = DirectoryFor(context.Database.GetDbConnection().DataSource);
            if (directory is null || !Directory.Exists(directory)) { return; }

            foreach (var path in Directory.GetFiles(directory))
            {
                if (Guid.TryParseExact(Path.GetFileName(path), "N", out var id) && TryTake(path) is { } marker)
                {
                    markers[id] = marker;
                }
            }

            if (markers.Count == 0) { return; }

            // By identity: the ID of a deleted session goes to a new one.
            var ids = markers.Keys.Select(id => (Guid?)id).ToList();
            foreach (var session in context.Sessions.AsNoTracking()
                         .Where(s => ids.Contains(s.RecordingId)).OrderBy(s => s.ID).ToList())
            {
                // The list counts it too, but not while another window is open.
                var samples = session.SampleCount
                              ?? context.Samples.LongCount(sample => sample.LoggingSessionID == session.ID);
                if (samples > 0)
                {
                    var notice = Describe(session.Name, samples);
                    AppLogger.Instance.Information(notice);
                    show(notice);
                }

                Finish(markers[session.RecordingId!.Value]);
                markers.Remove(session.RecordingId.Value);
            }

            // Deleted since, or removed at this start because it had no samples.
            foreach (var marker in markers.Values) { Finish(marker); }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "Could not say which recordings stopped when the app closed. The next start tries again.");
        }
        finally
        {
            foreach (var marker in markers.Values) { marker.Dispose(); }
        }
    }

    internal static string Describe(string session, long samples) =>
        $"The recording \"{session}\" stopped when the app closed. {(samples == 1 ? "1 sample is" : $"{samples:N0} samples are")} saved in Logged Data.";

    /// <summary>Takes a marker for this start. Null while its recording runs, or when it is done.</summary>
    private static FileStream? TryTake(string path)
    {
        try
        {
            var marker = Open(path, FileMode.Open);
            if (marker.Length == 0) { return marker; }

            Finish(marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Its recording runs, or another window that starts took it.
        }

        return null;
    }

    private static void Finish(FileStream marker)
    {
        try
        {
            using (marker) { marker.WriteByte(1); }
        }
        catch (IOException ex)
        {
            AppLogger.Instance.Warning(ex, "Could not mark a recording as stopped.");
        }

        try
        {
            File.Delete(marker.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Warning(ex, "Could not remove the marker of a recording that stopped.");
        }
    }

    // No buffer: the byte of a done marker must be in the file before the file is removed.
    private static FileStream Open(string path, FileMode mode) =>
        new(path, mode, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
}
