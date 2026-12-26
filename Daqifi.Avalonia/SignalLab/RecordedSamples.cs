using System.Data.Common;
using System.Globalization;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SQLitePCL;

namespace Daqifi.SignalLab;

/// <summary>The samples of one signal in a part of a recording, in the order of their time.</summary>
/// <param name="IsCut">There are more, after these.</param>
public sealed record RecordedSamples(double[] Values, long[] Ticks, bool IsCut);

/// <summary>A recording that the lab can read.</summary>
public interface IRecording
{
    /// <summary>
    /// Reads at most <paramref name="most"/> samples from <paramref name="fromTicks"/> to <paramref name="toTicks"/>.
    /// Not on the UI thread. Null when the recording is not there any more.
    /// </summary>
    RecordedSamples? Read(SignalKey signal, long fromTicks, long toTicks, int most, CancellationToken cancellationToken);
}

/// <summary>A recording in the database of the app.</summary>
public sealed class DatabaseRecording(LoggingSession session, IDbContextFactory<LoggingContext> contexts) : IRecording
{
    /// <inheritdoc />
    public RecordedSamples? Read(SignalKey signal, long fromTicks, long toTicks, int most, CancellationToken cancellationToken)
    {
        var values = new List<double>();
        var ticks = new List<long>();
        if (ReadRows(signal, fromTicks, toTicks, most, values, ticks, cancellationToken) is not { } hasRows) { return null; }
        if (!hasRows)
        {
            ReadAsExport(signal, fromTicks, toTicks, most, values, ticks, cancellationToken);
        }

        var isCut = values.Count > most;
        if (isCut)
        {
            values.RemoveAt(most);
            ticks.RemoveAt(most);
        }

        return new RecordedSamples([.. values], [.. ticks], isCut);
    }

    /// <summary>
    /// Reads the rows of the range. False when the recording has no rows at all: it has another format. Null
    /// when the recording is not there: a delete removes its samples later than the recording, and the next
    /// recording can get the same number.
    /// </summary>
    private bool? ReadRows(
        SignalKey signal, long fromTicks, long toTicks, int most, List<double> values, List<long> ticks, CancellationToken cancellationToken)
    {
        using var context = contexts.CreateDbContext();
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();
        using var snapshot = SessionDataRepository.TryBeginSessionSnapshot(connection, session.ID, session.RecordingId);
        if (snapshot is null) { return null; }
        using var command = connection.CreateCommand();
        // The index is on the session and the time, so this reads only the rows of the range.
        command.CommandText =
            "SELECT TimestampTicks, Value FROM Samples WHERE LoggingSessionID = $session AND TimestampTicks BETWEEN $from AND $to " +
            "AND ChannelName = $name AND DeviceSerialNo = $device ORDER BY TimestampTicks LIMIT $most";
        Add(command, "$session", session.ID);
        Add(command, "$from", fromTicks);
        Add(command, "$to", toTicks);
        Add(command, "$name", signal.Name);
        Add(command, "$device", signal.DeviceSerial);
        Add(command, "$most", most + 1);
        // A search for a signal with few rows gives nothing for a long time.
        // DbCommand.Cancel() does nothing in this provider.
        using var cancel = cancellationToken.Register(
            static state => { if (((SqliteConnection)state!).Handle is { } database) { raw.sqlite3_interrupt(database); } }, connection);
        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                Take(reader.GetInt64(0), reader.GetDouble(1), values, ticks);
            }
        }
        catch (DbException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (ticks.Count > 0) { return true; }
        using var any = connection.CreateCommand();
        any.CommandText = "SELECT EXISTS (SELECT 1 FROM Samples WHERE LoggingSessionID = $session)";
        Add(any, "$session", session.ID);
        return Convert.ToInt64(any.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>Reads as the export does. That knows each format of a recording, but it starts at the first sample.</summary>
    internal void ReadAsExport(
        SignalKey signal, long fromTicks, long toTicks, int most, List<double> values, List<long> ticks, CancellationToken cancellationToken)
    {
        var column = $":{signal.DeviceSerial}:{signal.Name}";
        foreach (var row in new LoggingSessionSampleSource(session, contexts).StreamSamplesAsync(cancellationToken).ToBlockingEnumerable(cancellationToken))
        {
            if (row.TimestampTicks > toTicks || values.Count > most) { return; }
            if (row.TimestampTicks >= fromTicks && row.ChannelKey.EndsWith(column, StringComparison.Ordinal)) { Take(row.TimestampTicks, row.Value, values, ticks); }
        }
    }

    /// <summary>A reading that is not a number is a gap: there is no value to count.</summary>
    private static void Take(long at, double value, List<double> values, List<long> ticks)
    {
        if (!double.IsFinite(value)) { return; }
        ticks.Add(at);
        values.Add(value);
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
