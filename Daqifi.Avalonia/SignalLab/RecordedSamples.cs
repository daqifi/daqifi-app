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
    /// <summary>What makes the recording different from all others, or null when it has nothing.</summary>
    Guid? Id { get; }

    /// <summary>
    /// Reads at most <paramref name="most"/> samples from <paramref name="fromTicks"/> to <paramref name="toTicks"/>.
    /// Not on the UI thread. Null when the recording is not there any more.
    /// </summary>
    RecordedSamples? Read(SignalKey signal, long fromTicks, long toTicks, int most, CancellationToken cancellationToken);

    /// <summary>
    /// Reads all the samples of the part, in blocks, so a recording of hours needs no more memory than one of
    /// minutes. A block has at least one sample. Not on the UI thread. False when the recording is not there any more.
    /// </summary>
    bool ReadAll(SignalKey signal, long fromTicks, long toTicks, Action<RecordedSamples> take, CancellationToken cancellationToken);
}

/// <summary>A recording in the database of the app.</summary>
public sealed class DatabaseRecording(LoggingSession session, IDbContextFactory<LoggingContext> contexts) : IRecording
{
    internal const int BlockSize = 1 << 16;

    public Guid? Id => session.RecordingId;

    /// <inheritdoc />
    public RecordedSamples? Read(SignalKey signal, long fromTicks, long toTicks, int most, CancellationToken cancellationToken)
    {
        var values = new List<double>();
        var ticks = new List<long>();
        // One more than the caller wants tells whether there are more.
        if (!ReadEach(signal, fromTicks, toTicks, most + 1L, Take, cancellationToken)) { return null; }
        var isCut = values.Count > most;
        if (isCut)
        {
            values.RemoveAt(most);
            ticks.RemoveAt(most);
        }

        return new RecordedSamples([.. values], [.. ticks], isCut);

        void Take(long at, double value)
        {
            ticks.Add(at);
            values.Add(value);
        }
    }

    /// <inheritdoc />
    public bool ReadAll(SignalKey signal, long fromTicks, long toTicks, Action<RecordedSamples> take, CancellationToken cancellationToken)
    {
        var values = new double[BlockSize];
        var ticks = new long[BlockSize];
        var count = 0;
        if (!ReadEach(signal, fromTicks, toTicks, long.MaxValue, Add, cancellationToken)) { return false; }
        if (count > 0) { take(new RecordedSamples(values[..count], ticks[..count], IsCut: false)); }
        return true;

        void Add(long at, double value)
        {
            (ticks[count], values[count]) = (at, value);
            if (++count < BlockSize) { return; }
            take(new RecordedSamples([.. values], [.. ticks], IsCut: true));
            count = 0;
        }
    }

    /// <summary>Gives at most <paramref name="most"/> samples of the part to <paramref name="add"/>. False when the recording is not there.</summary>
    private bool ReadEach(SignalKey signal, long fromTicks, long toTicks, long most, Action<long, double> add, CancellationToken cancellationToken)
    {
        if (ReadRows(signal, fromTicks, toTicks, most, add, cancellationToken) is not { } hasRows) { return false; }
        if (!hasRows) { ReadAsExport(signal, fromTicks, toTicks, most, add, cancellationToken); }
        return true;
    }

    /// <summary>
    /// Reads the rows of the range. False when the recording has no rows at all: it has another format. Null
    /// when the recording is not there: a delete removes its samples later than the recording, and the next
    /// recording can get the same number.
    /// </summary>
    private bool? ReadRows(
        SignalKey signal, long fromTicks, long toTicks, long most, Action<long, double> add, CancellationToken cancellationToken)
    {
        using var context = contexts.CreateDbContext();
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();
        using var snapshot = SessionDataRepository.TryBeginSessionSnapshot(connection, session.ID, session.RecordingId);
        if (snapshot is null) { return null; }
        using var command = connection.CreateCommand();
        // The index is on the session and the time, so this reads only the rows of the range. A reading that is
        // not a number is a gap: there is no value to count, also not for the limit.
        command.CommandText =
            "SELECT TimestampTicks, Value FROM Samples WHERE LoggingSessionID = $session AND TimestampTicks BETWEEN $from AND $to " +
            "AND ChannelName = $name AND DeviceSerialNo = $device AND Value BETWEEN -$largest AND $largest ORDER BY TimestampTicks LIMIT $most";
        Add(command, "$session", session.ID);
        Add(command, "$from", fromTicks);
        Add(command, "$to", toTicks);
        Add(command, "$name", signal.Name);
        Add(command, "$device", signal.DeviceSerial);
        Add(command, "$largest", double.MaxValue);
        Add(command, "$most", most);
        // A search for a signal with few rows gives nothing for a long time.
        // DbCommand.Cancel() does nothing in this provider.
        using var cancel = cancellationToken.Register(
            static state => { if (((SqliteConnection)state!).Handle is { } database) { raw.sqlite3_interrupt(database); } }, connection);
        var hasSamples = false;
        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                hasSamples = true;
                add(reader.GetInt64(0), reader.GetDouble(1));
            }
        }
        catch (DbException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (hasSamples) { return true; }
        using var any = connection.CreateCommand();
        any.CommandText = "SELECT EXISTS (SELECT 1 FROM Samples WHERE LoggingSessionID = $session)";
        Add(any, "$session", session.ID);
        return Convert.ToInt64(any.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>Reads as the export does. That knows each format of a recording, but it starts at the first sample.</summary>
    internal void ReadAsExport(
        SignalKey signal, long fromTicks, long toTicks, long most, Action<long, double> add, CancellationToken cancellationToken)
    {
        var column = $":{signal.DeviceSerial}:{signal.Name}";
        foreach (var row in new LoggingSessionSampleSource(session, contexts).StreamSamplesAsync(cancellationToken).ToBlockingEnumerable(cancellationToken))
        {
            if (row.TimestampTicks > toTicks || most == 0) { return; }
            if (row.TimestampTicks < fromTicks || !double.IsFinite(row.Value) || !row.ChannelKey.EndsWith(column, StringComparison.Ordinal)) { continue; }
            add(row.TimestampTicks, row.Value);
            most--;
        }
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
