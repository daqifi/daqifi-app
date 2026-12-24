using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Daqifi.Core.Export;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace RecordingBench;

/// <summary>One candidate of docs/recording-engine/DESIGN.md. One writer at a time.</summary>
internal abstract class Store(string folder) : IDisposable
{
    protected const string Device = "/dev/cu.usbmodem1101", Serial = "9090539562006014104";

    protected string Folder { get; } = folder;

    public static Store Create(string id, string folder)
    {
        Directory.CreateDirectory(folder);
        return id switch
        {
            "B1" => new RowStore(folder, clustered: false),
            "B2" => new RowStore(folder, clustered: true),
            "C" => new SqliteChunkStore(folder, filePerSession: false),
            "D" => new FileChunkStore(folder),
            "E" => new SqliteChunkStore(folder, filePerSession: true),
            _ => throw new ArgumentException($"No candidate {id}."),
        };
    }

    public abstract void Begin(int session);

    /// <summary>Whole frames, durable when this returns.</summary>
    public abstract void Commit(ReadOnlySpan<long> ticks, ReadOnlySpan<double> values);

    public abstract void End();

    /// <summary>The user's wait of a delete.</summary>
    public abstract void Delete(int session);

    /// <summary>What a delete does after the user can go on.</summary>
    public virtual void GiveSpaceBack() { }

    /// <summary>Every row, in time order. The span is good until the next call of the action.</summary>
    public abstract void ReadFrames(int session, Action<ReadOnlySpan<long>, ReadOnlySpan<double>> frames);

    /// <summary>Points for a first plot: a few thousand for each channel.</summary>
    /// <summary>The points of the first picture, for each channel.</summary>
    public abstract List<(long Ticks, double Value)>[] FirstPicture(int session);

    /// <summary>Whether the first picture has the lowest and the highest sample of each channel.</summary>
    public virtual bool FirstPictureHasPeaks => false;

    protected static List<(long Ticks, double Value)>[] NewPicture()
    {
        var points = new List<(long, double)>[Generator.Channels];
        for (var c = 0; c < points.Length; c++) { points[c] = []; }
        return points;
    }

    /// <summary>The lowest and highest of each part, from every sample.</summary>
    public abstract Bucket[][] Envelope(int session, int parts);

    public abstract ISampleSource Source(int session);

    public long DiskBytes() => new DirectoryInfo(Folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

    public abstract void Dispose();

    internal static readonly IReadOnlyList<ChannelDescriptor> Descriptors =
        [.. Enumerable.Range(0, Generator.Channels).Select(c => new ChannelDescriptor("", Serial, $"AI{c}", ChannelType.Analog))];

    protected static void Check(int result, sqlite3 database)
    {
        if (result is not (raw.SQLITE_OK or raw.SQLITE_ROW or raw.SQLITE_DONE)) { SqliteException.ThrowExceptionForRC(result, database); }
    }

    protected static object? Run(SqliteConnection connection, string sql, params (string, object)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) { command.Parameters.AddWithValue(name, value); }
        return command.ExecuteScalar();
    }

    /// <summary>A pragma that gives rows does its work while they are read.</summary>
    protected static void RunToEnd(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read()) { }
    }
}

/// <summary>One channel in one part of a plot. The first of two equal extremes is kept, as the app does.</summary>
internal struct Bucket
{
    public double Min, Max, Sum;
    public long MinTicks, MaxTicks;
    public int Count;

    public void Add(long ticks, double value)
    {
        if (Count++ == 0)
        {
            Min = Max = Sum = value;
            MinTicks = MaxTicks = ticks;
            return;
        }

        Sum += value;
        if (value < Min) { Min = value; MinTicks = ticks; }
        if (value > Max) { Max = value; MaxTicks = ticks; }
    }

    public void Merge(in Bucket later)
    {
        if (later.Count == 0) { return; }
        if (Count == 0) { this = later; return; }
        Count += later.Count;
        Sum += later.Sum;
        if (later.Min < Min) { Min = later.Min; MinTicks = later.MinTicks; }
        if (later.Max > Max) { Max = later.Max; MaxTicks = later.MaxTicks; }
    }
}

/// <summary>B1 and B2: one row for each sample, with a number in place of the four strings.</summary>
internal sealed class RowStore : Store
{
    private readonly bool _clustered;
    private readonly SqliteConnection _connection;
    private sqlite3_stmt? _insert;
    private int _session;

    public RowStore(string folder, bool clustered) : base(folder)
    {
        _clustered = clustered;
        _connection = Open();
        Run(_connection, "PRAGMA auto_vacuum = INCREMENTAL; PRAGMA journal_mode = WAL");
        Run(_connection, "CREATE TABLE IF NOT EXISTS SessionChannels (ID INTEGER PRIMARY KEY, SessionId INTEGER, Place INTEGER, " +
                         "DeviceName TEXT, DeviceSerialNo TEXT, ChannelName TEXT, Color TEXT, Type INTEGER)");
        Run(_connection, clustered
            ? "CREATE TABLE IF NOT EXISTS Rows (SessionId INTEGER, Ticks INTEGER, Channel INTEGER, Seq INTEGER, Value REAL NOT NULL, " +
              "PRIMARY KEY (SessionId, Ticks, Channel, Seq)) WITHOUT ROWID"
            : "CREATE TABLE IF NOT EXISTS Rows (ID INTEGER PRIMARY KEY AUTOINCREMENT, SessionId INTEGER NOT NULL, Channel INTEGER NOT NULL, " +
              "Ticks INTEGER NOT NULL, Value REAL NOT NULL); CREATE INDEX IF NOT EXISTS IX_Rows ON Rows (SessionId, Ticks)");
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={Path.Combine(Folder, "store.db")};Pooling=false");
        connection.Open();
        return connection;
    }

    public override void Begin(int session)
    {
        _session = session;
        for (var c = 0; c < Generator.Channels; c++)
        {
            Run(_connection, "INSERT INTO SessionChannels (SessionId, Place, DeviceName, DeviceSerialNo, ChannelName, Color, Type) " +
                             "VALUES (@s, @p, @d, @n, @c, '#ffd32f2f', 0)",
                ("@s", session), ("@p", c), ("@d", Device), ("@n", Serial), ("@c", $"AI{c}"));
        }

        Check(raw.sqlite3_prepare_v2(_connection.Handle, _clustered
            ? "INSERT INTO Rows (SessionId, Ticks, Channel, Seq, Value) VALUES (?1, ?2, ?3, 0, ?4)"
            : "INSERT INTO Rows (SessionId, Ticks, Channel, Value) VALUES (?1, ?2, ?3, ?4)", out _insert), _connection.Handle!);
    }

    public override void Commit(ReadOnlySpan<long> ticks, ReadOnlySpan<double> values)
    {
        using var transaction = _connection.BeginTransaction();
        raw.sqlite3_bind_int64(_insert, 1, _session);
        for (var f = 0; f < ticks.Length; f++)
        {
            raw.sqlite3_bind_int64(_insert, 2, ticks[f]);
            for (var c = 0; c < Generator.Channels; c++)
            {
                raw.sqlite3_bind_int64(_insert, 3, c);
                raw.sqlite3_bind_double(_insert, 4, values[f * Generator.Channels + c]);
                Check(raw.sqlite3_step(_insert), _connection.Handle!);
                raw.sqlite3_reset(_insert);
            }
        }

        transaction.Commit();
    }

    public override void End()
    {
        _insert?.Dispose();
        _insert = null;
    }

    public override void Delete(int session) => Run(_connection, "DELETE FROM SessionChannels WHERE SessionId = @s", ("@s", session));

    public override void GiveSpaceBack()
    {
        // As DeletedSamplePurge: batches, and with PR 1042 the free pages after each batch.
        while (true)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = _clustered
                ? "DELETE FROM Rows WHERE (SessionId, Ticks, Channel, Seq) IN (SELECT SessionId, Ticks, Channel, Seq FROM Rows WHERE SessionId NOT IN (SELECT SessionId FROM SessionChannels) LIMIT 50000)"
                : "DELETE FROM Rows WHERE ID IN (SELECT ID FROM Rows WHERE SessionId NOT IN (SELECT SessionId FROM SessionChannels) LIMIT 50000)";
            if (command.ExecuteNonQuery() == 0) { break; }
            RunToEnd(_connection, "PRAGMA incremental_vacuum");
        }

        RunToEnd(_connection, "PRAGMA wal_checkpoint(TRUNCATE)");
    }

    private void Rows(int session, Action<long, int, double> row)
    {
        using var connection = Open();
        Check(raw.sqlite3_prepare_v2(connection.Handle, "SELECT Ticks, Channel, Value FROM Rows WHERE SessionId = ?1 ORDER BY Ticks", out var select), connection.Handle!);
        using (select)
        {
            raw.sqlite3_bind_int64(select, 1, session);
            while (raw.sqlite3_step(select) == raw.SQLITE_ROW)
            {
                row(raw.sqlite3_column_int64(select, 0), raw.sqlite3_column_int(select, 1), raw.sqlite3_column_double(select, 2));
            }
        }
    }

    public override void ReadFrames(int session, Action<ReadOnlySpan<long>, ReadOnlySpan<double>> frames)
    {
        var ticks = new long[1];
        var values = new double[Generator.Channels];
        Rows(session, (t, c, v) =>
        {
            ticks[0] = t;
            values[c] = v;
            if (c == Generator.Channels - 1) { frames(ticks, values); }
        });
    }

    private (long First, long Last) Bounds(SqliteConnection connection, int session) => (
        (long)Run(connection, "SELECT MIN(Ticks) FROM Rows WHERE SessionId = @s", ("@s", session))!,
        (long)Run(connection, "SELECT MAX(Ticks) FROM Rows WHERE SessionId = @s", ("@s", session))!);

    public override List<(long Ticks, double Value)>[] FirstPicture(int session)
    {
        using var connection = Open();
        var (first, last) = Bounds(connection, session);
        Check(raw.sqlite3_prepare_v2(connection.Handle, "SELECT Ticks, Channel, Value FROM Rows WHERE SessionId = ?1 AND Ticks >= ?2 ORDER BY Ticks LIMIT 100", out var seek), connection.Handle!);
        var points = NewPicture();
        using (seek)
        {
            for (var i = 0; i <= 3000; i++)
            {
                raw.sqlite3_bind_int64(seek, 1, session);
                raw.sqlite3_bind_int64(seek, 2, first + (last - first) / 3000 * i);
                while (raw.sqlite3_step(seek) == raw.SQLITE_ROW)
                {
                    points[raw.sqlite3_column_int(seek, 1)].Add((raw.sqlite3_column_int64(seek, 0), raw.sqlite3_column_double(seek, 2)));
                }

                raw.sqlite3_reset(seek);
            }
        }

        return points;
    }

    public override Bucket[][] Envelope(int session, int parts)
    {
        long first, step;
        using (var connection = Open())
        {
            (first, var last) = Bounds(connection, session);
            step = (last - first) / parts + 1;
        }

        var result = Enumerable.Range(0, Generator.Channels).Select(_ => new Bucket[parts]).ToArray();
        Rows(session, (t, c, v) => result[c][(t - first) / step].Add(t, v));
        return result;
    }

    public override ISampleSource Source(int session) => new RowSource(this, session);

    public override void Dispose()
    {
        _insert?.Dispose();
        _connection.Dispose();
    }

    private sealed class RowSource(RowStore store, int session) : ISampleSource
    {
        public IReadOnlyList<ChannelDescriptor> Channels => Descriptors;

        public string? ValueUnit => null;

        public async ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            using var connection = store.Open();
            return (long)Run(connection, "SELECT COUNT(*) FROM Rows WHERE SessionId = @s", ("@s", session))!;
        }

        public async IAsyncEnumerable<SampleRow> StreamSamplesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            var keys = Descriptors.Select(d => d.Key).ToArray();
            using var connection = store.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Ticks, Channel, Value FROM Rows WHERE SessionId = @s ORDER BY Ticks";
            command.Parameters.AddWithValue("@s", session);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new SampleRow(reader.GetInt64(0), keys[reader.GetInt32(1)], reader.GetDouble(2));
            }
        }
    }
}

/// <summary>Where a chunk is, and what a list of the chunks can say without its data.</summary>
internal readonly record struct ChunkRef(long Id, int Length, long FirstTicks, long LastTicks, int Rows, byte[] Summary);

/// <summary>C, D and E: the chunks of <see cref="ChunkEncoder"/>, wherever they are kept.</summary>
internal abstract class ChunkStore(string folder) : Store(folder)
{
    internal const int FramesInChunk = 4096;

    /// <summary>The rows since the last full chunk: what the tail on the disk holds.</summary>
    private readonly ChunkEncoder _open = new();
    private readonly ChunkEncoder _tail = new();
    private readonly ChunkDecoder _check = new();

    protected int Session { get; private set; }

    public override void Begin(int session)
    {
        Session = session;
        _open.Clear();
    }

    public override void Commit(ReadOnlySpan<long> ticks, ReadOnlySpan<double> values)
    {
        _tail.Clear();
        for (var f = 0; f < ticks.Length; f++)
        {
            for (var c = 0; c < Generator.Channels; c++)
            {
                _tail.Add(ticks[f], c, values[f * Generator.Channels + c]);
                _open.Add(ticks[f], c, values[f * Generator.Channels + c]);
            }
        }

        if (_open.Frames < FramesInChunk)
        {
            AppendTail(_tail, _tail.EncodeVerified(_check));
            return;
        }

        ReplaceTail(_open, _open.EncodeVerified(_check));
        _open.Clear();
    }

    protected void Seal()
    {
        if (_open.Rows > 0) { ReplaceTail(_open, _open.EncodeVerified(_check)); }
        _open.Clear();
    }

    /// <summary>Adds a small chunk with the rows of one commit.</summary>
    protected abstract void AppendTail(ChunkEncoder rows, byte[] data);

    /// <summary>Removes all small chunks, and adds one with their rows and those of this commit.</summary>
    protected abstract void ReplaceTail(ChunkEncoder rows, byte[] data);

    /// <summary>The chunks in time order.</summary>
    protected abstract List<ChunkRef> List(int session, bool summaries);

    /// <summary>Reads the bytes of chunks. One reader for each thread.</summary>
    protected abstract IChunkReader Reader(int session);

    protected interface IChunkReader : IDisposable
    {
        ReadOnlySpan<byte> Read(in ChunkRef chunk);
    }

    public override void ReadFrames(int session, Action<ReadOnlySpan<long>, ReadOnlySpan<double>> frames)
    {
        using var reader = Reader(session);
        var decoder = new ChunkDecoder();
        var values = new double[FramesInChunk * 2 * Generator.Channels];
        foreach (var chunk in List(session, summaries: false))
        {
            decoder.Decode(reader.Read(chunk));
            if (values.Length < decoder.Rows) { values = new double[decoder.Rows]; }
            for (var c = 0; c < Generator.Channels; c++)
            {
                var column = decoder.Values(c);
                for (var f = 0; f < column.Length; f++) { values[f * Generator.Channels + c] = column[f]; }
            }

            frames(decoder.FrameTicks, values.AsSpan(0, decoder.Rows));
        }
    }

    public override bool FirstPictureHasPeaks => true;

    /// <summary>The first, lowest, highest and last sample of each channel in each chunk. It decodes no chunk.</summary>
    public override List<(long Ticks, double Value)>[] FirstPicture(int session)
    {
        var points = NewPicture();
        foreach (var chunk in List(session, summaries: true))
        {
            for (var at = 0; at < chunk.Summary.Length; at += ChannelSummary.Size)
            {
                // The summary of the prototype has the place of a value and not its time. The step between two frames gives it.
                var summary = ChannelSummary.Read(chunk.Summary.AsSpan(at));
                var step = (chunk.LastTicks - chunk.FirstTicks) / Math.Max(1.0, summary.Count - 1);
                var low = (At(summary.MinAt), summary.Min);
                var high = (At(summary.MaxAt), summary.Max);
                var channel = points[summary.ChannelId];
                channel.Add((chunk.FirstTicks, summary.First));
                channel.Add(summary.MinAt <= summary.MaxAt ? low : high);
                channel.Add(summary.MinAt <= summary.MaxAt ? high : low);
                channel.Add((chunk.LastTicks, summary.Last));

                long At(int frame) => chunk.FirstTicks + (long)(frame * step);
            }
        }

        return points;
    }

    public override Bucket[][] Envelope(int session, int parts)
    {
        var chunks = List(session, summaries: false);
        var first = chunks[0].FirstTicks;
        var step = (chunks[^1].LastTicks - first) / parts + 1;
        var found = new (int From, Bucket[][] Buckets)[chunks.Count];
        Parallel.For(0, chunks.Count, () => (Reader: Reader(session), Decoder: new ChunkDecoder()), (i, _, own) =>
        {
            var decoder = own.Decoder;
            decoder.Decode(own.Reader.Read(chunks[i]));
            var ticks = decoder.FrameTicks;
            var from = (int)((ticks[0] - first) / step);
            var buckets = new Bucket[Generator.Channels][];
            var count = (int)((ticks[^1] - first) / step) - from + 1;
            for (var c = 0; c < buckets.Length; c++)
            {
                var own1 = buckets[c] = new Bucket[count];
                var values = decoder.Values(c);
                var part = 0;
                var end = first + (from + 1) * step;
                for (var f = 0; f < values.Length; f++)
                {
                    while (ticks[f] >= end) { part++; end += step; }
                    own1[part].Add(ticks[f], values[f]);
                }
            }

            found[i] = (from, buckets);
            return own;
        }, own => own.Reader.Dispose());

        var result = Enumerable.Range(0, Generator.Channels).Select(_ => new Bucket[parts]).ToArray();
        foreach (var (from, buckets) in found)
        {
            for (var c = 0; c < buckets.Length; c++)
            {
                for (var p = 0; p < buckets[c].Length; p++) { result[c][from + p].Merge(buckets[c][p]); }
            }
        }

        return result;
    }

    public override ISampleSource Source(int session) => new ChunkSource(this, session);

    private sealed class ChunkSource(ChunkStore store, int session) : ISampleSource
    {
        public IReadOnlyList<ChannelDescriptor> Channels => Descriptors;

        public string? ValueUnit => null;

        public ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default) =>
            new(store.List(session, summaries: false).Sum(c => (long)c.Rows));

        public async IAsyncEnumerable<SampleRow> StreamSamplesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            var keys = Descriptors.Select(d => d.Key).ToArray();
            using var reader = store.Reader(session);
            var decoder = new ChunkDecoder();
            foreach (var chunk in store.List(session, summaries: false))
            {
                decoder.Decode(reader.Read(chunk));
                for (var f = 0; f < decoder.Frames; f++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var ticks = decoder.FrameTicks[f];
                    for (var c = 0; c < keys.Length; c++) { yield return new SampleRow(ticks, keys[c], decoder.Values(c)[f]); }
                }
            }
        }
    }
}

/// <summary>C: chunks in one database. E: a small database for each recording.</summary>
internal sealed class SqliteChunkStore : ChunkStore
{
    private readonly bool _filePerSession;
    private SqliteConnection? _connection;

    public SqliteChunkStore(string folder, bool filePerSession) : base(folder)
    {
        _filePerSession = filePerSession;
        if (!filePerSession) { _connection = Open(PathOf(0)); }
    }

    private string PathOf(int session) => Path.Combine(Folder, _filePerSession ? $"recording-{session}.db" : "store.db");

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Pooling=false");
        connection.Open();
        Run(connection, "PRAGMA auto_vacuum = INCREMENTAL; PRAGMA journal_mode = WAL");
        Run(connection, "CREATE TABLE IF NOT EXISTS SampleChunks (ID INTEGER PRIMARY KEY AUTOINCREMENT, SessionId INTEGER NOT NULL, " +
                        "Device INTEGER NOT NULL, IsTail INTEGER NOT NULL, FirstTicks INTEGER NOT NULL, LastTicks INTEGER NOT NULL, " +
                        "Rows INTEGER NOT NULL, Summary BLOB NOT NULL, Data BLOB NOT NULL); " +
                        "CREATE INDEX IF NOT EXISTS IX_SampleChunks ON SampleChunks (SessionId, FirstTicks)");
        return connection;
    }

    public override void Begin(int session)
    {
        base.Begin(session);
        if (_filePerSession) { _connection = Open(PathOf(session)); }
    }

    protected override void AppendTail(ChunkEncoder rows, byte[] data) => Insert(rows, data, isTail: true);

    protected override void ReplaceTail(ChunkEncoder rows, byte[] data)
    {
        using var transaction = _connection!.BeginTransaction();
        Run(_connection, "DELETE FROM SampleChunks WHERE SessionId = @s AND IsTail = 1 AND ID >= @f", ("@s", Session), ("@f", _firstTail));
        Insert(rows, data, isTail: false);
        transaction.Commit();
        _firstTail = long.MaxValue;
    }

    private long _firstTail = long.MaxValue;

    private void Insert(ChunkEncoder rows, byte[] data, bool isTail)
    {
        Run(_connection!, "INSERT INTO SampleChunks (SessionId, Device, IsTail, FirstTicks, LastTicks, Rows, Summary, Data) " +
                          "VALUES (@s, 0, @t, @f, @l, @r, @m, @d)",
            ("@s", Session), ("@t", isTail ? 1 : 0), ("@f", rows.MinTicks), ("@l", rows.MaxTicks), ("@r", rows.Rows),
            ("@m", rows.Summary()), ("@d", data));
        if (isTail && _firstTail == long.MaxValue) { _firstTail = raw.sqlite3_last_insert_rowid(_connection!.Handle); }
    }

    public override void End()
    {
        Seal();
        if (!_filePerSession) { return; }
        RunToEnd(_connection!, "PRAGMA wal_checkpoint(TRUNCATE)");
        _connection!.Dispose();
        _connection = null;
    }

    public override void Delete(int session)
    {
        if (_filePerSession)
        {
            foreach (var suffix in new[] { "-shm", "-wal", "" }) { File.Delete(PathOf(session) + suffix); }
            return;
        }

        Run(_connection!, "DELETE FROM SampleChunks WHERE SessionId = @s", ("@s", session));
    }

    public override void GiveSpaceBack()
    {
        if (_filePerSession) { return; }
        RunToEnd(_connection!, "PRAGMA incremental_vacuum");
        RunToEnd(_connection!, "PRAGMA wal_checkpoint(TRUNCATE)");
    }

    protected override List<ChunkRef> List(int session, bool summaries)
    {
        using var connection = new SqliteConnection($"Data Source={PathOf(session)};Pooling=false");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT ID, FirstTicks, LastTicks, Rows{(summaries ? ", Summary" : "")} FROM SampleChunks WHERE SessionId = @s ORDER BY FirstTicks, ID";
        command.Parameters.AddWithValue("@s", session);
        using var reader = command.ExecuteReader();
        var chunks = new List<ChunkRef>();
        while (reader.Read())
        {
            chunks.Add(new(reader.GetInt64(0), 0, reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3), summaries ? (byte[])reader[4] : []));
        }

        return chunks;
    }

    protected override IChunkReader Reader(int session) => new BlobReader(PathOf(session));

    private sealed class BlobReader : IChunkReader
    {
        private readonly SqliteConnection _connection;
        private readonly sqlite3_stmt _select;

        public BlobReader(string path)
        {
            _connection = new SqliteConnection($"Data Source={path};Pooling=false");
            _connection.Open();
            // The last reader to close a database file locks it for a moment. This one waits for that.
            raw.sqlite3_busy_timeout(_connection.Handle, 5000);
            Check(raw.sqlite3_prepare_v2(_connection.Handle, "SELECT Data FROM SampleChunks WHERE ID = ?1", out _select), _connection.Handle!);
        }

        public ReadOnlySpan<byte> Read(in ChunkRef chunk)
        {
            raw.sqlite3_reset(_select);
            raw.sqlite3_bind_int64(_select, 1, chunk.Id);
            var result = raw.sqlite3_step(_select);
            Check(result, _connection.Handle!);
            return result == raw.SQLITE_ROW ? raw.sqlite3_column_blob(_select, 0) : throw new InvalidDataException("A chunk is gone.");
        }

        public void Dispose()
        {
            _select.Dispose();
            _connection.Dispose();
        }
    }

    public override void Dispose() => _connection?.Dispose();
}

/// <summary>
/// D: our own files. <c>recording-N.dqr</c> gets the full chunks, one after the other, and
/// <c>recording-N.tail</c> the small ones. Each record has its length and a CRC, and each tail record
/// names the number of full chunks that were there before it, so a tail that a crash left beside the
/// full chunk that replaced it does not count twice.
/// </summary>
internal sealed class FileChunkStore(string folder) : ChunkStore(folder)
{
    private const int HeaderSize = 48;
    private FileStream? _main, _tail;
    private int _full;

    private string PathOf(int session, bool tail) => Path.Combine(Folder, $"recording-{session}.{(tail ? "tail" : "dqr")}");

    public override void Begin(int session)
    {
        base.Begin(session);
        _full = 0;
        _main = new FileStream(PathOf(session, false), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1);
        _tail = new FileStream(PathOf(session, true), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1);
    }

    protected override void AppendTail(ChunkEncoder rows, byte[] data) => Append(_tail!, rows, data);

    protected override void ReplaceTail(ChunkEncoder rows, byte[] data)
    {
        Append(_main!, rows, data);
        _full++;
        _tail!.SetLength(0);
        _tail.Position = 0;
    }

    private void Append(FileStream file, ChunkEncoder rows, byte[] data)
    {
        var summary = rows.Summary();
        var record = new byte[HeaderSize + summary.Length + data.Length];
        MemoryMarshal.Write(record.AsSpan(4), record.Length);
        MemoryMarshal.Write(record.AsSpan(8), summary.Length);
        MemoryMarshal.Write(record.AsSpan(12), _full);
        MemoryMarshal.Write(record.AsSpan(16), rows.MinTicks);
        MemoryMarshal.Write(record.AsSpan(24), rows.MaxTicks);
        MemoryMarshal.Write(record.AsSpan(32), rows.Rows);
        summary.CopyTo(record.AsSpan(HeaderSize));
        data.CopyTo(record.AsSpan(HeaderSize + summary.Length));
        MemoryMarshal.Write(record, ChunkEncoder.Crc(record.AsSpan(4)));
        file.Write(record);
        file.Flush(flushToDisk: true);
    }

    public override void End()
    {
        Seal();
        _main!.Dispose();
        _tail!.Dispose();
        File.Delete(PathOf(Session, true));
        _main = _tail = null;
    }

    public override void Delete(int session)
    {
        File.Delete(PathOf(session, true));
        File.Delete(PathOf(session, false));
    }

    protected override List<ChunkRef> List(int session, bool summaries)
    {
        var chunks = new List<ChunkRef>();
        var full = Scan(PathOf(session, false), tail: false, 0);
        Scan(PathOf(session, true), tail: true, full);
        return chunks;

        int Scan(string path, bool tail, int full)
        {
            if (!File.Exists(path)) { return full; }
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = RandomAccess.GetLength(file);
            Span<byte> header = stackalloc byte[HeaderSize];
            var count = 0;
            for (long at = 0; at + HeaderSize <= length;)
            {
                if (RandomAccess.Read(file, header, at) != HeaderSize) { break; }
                var size = MemoryMarshal.Read<int>(header[4..]);
                var summaryLength = MemoryMarshal.Read<int>(header[8..]);
                if (size < HeaderSize || at + size > length || summaryLength > size) { break; }

                // Only the last record of a file can be torn, so only it needs its CRC here.
                if (tail || at + size == length)
                {
                    var record = new byte[size];
                    RandomAccess.Read(file, record, at);
                    if (MemoryMarshal.Read<uint>(record) != ChunkEncoder.Crc(record.AsSpan(4))) { break; }
                }

                if (!tail || MemoryMarshal.Read<int>(header[12..]) == full)
                {
                    var summary = summaries ? new byte[summaryLength] : [];
                    if (summaries) { RandomAccess.Read(file, summary, at + HeaderSize); }
                    chunks.Add(new(tail ? ~at : at, size, MemoryMarshal.Read<long>(header[16..]), MemoryMarshal.Read<long>(header[24..]),
                        MemoryMarshal.Read<int>(header[32..]), summary));
                    count++;
                }

                at += size;
            }

            return count;
        }
    }

    protected override IChunkReader Reader(int session) => new FileReader(PathOf(session, false), PathOf(session, true));

    private sealed class FileReader(string main, string tail) : IChunkReader
    {
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _main =
            File.OpenHandle(main, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        private Microsoft.Win32.SafeHandles.SafeFileHandle? _tail;
        private byte[] _record = [];

        public ReadOnlySpan<byte> Read(in ChunkRef chunk)
        {
            if (_record.Length < chunk.Length) { _record = new byte[chunk.Length]; }
            var record = _record.AsSpan(0, chunk.Length);
            var file = chunk.Id >= 0 ? _main
                : _tail ??= File.OpenHandle(tail, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (RandomAccess.Read(file, record, chunk.Id >= 0 ? chunk.Id : ~chunk.Id) != record.Length)
            {
                throw new InvalidDataException("A chunk is too short.");
            }

            return record[(HeaderSize + MemoryMarshal.Read<int>(record[8..]))..];
        }

        public void Dispose()
        {
            _main.Dispose();
            _tail?.Dispose();
        }
    }

    public override void Dispose()
    {
        _main?.Dispose();
        _tail?.Dispose();
    }
}
