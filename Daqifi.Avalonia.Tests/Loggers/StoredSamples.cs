using System.Data;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The samples that a database holds, whatever their format. A test that reads the table <c>Samples</c> itself sees only
/// one marker row of a compact recording, so it can't tell a lost sample from a stored one.
/// </summary>
internal static class StoredSamples
{
    /// <summary>All samples of all recordings, by time and then by channel, also those that no session owns.</summary>
    internal static List<DataSample> AllSamples(this LoggingContext context) =>
        context.SessionsWithSamples()
            .SelectMany(context.SamplesOf)
            .OrderBy(sample => sample.TimestampTicks)
            .ThenBy(sample => sample.ChannelName, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Makes the database refuse the samples of a recording that has <paramref name="after"/> or more, in either format.
    /// </summary>
    internal static void RefuseSamples(this LoggingContext context, int after = 0, string trigger = "RefuseSamples")
    {
        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText =
            $"""
            {SampleChunkStore.Schema}
            CREATE TRIGGER {trigger} BEFORE INSERT ON {SampleChunkStore.ChunkTable}
                WHEN (SELECT COALESCE(SUM(Rows), 0) FROM {SampleChunkStore.ChunkTable} WHERE LoggingSessionID = NEW.LoggingSessionID) >= {after}
                BEGIN SELECT RAISE(ABORT, 'refused by the test'); END;
            CREATE TRIGGER {trigger}InRows BEFORE INSERT ON Samples
                WHEN NEW.ChannelName <> '{SampleChunkStore.MarkerChannel}'
                    AND (SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = NEW.LoggingSessionID) >= {after}
                BEGIN SELECT RAISE(ABORT, 'refused by the test'); END;
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>Whether each recording with samples has the compact format (<c>true</c>) or rows (<c>false</c>).</summary>
    internal static bool[] AreCompact(this LoggingContext context)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open) { context.Database.OpenConnection(); }
        return [.. context.SessionsWithSamples().Select(id => SampleChunkStore.Holds(connection, id))];
    }

    // Each compact recording has a row in Samples too, its marker.
    private static List<int> SessionsWithSamples(this LoggingContext context) =>
        context.Samples.Select(sample => sample.LoggingSessionID).Distinct().OrderBy(id => id).ToList();

    /// <summary>The samples of one recording, by time as in <c>Samples</c>, or none when it has none.</summary>
    internal static List<DataSample> SamplesOf(this LoggingContext context, int sessionId)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open) { context.Database.OpenConnection(); }

        using var session = ChunkedSession.TryOpen(connection, sessionId);
        if (session is null)
        {
            return context.Samples.AsNoTracking().Where(sample => sample.LoggingSessionID == sessionId).ToList();
        }

        var samples = new List<DataSample>();
        var rows = session.ReadRows();
        while (rows.Read())
        {
            var label = session.Channels[rows.Channel].Label;
            samples.Add(new DataSample
            {
                LoggingSessionID = sessionId,
                Value = rows.Value,
                TimestampTicks = rows.Ticks,
                DeviceName = label.DeviceName,
                DeviceSerialNo = label.DeviceSerialNo,
                ChannelName = label.ChannelName,
                Color = label.Color,
                Type = label.Type,
            });
        }

        return samples;
    }
}
