using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// <see cref="SampleInsert"/> binds its values to SQLite itself. These tests hold it against the insert
/// that Microsoft.Data.Sqlite does for the same samples: the same stored bytes, and the same errors.
/// </summary>
public sealed class SampleInsertTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-sample-insert-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* best effort: a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    public static TheoryData<bool> BothInserts => new(true, false);

    [Fact]
    public void Each_stored_value_is_the_one_that_a_database_command_stores()
    {
        var samples = OddSamples();
        var rows = new List<List<string>>();
        foreach (var plain in new[] { true, false })
        {
            var path = CreateDatabase(plain ? "plain.db" : "new.db");
            // Two transactions, so the labels that a statement remembers also start again.
            foreach (var batch in new[] { samples[..40], samples[40..] })
            {
                using var context = TestDatabase.Contexts(path).CreateDbContext();
                using var transaction = context.Database.BeginTransaction();
                Insert(context, batch, plain);
                transaction.Commit();
            }

            rows.Add(StoredBytes(path));
        }

        Assert.Equal(samples.Count, rows[1].Count);
        Assert.Equal(rows[0], rows[1]);
    }

    [Theory]
    [MemberData(nameof(BothInserts))]
    public void A_sample_that_the_table_refuses_gives_the_same_error_and_leaves_no_row(bool plain)
    {
        var path = CreateDatabase("refused.db");

        var noName = Refused(path, plain, new DataSample { LoggingSessionID = 1, DeviceName = "", ChannelName = null!, DeviceSerialNo = "1", Color = "" });
        Assert.Equal(1299, Assert.IsType<SqliteException>(noName).SqliteExtendedErrorCode);
        Assert.Equal("SQLite Error 19: 'NOT NULL constraint failed: Samples.ChannelName'.", noName.Message);

        var noSession = Refused(path, plain, Sample(0, session: 77));
        Assert.Equal(787, Assert.IsType<SqliteException>(noSession).SqliteExtendedErrorCode);

        Assert.Equal("Cannot store 'NaN' values.",
            Assert.IsType<InvalidOperationException>(Refused(path, plain, Sample(double.NaN))).Message);

        Assert.Empty(StoredBytes(path));
    }

    [Theory]
    [MemberData(nameof(BothInserts))]
    public void A_full_database_gives_the_same_error_and_leaves_no_row(bool plain)
    {
        var path = CreateDatabase("full.db");
        using (var context = TestDatabase.Contexts(path).CreateDbContext())
        {
            context.Database.OpenConnection();
            context.Database.ExecuteSqlRaw("PRAGMA max_page_count = 40");
            using var transaction = context.Database.BeginTransaction();
            var error = Assert.Throws<SqliteException>(
                () => Insert(context, [.. Enumerable.Range(0, 20_000).Select(i => Sample(i))], plain));
            Assert.Equal("SQLite Error 13: 'database or disk is full'.", error.Message);
        }

        Assert.Empty(StoredBytes(path));
    }

    /// <summary>
    /// The transactions of the app take the write lock when they start, so an insert finds a busy database
    /// only in rare cases. It must then wait as a command does. Here a deferred transaction makes that case.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task An_insert_waits_for_a_busy_database_until_the_timeout(bool plain, bool isFreed)
    {
        var path = CreateDatabase("busy.db");
        using var other = new SqliteConnection(TestDatabase.ConnectionString(path));
        other.Open();
        var writes = other.BeginTransaction();

        using var context = TestDatabase.Contexts(path).CreateDbContext();
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        connection.DefaultTimeout = isFreed ? 60 : 1;
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        context.Database.UseTransaction(transaction);

        var insert = Task.Run(() => Insert(context, [Sample(1)], plain));
        if (isFreed)
        {
            await Task.Delay(400);
            Assert.False(insert.IsCompleted);
            writes.Dispose();
            await insert.WaitAsync(TimeSpan.FromSeconds(30));
            transaction.Commit();
            Assert.Single(StoredBytes(path));
        }
        else
        {
            var error = await Assert.ThrowsAsync<SqliteException>(() => insert.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal("SQLite Error 5: 'database is locked'.", error.Message);
            writes.Dispose();
        }
    }

    [Fact]
    public void Without_a_transaction_nothing_is_inserted()
    {
        var path = CreateDatabase("no-transaction.db");
        using (var context = TestDatabase.Contexts(path).CreateDbContext())
        {
            context.Database.OpenConnection();
            Assert.Throws<InvalidOperationException>(() => context.InsertSamples([Sample(1)]));
        }

        Assert.Empty(StoredBytes(path));
    }

    /// <summary>Values and labels that a wrong bind would change, and each label with a change and without one.</summary>
    private static List<DataSample> OddSamples()
    {
        double[] values =
        [
            0, -0.0, 1, 1.5, 0.1, 1.0 / 3, -2.25, double.Epsilon, -double.Epsilon, 2.2250738585072014E-308, double.MaxValue,
            double.MinValue, double.PositiveInfinity, double.NegativeInfinity, 9007199254740993, 9.2233720368547758E+18, 1e300
        ];
        long[] ticks = [0, 1, -1, long.MaxValue, long.MinValue, DateTime.MaxValue.Ticks, 639000000000000000];
        string[] labels =
        [
            "", " ", "AI0", "AI1", "ai1", "AI 1", "O'Brien \"x\"", "a\0b", "Größe µV", "e\u0301", "\u00e9", "温度", "🌡️", "\ud800", "a\r\n\tb",
            "'; DROP TABLE Samples; --", new string('n', 5000), "#FFD32F2F", "/dev/cu.usbmodem101"
        ];
        var random = new Random(7);
        ChannelType[] types = [.. Enum.GetValues<ChannelType>(), (ChannelType)(-5)];
        var samples = new List<DataSample>();
        for (var i = 0; i < 400; i++)
        {
            // In a run of four samples, only one label changes.
            string Label(int column) => labels[(i / 4 * (column + 3) + (i % 4 == column ? 1 : 0)) % labels.Length];
            samples.Add(new DataSample
            {
                LoggingSessionID = 1 + i % 2,
                Value = i < values.Length ? values[i] : BitConverter.Int64BitsToDouble(random.NextInt64()),
                TimestampTicks = i < 60 ? ticks[i % ticks.Length] : random.NextInt64(long.MinValue, long.MaxValue),
                Type = types[i % types.Length],
                DeviceName = Label(0),
                ChannelName = Label(1),
                DeviceSerialNo = Label(2),
                Color = Label(3)
            });
            if (double.IsNaN(samples[^1].Value)) { samples[^1].Value = i; }
        }

        return samples;
    }

    private static DataSample Sample(double value, int session = 1) => new()
    {
        LoggingSessionID = session, Value = value, TimestampTicks = 1, Type = ChannelType.Analog,
        DeviceName = "", ChannelName = "AI0", DeviceSerialNo = "1", Color = "#FF000000"
    };

    private static void Insert(LoggingContext context, List<DataSample> samples, bool plain)
    {
        if (!plain)
        {
            context.InsertSamples(samples);
            return;
        }

        var connection = (SqliteConnection)context.Database.GetDbConnection();
        using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)context.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = "INSERT INTO Samples (LoggingSessionID, Value, TimestampTicks, Type, DeviceName, ChannelName, DeviceSerialNo, Color) " +
            "VALUES (@session, @value, @ticks, @type, @device, @channel, @serial, @color)";
        foreach (var sample in samples)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("@session", sample.LoggingSessionID);
            command.Parameters.AddWithValue("@value", sample.Value);
            command.Parameters.AddWithValue("@ticks", sample.TimestampTicks);
            command.Parameters.AddWithValue("@type", sample.Type);
            command.Parameters.AddWithValue("@device", sample.DeviceName);
            command.Parameters.AddWithValue("@channel", (object?)sample.ChannelName ?? DBNull.Value);
            command.Parameters.AddWithValue("@serial", sample.DeviceSerialNo);
            command.Parameters.AddWithValue("@color", sample.Color);
            command.ExecuteNonQuery();
        }
    }

    private static Exception Refused(string path, bool plain, DataSample sample)
    {
        using var context = TestDatabase.Contexts(path).CreateDbContext();
        using var transaction = context.Database.BeginTransaction();
        return Record.Exception(() => Insert(context, [Sample(1), sample, Sample(2)], plain));
    }

    private string CreateDatabase(string name)
    {
        var path = Path.Combine(_directory, name);
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);
        DatabaseMigrator.EnableWriteAheadLog(path);
        using var context = contexts.CreateDbContext();
        context.Sessions.AddRange(new LoggingSession(1, "One"), new LoggingSession(2, "Two"));
        context.SaveChanges();
        return path;
    }

    /// <summary>Each row with its ID: the type and the bytes of each column. A float shows as its bits.</summary>
    private static List<string> StoredBytes(string path)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(path));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ID, LoggingSessionID, typeof(LoggingSessionID), Value, typeof(Value), TimestampTicks, typeof(TimestampTicks), " +
            "Type, typeof(Type), hex(CAST(DeviceName AS BLOB)), typeof(DeviceName), hex(CAST(ChannelName AS BLOB)), typeof(ChannelName), " +
            "hex(CAST(DeviceSerialNo AS BLOB)), typeof(DeviceSerialNo), hex(CAST(Color AS BLOB)), typeof(Color) FROM Samples ORDER BY ID";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(column =>
                column == 3 ? BitConverter.DoubleToInt64Bits(reader.GetDouble(column)).ToString("X16") : reader.GetValue(column).ToString())));
        }

        return rows;
    }
}
