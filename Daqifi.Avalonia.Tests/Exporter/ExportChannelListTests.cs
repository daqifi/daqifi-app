using System.Collections.Concurrent;
using System.Data.Common;
using Daqifi.Core.Export;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// Pins how the export gets a session's channels (#1248). A session that lists its channels
/// (<see cref="SessionDeviceMetadata.Channels"/>) gets them from its first rows, not from a scan of
/// every row, which took 13.6 s for 60 M rows before the first row of the file. Every other session
/// is scanned, and the scan stops when the user cancels.
///
/// <para>
/// The oracle for the channels is the in-memory path of <see cref="LoggingSessionSampleSource"/>,
/// which groups every row of the session: the same answer the scan gives. A log of the EF commands
/// shows which way the database path went, because the scan is the only one with DISTINCT.
/// </para>
/// </summary>
public sealed class ExportChannelListTests : IDisposable
{
    private const int SessionId = 3;
    private const string SerialA = "SN-A";
    private const string SerialB = "SN-B";
    private static readonly long Start = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc).Ticks;

    private readonly string _root;
    private readonly string _databasePath;
    private readonly CommandLog _log = new();
    private readonly IDbContextFactory<LoggingContext> _contexts;

    public ExportChannelListTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "daqifi-export-channels-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _databasePath = Path.Combine(_root, "DAQiFiDatabase.db");
        _contexts = new LoggedContextFactory(TestDatabase.Options(_databasePath), _log);
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
        context.Sessions.Add(new LoggingSession { ID = SessionId, Name = "Session", SessionStart = DateTime.UtcNow });
        context.SaveChanges();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort — a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    /// <summary>
    /// Sessions whose lists the export trusts: no scan, and the same channels in the same order as
    /// a scan gives. Device A's rows store no device name (a recording since #994), device B's rows
    /// store theirs (an older build), and device B starts two timestamps late.
    /// </summary>
    [Theory]
    [InlineData("two listed devices")]
    [InlineData("a channel the list does not name, among the first rows")]
    public void A_session_that_lists_its_channels_gets_them_without_a_scan(string scenario)
    {
        var (rows, metadata) = Seed(scenario);

        var channels = new LoggingSessionSampleSource(new LoggingSession { ID = SessionId }, _contexts)
            .LoadChannels(CancellationToken.None, fromChannelLists: true);

        Assert.Equal(Describe(Oracle(rows, metadata)), Describe(channels));
        Assert.DoesNotContain(_log.Texts, IsScan);
    }

    /// <summary>
    /// A channel that the list does not name and that first has a row after every listed channel:
    /// the first rows cannot show it, so the columns from the lists leave it out. The export finds
    /// its row while it writes, and exports again with the channels of every row, so the file has
    /// the channel's column and its values. #1003 is one way a list loses a name.
    /// </summary>
    [Fact]
    public void A_channel_the_list_does_not_name_still_gets_its_column()
    {
        Seed("a channel the list does not name, after the first rows");
        var source = new LoggingSessionSampleSource(new LoggingSession { ID = SessionId }, _contexts);
        Assert.DoesNotContain(source.LoadChannels(CancellationToken.None, fromChannelLists: true), c => c.ChannelName == "Late");
        Assert.DoesNotContain(_log.Texts, IsScan);

        var path = Path.Combine(_root, "out.csv");
        Assert.True(new OptimizedLoggingSessionExporter(_contexts).ExportLoggingSession(
            new LoggingSession { ID = SessionId }, path, false, new Progress<int>(), CancellationToken.None, 0, 1));

        var lines = File.ReadAllLines(path);
        var delimiter = lines[0]["Time".Length];
        var header = lines[0].Split(delimiter).ToList();
        var late = header.FindIndex(h => h.EndsWith("· Late", StringComparison.Ordinal));
        Assert.True(late > 0, $"no column for the unlisted channel: {lines[0]}");
        Assert.Equal(["4"], lines.Skip(1).Select(l => l.Split(delimiter)[late]).Where(v => v.Length > 0));
        Assert.Contains(_log.Texts, IsScan);
        Assert.Empty(Directory.GetFiles(_root, "daqifi-exporting-*"));
    }

    /// <summary>
    /// Sessions whose lists the export cannot use: it scans, and gets what the scan always got.
    /// </summary>
    [Theory]
    [InlineData("no metadata")]
    [InlineData("a device with no list")]
    [InlineData("a list of the first builds")]
    [InlineData("a device with a blank serial")]
    [InlineData("a listed channel with no rows")]
    [InlineData("rows under a name the list does not have")]
    public void A_session_whose_lists_cannot_be_used_is_scanned(string scenario)
    {
        var (rows, metadata) = Seed(scenario);

        var channels = new LoggingSessionSampleSource(new LoggingSession { ID = SessionId }, _contexts)
            .LoadChannels(CancellationToken.None, fromChannelLists: true);

        Assert.Equal(Describe(Oracle(rows, metadata)), Describe(channels));
        Assert.Contains(_log.Texts, IsScan);
    }

    /// <summary>
    /// Cancel stops a query that reads every row while SQLite runs it: the channel scan, and the
    /// row count for the progress bar. Microsoft.Data.Sqlite does not stop a running query for a
    /// token, so before #1248 the scan ran to its end: 12-15 s on 60 M rows. The query itself
    /// cancels the token at one of its rows, so the cancel always comes while it runs (#1300).
    /// </summary>
    [Theory]
    [InlineData("channels")]
    [InlineData("count")]
    public async Task Cancel_stops_the_query_while_it_runs(string query)
    {
        using var cts = new CancellationTokenSource();
        var read = SeedRowsThatReport(row => { if (row == 1000) { cts.Cancel(); } });

        await AssertTheQueryStops(query, cts.Token);

        Assert.InRange(read(), 1000, ManyRows / 2);
    }

    /// <summary>
    /// A Cancel after the last check of the token and before SQLite runs the query stops the query
    /// too. <c>sqlite3_interrupt</c> does nothing on an idle connection, so the cancel was lost and
    /// the scan ran to its end (#1300).
    /// </summary>
    [Fact]
    public async Task Cancel_just_before_the_scan_runs_stops_it()
    {
        using var cts = new CancellationTokenSource();
        var read = SeedRowsThatReport(_ => { });
        _log.OnReader = text => { if (IsScan(text)) { cts.Cancel(); } };

        await AssertTheQueryStops("channels", cts.Token);

        Assert.InRange(read(), 0, ManyRows / 2);
    }

    /// <summary>
    /// The app pools its connections, so the next query of the app can get the connection of a
    /// cancelled export. The old cancel must not stop that query (#1300).
    /// </summary>
    [Fact]
    public async Task A_cancelled_export_does_not_stop_the_next_query_of_its_connection()
    {
        using var cts = new CancellationTokenSource();
        SeedRowsThatReport(row => { if (row == 1000) { cts.Cancel(); } });
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(_databasePath));
        connection.Open();
        _log.OnOpened!(connection);

        // The export's context leaves this connection open, as the pool does.
        await AssertTheQueryStops(
            "channels", cts.Token, new LoggedContextFactory(TestDatabase.Options(connection), _log));

        using var next = connection.CreateCommand();
        next.CommandText = "SELECT COUNT(*) FROM Samples";
        Assert.Equal((long)ManyRows, next.ExecuteScalar());
    }

    /// <summary>
    /// The SQLite "interrupted" error inside the exception shows that the query stopped, and not a
    /// check after it.
    /// </summary>
    private async Task AssertTheQueryStops(
        string query, CancellationToken cancellationToken, IDbContextFactory<LoggingContext>? contexts = null)
    {
        var source = new LoggingSessionSampleSource(new LoggingSession { ID = SessionId }, contexts ?? _contexts);
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            if (query == "count") { await source.GetSampleCountAsync(cancellationToken); }
            else { source.LoadChannels(cancellationToken, fromChannelLists: true); }
        });

        Assert.Equal(cancellationToken, ex.CancellationToken);
        Assert.Equal(9 /* SQLITE_INTERRUPT */, Assert.IsType<SqliteException>(ex.InnerException).SqliteErrorCode);
    }

    /// <summary>Far more rows than SQLite reads between two looks at the token.</summary>
    private const int ManyRows = 20_000;

    /// <summary>
    /// Writes <see cref="ManyRows"/> rows with no metadata, so the export scans, and puts a view in
    /// front of them that calls <paramref name="onRow"/> with the number of each row a query reads.
    /// </summary>
    /// <returns>Gives the number of rows read so far.</returns>
    private Func<int> SeedRowsThatReport(Action<int> onRow)
    {
        using (var connection = new SqliteConnection(TestDatabase.ConnectionString(_databasePath)))
        {
            connection.Open();
            using var insert = connection.CreateCommand();
            insert.CommandText =
                $"WITH RECURSIVE t(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM t WHERE i < {ManyRows - 1}) " +
                "INSERT INTO Samples (LoggingSessionID, Value, TimestampTicks, DeviceName, ChannelName, DeviceSerialNo, Color, Type) " +
                $"SELECT {SessionId}, i, {Start} + i, '', 'AI' || (i % 16), '{SerialA}', '#FF1E88E5', 0 FROM t; " +
                "ALTER TABLE Samples RENAME TO SampleRows; " +
                "CREATE VIEW Samples AS SELECT * FROM SampleRows WHERE row_read(ID);";
            insert.ExecuteNonQuery();
        }

        var rows = 0;
        _log.OnOpened = connection => connection.CreateFunction("row_read", (long _) =>
        {
            onRow(++rows);
            return true;
        });
        return () => rows;
    }

    /// <summary>
    /// A Cancel that comes before the scan starts (here, while the metadata is read) must not start
    /// it (review of PR #1261).
    /// </summary>
    [Fact]
    public void Cancel_before_the_scan_starts_does_not_start_it()
    {
        Seed("no metadata");
        using var cts = new CancellationTokenSource();
        _log.OnReader = text =>
        {
            if (text.Contains("SessionDeviceMetadata", StringComparison.Ordinal)) { cts.Cancel(); }
        };

        Assert.ThrowsAny<OperationCanceledException>(() =>
            new LoggingSessionSampleSource(new LoggingSession { ID = SessionId }, _contexts)
                .LoadChannels(cts.Token, fromChannelLists: true));

        Assert.Contains(_log.Texts, text => text.Contains("SessionDeviceMetadata", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Texts, IsScan);
    }

    private static bool IsScan(string commandText) => commandText.Contains("DISTINCT", StringComparison.Ordinal);

    private static List<string> Describe(IEnumerable<ChannelDescriptor> channels) =>
        channels.Select(c => $"{c.DeviceName}|{c.DeviceSerialNumber}|{c.ChannelName}|{c.ChannelType}").ToList();

    /// <summary>The channels the in-memory path gives for the same rows and metadata.</summary>
    private static IReadOnlyList<ChannelDescriptor> Oracle(List<DataSample> rows, List<SessionDeviceMetadata> metadata) =>
        new LoggingSessionSampleSource(new LoggingSession { ID = SessionId, DeviceMetadata = metadata }, rows).Channels;

    /// <summary>Writes the rows and the metadata of <paramref name="scenario"/>, and returns them.</summary>
    private (List<DataSample> Rows, List<SessionDeviceMetadata> Metadata) Seed(string scenario)
    {
        var rows = new List<DataSample>();
        var metadata = new List<SessionDeviceMetadata>();

        void Row(int t, string deviceName, string serial, string channel, ChannelType type = ChannelType.Analog) =>
            rows.Add(new DataSample
            {
                LoggingSessionID = SessionId,
                DeviceName = deviceName,
                DeviceSerialNo = serial,
                ChannelName = channel,
                Color = "#FF0288D1",
                Type = type,
                TimestampTicks = Start + t * TimeSpan.TicksPerMillisecond,
                Value = t,
            });

        void Device(string serial, string name, params RecordedChannel[] channels) =>
            metadata.Add(new SessionDeviceMetadata
            {
                LoggingSessionID = SessionId,
                DeviceSerialNo = serial,
                DeviceName = name,
                SamplingFrequencyHz = 1000,
                Channels = SessionDeviceMetadata.SerializeChannels(channels),
            });

        // Device A: three channels, its rows store no device name. "Light" is the renamed AI10.
        // Device B: one channel, its rows store the device name, and it starts at t = 2.
        var nameOfB = "Rig B";
        var namesOfA = new List<string> { "AI0", "Light", "DIO0" };
        var listedOfA = new List<RecordedChannel>
        {
            new("AI0", "AI0", false), new("Light", "AI10", false), new("DIO0", "DIO0", false),
        };
        var serialOfB = SerialB;
        var withB = true;

        switch (scenario)
        {
            case "two listed devices":
            case "no metadata":
            case "a device with no list":
            case "a list of the first builds":
                break;
            case "a channel the list does not name, among the first rows":
                namesOfA.Add("Extra");
                break;
            case "a channel the list does not name, after the first rows":
                // Device B's first row at t = 2 is the last listed one, so the rows are read to t = 2.
                rows.Add(new DataSample
                {
                    LoggingSessionID = SessionId, DeviceName = string.Empty, DeviceSerialNo = SerialA,
                    ChannelName = "Late", Color = "#FF0288D1", Type = ChannelType.Analog,
                    TimestampTicks = Start + 4 * TimeSpan.TicksPerMillisecond, Value = 4,
                });
                break;
            case "a device with a blank serial":
                serialOfB = string.Empty;
                break;
            case "a listed channel with no rows":
                listedOfA.Add(new RecordedChannel("AI5", "AI5", false));
                break;
            case "rows under a name the list does not have":
                // #1003: the list keeps the name of an earlier run.
                namesOfA[1] = "Probe B";
                listedOfA[1] = new RecordedChannel("Probe A", "AI10", true);
                break;
            default:
                throw new ArgumentException(scenario);
        }

        for (var t = 0; t < 6; t++)
        {
            // Out of column order inside a timestamp, as a recording writes them.
            if (withB && t >= 2) { Row(t, nameOfB, serialOfB, "Temp"); }
            foreach (var name in Enumerable.Reverse(namesOfA))
            {
                if (name == "DIO0" && t % 2 == 1) { continue; }
                Row(t, string.Empty, SerialA, name, name == "DIO0" ? ChannelType.Digital : ChannelType.Analog);
            }
        }

        if (scenario != "no metadata")
        {
            Device(SerialA, "Nyquist A", [.. listedOfA]);
            Device(serialOfB, nameOfB, new RecordedChannel("Temp", "AI1", false));
            if (scenario == "a device with no list") { metadata[1].Channels = null; }
            if (scenario == "a list of the first builds")
            {
                // A bare list, version 1: written before every device had a row (#938).
                metadata[0].Channels = "[" + string.Join(",", listedOfA.Select(c =>
                    $$"""{"Name":"{{c.Name}}","Input":"{{c.Input}}","Scaled":false}""")) + "]";
            }
        }

        using var context = _contexts.CreateDbContext();
        context.Samples.AddRange(rows.Select(r => new DataSample
        {
            LoggingSessionID = r.LoggingSessionID, DeviceName = r.DeviceName, DeviceSerialNo = r.DeviceSerialNo,
            ChannelName = r.ChannelName, Color = r.Color, Type = r.Type, TimestampTicks = r.TimestampTicks, Value = r.Value,
        }));
        context.SessionDeviceMetadata.AddRange(metadata.Select(m => new SessionDeviceMetadata
        {
            LoggingSessionID = m.LoggingSessionID, DeviceSerialNo = m.DeviceSerialNo, DeviceName = m.DeviceName,
            SamplingFrequencyHz = m.SamplingFrequencyHz, Channels = m.Channels,
        }));
        context.SaveChanges();
        _log.Texts.Clear();
        return (rows, metadata);
    }

    /// <summary>Records the text of every query EF runs, and can act when one starts.</summary>
    private sealed class CommandLog : DbCommandInterceptor, IDbConnectionInterceptor
    {
        public ConcurrentQueue<string> Texts { get; } = new();

        public Action<string>? OnReader { get; set; }

        /// <summary>Runs for each connection a context opens.</summary>
        public Action<SqliteConnection>? OnOpened { get; set; }

        public void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
            OnOpened?.Invoke((SqliteConnection)connection);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Texts.Enqueue(command.CommandText);
            OnReader?.Invoke(command.CommandText);
            return result;
        }
    }

    private sealed class LoggedContextFactory(DbContextOptions<LoggingContext> options, CommandLog log) : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext() => new(
            new DbContextOptionsBuilder<LoggingContext>(options)
                .AddInterceptors(log)
                .Options);
    }
}
