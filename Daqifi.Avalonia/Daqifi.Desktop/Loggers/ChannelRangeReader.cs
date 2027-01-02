using Daqifi.Desktop.Exporter;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Logger;

/// <summary>Samples of one channel of a recording, in the order of their time.</summary>
/// <param name="Ticks">The time of each sample.</param>
/// <param name="Values">The value of each sample, as it is stored. It can be infinite, from a scale expression.</param>
/// <param name="IsCut">The range has more samples, after these.</param>
public sealed record ChannelSamples(long[] Ticks, double[] Values, bool IsCut);

/// <summary>
/// Reads one channel of a recording in a time range, for a calculation that needs each sample. Use it instead of the
/// tables: it knows how a recording is stored (rows of <c>Samples</c>, or <see cref="SampleChunkStore"/>).
/// </summary>
public sealed class ChannelRangeReader(IDbContextFactory<LoggingContext> contexts)
{
    /// <summary>
    /// Reads the first samples of the range. Not on the UI thread. It can run while the recording is being written.
    /// </summary>
    /// <param name="session">The recording.</param>
    /// <param name="deviceSerialNo">The device, as <see cref="DataSample.DeviceSerialNo"/> has it.</param>
    /// <param name="channelName">The channel, as <see cref="DataSample.ChannelName"/> has it.</param>
    /// <param name="fromTicks">The start of the range, which is in it.</param>
    /// <param name="toTicks">The end of the range, which is in it.</param>
    /// <param name="most">The most samples to read.</param>
    /// <param name="cancellationToken">Stops the read, also while the database looks for the next sample.</param>
    /// <returns>
    /// The samples; none when the channel has none there. Null when the recording was deleted.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ChannelSamples? Read(
        LoggingSession session, string deviceSerialNo, string channelName, long fromTicks, long toTicks, int most, CancellationToken cancellationToken)
    {
        ChannelSamples? samples = null;
        ReadPages(session, deviceSerialNo, channelName, fromTicks, toTicks, most, most, page => { samples = page; return false; }, cancellationToken);
        return samples;
    }

    /// <summary>
    /// Gives the samples of the range to <paramref name="take"/> in pages, until it gives false. The list of the chunks of the
    /// recording is read one time and not for each page: in a recording of a day, that list took most of the time. All the
    /// pages are of one snapshot, so they are complete also when the recording is deleted meanwhile. Not on the UI thread.
    /// </summary>
    /// <param name="first">The most samples in the first page.</param>
    /// <param name="next">The most samples in each other page.</param>
    /// <param name="take">Gets one page or more. Only a range without samples gives an empty one.</param>
    /// <returns>False when the recording was deleted. Then there is no page.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public bool ReadPages(
        LoggingSession session, string deviceSerialNo, string channelName, long fromTicks, long toTicks, int first, int next,
        Func<ChannelSamples, bool> take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(first);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(next);
        using var context = contexts.CreateDbContext();
        using var stop = new LoggingSessionSampleSource.StopQueryOnCancel(context, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            // A delete removes the recording first and its samples later, and its number is used again.
            using var snapshot = SessionDataRepository.TryBeginSessionSnapshot(connection, session.ID, session.RecordingId);
            if (snapshot is null) { return false; }
            using var chunked = ChunkedSession.TryOpen(connection, session.ID);
            // The next page starts at the time of the last sample, because more samples can have that time. It leaves out the ones that it had.
            var (size, known) = (first, 0);
            while (true)
            {
                var page = chunked is not null
                    ? chunked.ReadChannel(deviceSerialNo, channelName, fromTicks, toTicks, size + known, cancellationToken)
                    : ReadRows(connection, session.ID, deviceSerialNo, channelName, fromTicks, toTicks, size + known, cancellationToken);
                if (!take(known == 0 ? page : new ChannelSamples(page.Ticks[known..], page.Values[known..], page.IsCut)) || !page.IsCut) { return true; }
                fromTicks = page.Ticks[^1];
                known = page.Ticks.Length - Array.IndexOf(page.Ticks, fromTicks);
                size = next;
            }
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
    }

    private static ChannelSamples ReadRows(
        SqliteConnection connection, int sessionId, string deviceSerialNo, string channelName, long fromTicks, long toTicks, int most,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        // The index is on the recording and the time, and has the ID last. So this reads the rows of the range only, of
        // every channel, and sorts nothing.
        command.CommandText =
            "SELECT TimestampTicks, Value FROM Samples WHERE LoggingSessionID = @session AND TimestampTicks BETWEEN @from AND @to " +
            "AND ChannelName = @channel AND DeviceSerialNo = @device ORDER BY TimestampTicks, ID";
        command.Parameters.AddWithValue("@session", sessionId);
        command.Parameters.AddWithValue("@from", fromTicks);
        command.Parameters.AddWithValue("@to", toTicks);
        command.Parameters.AddWithValue("@channel", channelName);
        command.Parameters.AddWithValue("@device", deviceSerialNo);
        var ticks = new List<long>();
        var values = new List<double>();
        var isCut = false;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ticks.Count == most) { isCut = true; break; }
            ticks.Add(reader.GetInt64(0));
            values.Add(reader.GetDouble(1));
        }

        return new ChannelSamples([.. ticks], [.. values], isCut);
    }
}
