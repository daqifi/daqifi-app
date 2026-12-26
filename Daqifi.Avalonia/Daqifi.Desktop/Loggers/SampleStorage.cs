// Downstream addition — no upstream counterpart, so no `// @port:` marker.

using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Writes samples to the store that their recording uses: rows of <c>Samples</c>, or chunks
/// (<see cref="SampleChunkStore"/>).
/// </summary>
/// <remarks>
/// A recording stays in the store of its first commit, and the database says which one that is. So a change of
/// the setting in the middle of a recording, or a crash, cannot divide it.
/// </remarks>
internal static class SampleStorage
{
    private static int _lastNotPacked = -1;

    /// <summary>
    /// Adds <paramref name="samples"/>, of one or more recordings, in the transaction that the caller started
    /// and commits. After an exception, the caller must roll back. Call <see cref="AfterCommit"/> after the commit.
    /// </summary>
    /// <param name="context">The context with the transaction.</param>
    /// <param name="samples">The samples, in the order that they came.</param>
    /// <param name="newInChunks">Whether a recording that has no sample yet gets chunks.</param>
    /// <returns>The recordings that got chunks.</returns>
    internal static List<int> Insert(LoggingContext context, List<DataSample> samples, bool newInChunks)
    {
        var inChunks = new List<int>();
        var connection = context.Database.GetDbConnection();
        if (!newInChunks && !SampleChunkStore.Exists(connection))
        {
            context.InsertSamples(samples);
            return inChunks;
        }

        // Almost always one recording. Two only when one starts before the samples of the last one are stored.
        foreach (var recording in samples.GroupBy(sample => sample.LoggingSessionID))
        {
            var ofRecording = recording.Count() == samples.Count ? samples : recording.ToList();
            if (SampleChunkStore.Holds(connection, recording.Key)
                || (newInChunks && !context.Samples.Any(sample => sample.LoggingSessionID == recording.Key)))
            {
                SampleChunkStore.Append((SqliteConnection)connection, recording.Key, ofRecording);
                inChunks.Add(recording.Key);
            }
            else
            {
                context.InsertSamples(ofRecording);
            }
        }

        return inChunks;
    }

    /// <summary>
    /// Makes large chunks of the small ones of <paramref name="inChunks"/>, the result of <see cref="Insert"/>.
    /// The samples are committed, so a failure here is only a log entry: the next commit tries it again.
    /// </summary>
    internal static void AfterCommit(LoggingContext context, List<int> inChunks, IAppLogger logger)
    {
        foreach (var sessionId in inChunks)
        {
            try
            {
                // The end of the transaction closed it. The context closes it again.
                context.Database.OpenConnection();
                SampleChunkStore.Merge((SqliteConnection)context.Database.GetDbConnection(), sessionId);
            }
            catch (Exception ex)
            {
                // One time for a recording: a chunk that cannot be read comes here at each commit.
                if (Interlocked.Exchange(ref _lastNotPacked, sessionId) != sessionId)
                {
                    logger.Warning(ex, $"The small chunks of recording {sessionId} were not packed. They stay as they are.");
                }
            }
        }
    }
}
