using Daqifi.Desktop.Channel;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SQLitePCL;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Inserts samples with one prepared statement whose parameters are bound by position. A live recording
/// of 16 channels at 1 kHz is 16,000 rows each second. A <see cref="SqliteCommand"/> looks up each
/// parameter by its name again for each row, and that was more work than the insert itself.
/// </summary>
internal static class SampleInsert
{
    // ID is not in the list: the database gives it, and no caller sets one.
    private const string SQL =
        "INSERT INTO \"Samples\" (\"LoggingSessionID\", \"Value\", \"TimestampTicks\", \"Type\", " +
        "\"DeviceName\", \"ChannelName\", \"DeviceSerialNo\", \"Color\") VALUES (?, ?, ?, ?, ?, ?, ?, ?)";

    /// <summary>
    /// Inserts <paramref name="samples"/> in their order, in the transaction that the caller started and
    /// commits. After an exception, the caller must roll back: a part of the samples can be in the
    /// transaction. A null label or a value of NaN is refused, as by every other insert of the app.
    /// </summary>
    internal static void InsertSamples(this LoggingContext context, List<DataSample> samples)
    {
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Start a transaction first. Without one, each sample is a commit.");
        }

        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var database = connection.Handle!;
        Check(raw.sqlite3_prepare_v2(database, SQL, out var statement));
        using (statement)
        {
            // SQLite keeps a bound value for the next row. Most labels are the same in each row.
            var labels = new string?[4];
            foreach (var sample in samples)
            {
                if (double.IsNaN(sample.Value))
                {
                    throw new InvalidOperationException("Cannot store 'NaN' values.");
                }

                Check(raw.sqlite3_bind_int64(statement, 1, sample.LoggingSessionID));
                Check(raw.sqlite3_bind_double(statement, 2, sample.Value));
                Check(raw.sqlite3_bind_int64(statement, 3, sample.TimestampTicks));
                Check(raw.sqlite3_bind_int64(statement, 4, (int)sample.Type));
                BindLabel(0, sample.DeviceName);
                BindLabel(1, sample.ChannelName);
                BindLabel(2, sample.DeviceSerialNo);
                BindLabel(3, sample.Color);
                Step();
            }

            void BindLabel(int label, string? value)
            {
                if (value is not null && value == labels[label]) { return; }

                // The first row of a statement has null in each parameter that is not bound.
                Check(value is null
                    ? raw.sqlite3_bind_null(statement, 5 + label)
                    : raw.sqlite3_bind_text(statement, 5 + label, value));
                labels[label] = value;
            }

            // A busy database is tried again for the time that a SqliteCommand tries it.
            void Step()
            {
                var start = Environment.TickCount64;
                int result;
                while ((result = raw.sqlite3_step(statement)) is raw.SQLITE_BUSY or raw.SQLITE_LOCKED or raw.SQLITE_LOCKED_SHAREDCACHE
                    && (connection.DefaultTimeout == 0 || Environment.TickCount64 - start < connection.DefaultTimeout * 1000L))
                {
                    raw.sqlite3_reset(statement);
                    Thread.Sleep(150);
                }

                // Before the reset, which can replace the text of the error.
                Check(result);
                raw.sqlite3_reset(statement);
            }
        }

        void Check(int result) => SqliteException.ThrowExceptionForRC(result, database);
    }
}
