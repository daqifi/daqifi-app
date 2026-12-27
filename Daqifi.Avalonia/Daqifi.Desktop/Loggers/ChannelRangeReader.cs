// Downstream addition — no upstream counterpart, so no `// @port:` marker.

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
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(most);
        using var context = contexts.CreateDbContext();
        using var stop = new LoggingSessionSampleSource.StopQueryOnCancel(context, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            // A delete removes the recording first and its samples later, and its number is used again.
            using var snapshot = SessionDataRepository.TryBeginSessionSnapshot(connection, session.ID, session.RecordingId);
            if (snapshot is null) { return null; }
            using var chunked = ChunkedSession.TryOpen(connection, session.ID);
            return chunked is not null
                ? chunked.ReadChannel(deviceSerialNo, channelName, fromTicks, toTicks, most, cancellationToken)
                : ReadRows(connection, session.ID, deviceSerialNo, channelName, fromTicks, toTicks, most, cancellationToken);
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
