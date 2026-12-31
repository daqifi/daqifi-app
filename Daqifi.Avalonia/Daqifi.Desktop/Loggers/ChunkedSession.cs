using Microsoft.Data.Sqlite;
using SQLitePCL;
using System.Data.Common;
using System.Runtime.ExceptionServices;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Logger;

/// <summary>A channel of a recording in <see cref="SampleChunkStore"/>.</summary>
/// <param name="Id">The number that the chunks have for it.</param>
/// <param name="Stream">The number of its device in the recording.</param>
/// <param name="Label">The labels of its samples.</param>
internal sealed record ChunkedChannel(int Id, int Stream, ChunkedChannel.Labels Label)
{
    /// <summary>The columns that a row of <c>Samples</c> repeats for each sample.</summary>
    internal readonly record struct Labels(
        string DeviceSerialNo, string DeviceName, string ChannelName, ChannelType Type, string Color);

    /// <summary>The channels of a recording, in the order of their first samples.</summary>
    internal static List<ChunkedChannel> ReadAll(DbConnection connection, int sessionId)
    {
        using var command = SampleChunkStore.Command(
            connection,
            $"SELECT ID, Stream, DeviceSerialNo, DeviceName, ChannelName, Type, Color FROM {SampleChunkStore.ChannelTable} " +
            "WHERE LoggingSessionID = @session ORDER BY ID",
            ("@session", sessionId));
        using var reader = command.ExecuteReader();
        var channels = new List<ChunkedChannel>();
        while (reader.Read())
        {
            channels.Add(new(reader.GetInt32(0), reader.GetInt32(1), new Labels(
                reader.GetString(2), reader.GetString(3), reader.GetString(4), (ChannelType)reader.GetInt32(5), reader.GetString(6))));
        }

        return channels;
    }
}

/// <summary>
/// Reads one recording of <see cref="SampleChunkStore"/>. It is one snapshot of the database until it is
/// disposed, so a delete or a merge of chunks meanwhile does not change it.
/// </summary>
internal sealed class ChunkedSession : IDisposable
{
    private readonly record struct Chunk(long Id, int Stream, long Rows, long FirstTicks, long LastTicks);

    private readonly SqliteConnection _connection;
    private readonly bool _ownsSnapshot;
    private readonly List<Chunk> _chunks = [];
    private readonly Dictionary<int, int> _indexOfId = [];

    private ChunkedSession(SqliteConnection connection, int sessionId, bool ownsSnapshot)
    {
        _connection = connection;
        _ownsSnapshot = ownsSnapshot;
        using var command = SampleChunkStore.Command(
            connection,
            $"SELECT ID, Stream, Rows, FirstTicks, LastTicks FROM {SampleChunkStore.ChunkTable} WHERE LoggingSessionID = @session",
            ("@session", sessionId));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            _chunks.Add(new(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
        }

        _chunks.Sort((a, b) => (a.FirstTicks, a.Id).CompareTo((b.FirstTicks, b.Id)));
        // Of two devices, the one with the earlier time comes first, as in a recording in rows.
        var firstOfStream = _chunks.GroupBy(chunk => chunk.Stream).ToDictionary(stream => stream.Key, stream => stream.First().FirstTicks);
        Channels = [.. ChunkedChannel.ReadAll(connection, sessionId).OrderBy(channel => firstOfStream.GetValueOrDefault(channel.Stream, long.MaxValue))];
        for (var i = 0; i < Channels.Count; i++) { _indexOfId[Channels[i].Id] = i; }

        Rows = _chunks.Sum(chunk => chunk.Rows);
        FirstTicks = _chunks.Count == 0 ? 0 : _chunks[0].FirstTicks;
        LastTicks = _chunks.Count == 0 ? 0 : _chunks.Max(chunk => chunk.LastTicks);

        // A damaged index can hide chunks, and a shorter recording looks complete. A commit writes the channels with the first
        // chunk, and the count is saved after the last one.
        using var count = SampleChunkStore.Command(connection, "SELECT SampleCount FROM Sessions WHERE ID = @session", ("@session", sessionId));
        if (_chunks.Count == 0 || Rows < (count.ExecuteScalar() as long? ?? 0))
        {
            throw NotFound(sessionId);
        }
    }

    private static InvalidDataException NotFound(int sessionId) =>
        new($"Some samples of recording {sessionId} cannot be found. The database is damaged.");

    /// <summary>
    /// The recording, or null when its samples are not in this store. It uses the snapshot of
    /// <paramref name="connection"/> when it has one, or else starts one.
    /// </summary>
    /// <exception cref="InvalidDataException">Some samples cannot be found.</exception>
    internal static ChunkedSession? TryOpen(DbConnection connection, int sessionId)
    {
        if (!SampleChunkStore.Holds(connection, sessionId))
        {
            // Also when the list of the channels is damaged. The caller then reads the rows, and must not show a recording with none.
            return SampleChunkStore.IsLost(connection, sessionId) ? throw NotFound(sessionId) : null;
        }

        var sqlite = (SqliteConnection)connection;
        var ownsSnapshot = raw.sqlite3_get_autocommit(sqlite.Handle) != 0;
        if (ownsSnapshot) { Run(sqlite, "BEGIN"); }
        try
        {
            return new ChunkedSession(sqlite, sessionId, ownsSnapshot);
        }
        catch when (ownsSnapshot)
        {
            Run(sqlite, "ROLLBACK");
            throw;
        }
    }

    public void Dispose()
    {
        // SQLite can have ended it already, after an error in a read.
        if (_ownsSnapshot && raw.sqlite3_get_autocommit(_connection.Handle) == 0) { Run(_connection, "ROLLBACK"); }
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = SampleChunkStore.Command(connection, sql);
        command.ExecuteNonQuery();
    }

    /// <summary>Every channel that has a sample.</summary>
    internal List<ChunkedChannel> Channels { get; }

    /// <summary>The number of samples.</summary>
    internal long Rows { get; }

    internal long FirstTicks { get; }

    internal long LastTicks { get; }

    /// <summary>
    /// The samples from <paramref name="fromTicks"/> to <paramref name="toTicks"/> (included), in time order. Rows of
    /// one time come in the order that they were written, or, from two devices, in the order of their chunks.
    /// </summary>
    internal RowReader ReadRows(long fromTicks = long.MinValue, long toTicks = long.MaxValue) => new(this, fromTicks, toTicks);

    /// <summary>
    /// The first, lowest, highest and last sample of each channel in each chunk, in time order for each
    /// channel. It decodes no chunk, unless a summary is damaged.
    /// </summary>
    internal IEnumerable<(int Channel, SampleChunkSummary Summary)> ReadSummaries()
    {
        using var command = SampleChunkStore.Command(
            _connection, $"SELECT Summary FROM {SampleChunkStore.ChunkTable} WHERE ID = @id", ("@id", 0L));
        command.Prepare();
        foreach (var chunk in _chunks)
        {
            command.Parameters[0].Value = chunk.Id;
            var summaries = SampleChunkSummary.ReadAll(command.ExecuteScalar() as byte[]) ?? SummariesOfData(chunk.Id);
            foreach (var summary in summaries) { yield return (IndexOf((int)summary.ChannelId, chunk.Id), summary); }
        }
    }

    /// <summary>
    /// The number of different (time, device, channel) positions, which is the number of values in an exported
    /// file: a device can send one time two times.
    /// </summary>
    internal long CountPositions()
    {
        var numbers = Channels
            .Select(channel => (channel.Label.DeviceName, channel.Label.DeviceSerialNo, channel.Label.ChannelName))
            .ToList();
        var positionOf = numbers.Select(number => numbers.IndexOf(number)).ToArray();
        var seen = new HashSet<int>();
        long count = 0, ticks = long.MinValue;
        for (var rows = ReadRows(); rows.Read();)
        {
            if (rows.Ticks != ticks) { seen.Clear(); ticks = rows.Ticks; }
            if (seen.Add(positionOf[rows.Channel])) { count++; }
        }

        return count;
    }

    /// <summary>
    /// The number of different times, or a few more: a time that two devices or two chunks have counts two times. It reads
    /// only the first bytes of each chunk, so a day of 16 channels at 1 kHz takes less than a second.
    /// </summary>
    internal long CountTimesAtMost(CancellationToken cancellationToken)
    {
        long times = 0;
        Span<byte> start = stackalloc byte[SampleChunkDecoder.CountBytes];
        foreach (var chunk in _chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var data = new SqliteBlob(_connection, SampleChunkStore.ChunkTable, "Data", chunk.Id, readOnly: true);
            var read = data.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
            times += SampleChunkDecoder.FramesOf(start[..read]);
        }

        return times;
    }

    /// <summary>The summaries again, from the samples of a chunk whose stored ones are damaged.</summary>
    private SampleChunkSummary[] SummariesOfData(long chunkId)
    {
        var decoder = new SampleChunkDecoder();
        decoder.Decode(SampleChunkStore.ReadChunk(_connection, chunkId) ?? throw Damaged(chunkId));
        var rows = new List<(long, int, double)>();
        decoder.AddRowsTo(rows);
        var encoder = new SampleChunkEncoder();
        foreach (var (ticks, channel, value) in rows) { encoder.Add(ticks, channel, value); }
        encoder.Encode(decoder);
        return SampleChunkSummary.ReadAll(encoder.Summary())!;
    }

    private int IndexOf(int channelId, long chunkId) =>
        _indexOfId.TryGetValue(channelId, out var index) ? index : throw Damaged(chunkId);

    private static InvalidDataException Damaged(long chunkId) => new($"Chunk {chunkId} of the recording is damaged or is not there.");

    /// <summary>
    /// Whether the chunks of each device follow one another in time, so that <see cref="ReadColumns"/> gives the samples
    /// of a channel in the order of <see cref="ReadRows"/>. False after a device clock went back.
    /// </summary>
    internal bool HasColumnsInOrder()
    {
        var last = new Dictionary<int, Chunk>();
        foreach (var chunk in _chunks)
        {
            if (last.TryGetValue(chunk.Stream, out var before)
                && (before.LastTicks > chunk.FirstTicks || (before.LastTicks == chunk.FirstTicks && before.Id > chunk.Id)))
            {
                return false;
            }

            last[chunk.Stream] = chunk;
        }

        return true;
    }

    /// <summary>
    /// The first samples of one channel from <paramref name="fromTicks"/> to <paramref name="toTicks"/> (included), in the order
    /// of <see cref="ReadRows"/>. It decodes only the chunks of the range, and in them only this channel.
    /// </summary>
    internal ChannelSamples ReadChannel(
        string deviceSerialNo, string channelName, long fromTicks, long toTicks, int most, CancellationToken cancellationToken)
    {
        // A channel whose color changed is two of them here.
        var channels = Channels.Where(c => c.Label.DeviceSerialNo == deviceSerialNo && c.Label.ChannelName == channelName).ToList();
        var ids = channels.Select(channel => channel.Id).ToArray();
        var streams = channels.Select(channel => channel.Stream).ToHashSet();
        var chunks = _chunks
            .Where(chunk => streams.Contains(chunk.Stream) && chunk.LastTicks >= fromTicks && chunk.FirstTicks <= toTicks).ToList();
        var ticks = new List<long>();
        var values = new List<double>();
        if (!FollowEachOther(chunks))
        {
            var wanted = Channels.Select(channel => channels.Contains(channel)).ToArray();
            for (var rows = ReadRows(fromTicks, toTicks); ticks.Count <= most && rows.Read();)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (wanted[rows.Channel]) { ticks.Add(rows.Ticks); values.Add(rows.Value); }
            }

            return Cut();
        }

        var decoder = new SampleChunkDecoder();
        var both = new List<(long Ticks, int Channel, double Value)>();
        foreach (var chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            decoder.Decode(SampleChunkStore.ReadChunk(_connection, chunk.Id) ?? throw Damaged(chunk.Id), ids);
            var slot = Array.FindIndex(decoder.ChannelIds, id => ids.Contains(id));
            if (slot < 0) { continue; }
            if (decoder.ChannelIds.Count(id => ids.Contains(id)) == 1)
            {
                var times = decoder.TicksOf(slot);
                var start = FirstAtOrAfter(times, fromTicks);
                var end = toTicks == long.MaxValue ? times.Length : FirstAtOrAfter(times, toTicks + 1);
                end = (int)Math.Min(end, start + (long)most + 1 - ticks.Count);
                if (start < end)
                {
                    ticks.AddRange(times[start..end]);
                    values.AddRange(decoder.Values(slot)[start..end]);
                }
            }
            else
            {
                both.Clear();
                decoder.AddRowsTo(both, ids);
                foreach (var row in both)
                {
                    if (row.Ticks >= fromTicks && row.Ticks <= toTicks) { ticks.Add(row.Ticks); values.Add(row.Value); }
                }
            }

            if (ticks.Count > most) { break; }
        }

        return Cut();

        ChannelSamples Cut()
        {
            var isCut = ticks.Count > most;
            if (isCut)
            {
                ticks.RemoveRange(most, ticks.Count - most);
                values.RemoveRange(most, values.Count - most);
            }

            return new([.. ticks], [.. values], isCut);
        }
    }

    private static bool FollowEachOther(List<Chunk> chunks)
    {
        for (var i = 1; i < chunks.Count; i++)
        {
            if ((chunks[i - 1].LastTicks, chunks[i - 1].Id).CompareTo((chunks[i].FirstTicks, chunks[i].Id)) > 0) { return false; }
        }

        return true;
    }

    internal delegate void ColumnReader(int channel, ReadOnlySpan<long> ticks, ReadOnlySpan<double> values);

    /// <summary>
    /// The samples from <paramref name="fromTicks"/> to <paramref name="toTicks"/> (included), some of one channel at a time.
    /// The calls for one channel come one after the other, in time order (see <see cref="HasColumnsInOrder"/>).
    /// The calls for different channels come from many threads at the same time.
    /// </summary>
    internal void ReadColumns(long fromTicks, long toTicks, ColumnReader read, CancellationToken cancellationToken)
    {
        // One thread reads from the database, so all of it is one snapshot. The work is in the decoding.
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2), CancellationToken = cancellationToken };
        var chunks = _chunks.Where(chunk => chunk.LastTicks >= fromTicks && chunk.FirstTicks <= toTicks).ToList();
        var decoders = Enumerable.Range(0, parallel.MaxDegreeOfParallelism * 2).Select(_ => new SampleChunkDecoder()).ToArray();
        var bytes = new byte[decoders.Length][];
        for (var from = 0; from < chunks.Count; from += decoders.Length)
        {
            var first = from;
            var count = Math.Min(decoders.Length, chunks.Count - from);
            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bytes[i] = SampleChunkStore.ReadChunk(_connection, chunks[first + i].Id) ?? throw Damaged(chunks[first + i].Id);
            }

            ForEach(count, i => decoders[i].Decode(bytes[i]));
            ForEach(Channels.Count, channel =>
            {
                for (var i = 0; i < count; i++)
                {
                    var decoder = decoders[i];
                    var slot = Array.IndexOf(decoder.ChannelIds, Channels[channel].Id);
                    if (slot < 0) { continue; }

                    var ticks = decoder.TicksOf(slot);
                    var start = FirstAtOrAfter(ticks, fromTicks);
                    var end = toTicks == long.MaxValue ? ticks.Length : FirstAtOrAfter(ticks, toTicks + 1);
                    if (start < end) { read(channel, ticks[start..end], decoder.Values(slot)[start..end]); }
                }
            });
        }

        void ForEach(int items, Action<int> work)
        {
            try
            {
                Parallel.For(0, items, parallel, work);
            }
            catch (AggregateException several)
            {
                // The caller gets the error of the work, as from a loop of one thread.
                ExceptionDispatchInfo.Throw(several.InnerExceptions[0]);
            }
        }
    }

    private static int FirstAtOrAfter(ReadOnlySpan<long> ticks, long wanted)
    {
        int low = 0, high = ticks.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (ticks[middle] < wanted) { low = middle + 1; } else { high = middle; }
        }

        return low;
    }

    /// <summary>See <see cref="ReadRows"/>. It merges the chunks whose times overlap: those of two devices, and
    /// those after a device clock went back.</summary>
    internal sealed class RowReader
    {
        private readonly ChunkedSession _session;
        private readonly long _from, _to;
        private readonly List<Chunk> _waiting;
        private int _nextWaiting;
        private readonly PriorityQueue<OpenChunk, (long Ticks, long Id)> _others = new();
        private readonly Stack<OpenChunk> _free = [];
        private OpenChunk? _current;

        // The next frame of any other chunk. The current chunk gives its frames up to it.
        private (long Ticks, long Id) _until;

        internal RowReader(ChunkedSession session, long from, long to)
        {
            (_session, _from, _to) = (session, from, to);
            // In the order in which NextFrame opens them. It looks only at the next one, and all chunks that start before
            // the range start together at its first time.
            _waiting = session._chunks.Where(chunk => chunk.LastTicks >= from && chunk.FirstTicks <= to)
                .OrderBy(chunk => (Math.Max(from, chunk.FirstTicks), chunk.Id)).ToList();
        }

        /// <summary>The index of the channel in <see cref="ChunkedSession.Channels"/>.</summary>
        internal int Channel { get; private set; }

        internal long Ticks { get; private set; }

        internal double Value { get; private set; }

        /// <summary>Moves to the next sample. False after the last one.</summary>
        internal bool Read()
        {
            while (_current is null || !_current.NextRow())
            {
                if (!NextFrame()) { return false; }
            }

            Channel = _current.Channel;
            Value = _current.Value;
            return true;
        }

        private bool NextFrame()
        {
            if (_current is not null)
            {
                if (!_current.NextFrame() || _current.Ticks > _to)
                {
                    _free.Push(_current);
                    _current = null;
                }
                else if ((_current.Ticks, _current.Id).CompareTo(_until) > 0)
                {
                    _others.Enqueue(_current, (_current.Ticks, _current.Id));
                    _current = null;
                }
            }

            while (_current is null)
            {
                // Open each chunk that can hold the next frame, and no other: a recording with one time for all of its
                // samples has chunks that all overlap.
                while (_nextWaiting < _waiting.Count && (!_others.TryPeek(out _, out var next)
                    || (Math.Max(_from, _waiting[_nextWaiting].FirstTicks), _waiting[_nextWaiting].Id).CompareTo(next) < 0))
                {
                    var chunk = _waiting[_nextWaiting++];
                    var opened = _free.TryPop(out var free) ? free : new OpenChunk();
                    opened.Open(_session, chunk.Id);
                    var any = true;
                    while (any && opened.Ticks < _from) { any = opened.NextFrame(); }
                    if (any && opened.Ticks <= _to) { _others.Enqueue(opened, (opened.Ticks, opened.Id)); }
                    else { _free.Push(opened); }
                }

                if (!_others.TryDequeue(out _current, out _)) { return false; }
            }

            _until = _others.TryPeek(out _, out var other) ? other : (long.MaxValue, long.MaxValue);
            if (_nextWaiting < _waiting.Count)
            {
                var waiting = (Math.Max(_from, _waiting[_nextWaiting].FirstTicks), _waiting[_nextWaiting].Id);
                if (waiting.CompareTo(_until) < 0) { _until = waiting; }
            }

            Ticks = _current.Ticks;
            return true;
        }
    }

    /// <summary>A place in one decoded chunk.</summary>
    private sealed class OpenChunk
    {
        private readonly SampleChunkDecoder _decoder = new();
        private int[] _channelOfSlot = [], _nextOfSlot = [];
        private int[] _layout = [];
        private int _run, _framesLeft, _frame, _place;

        public long Id { get; private set; }

        public long Ticks => _decoder.FrameTicks[_frame];

        public int Channel { get; private set; }

        public double Value { get; private set; }

        public void Open(ChunkedSession session, long id)
        {
            Id = id;
            _decoder.Decode(SampleChunkStore.ReadChunk(session._connection, id) ?? throw Damaged(id));
            var channels = _decoder.ChannelIds;
            if (_channelOfSlot.Length < channels.Length) { _channelOfSlot = new int[channels.Length]; }
            for (var i = 0; i < channels.Length; i++) { _channelOfSlot[i] = session.IndexOf(channels[i], id); }
            _nextOfSlot = new int[channels.Length];
            _run = 0;
            _framesLeft = _decoder.Runs[0].Frames;
            _layout = _decoder.Layouts[_decoder.Runs[0].Layout];
            _frame = 0;
            _place = 0;
        }

        public bool NextFrame()
        {
            // The frame can have rows that nobody read: those before the range.
            for (; _place < _layout.Length; _place++) { _nextOfSlot[_layout[_place]]++; }
            _place = 0;
            if (++_frame >= _decoder.Frames) { _frame--; return false; }
            if (--_framesLeft == 0)
            {
                _run++;
                _framesLeft = _decoder.Runs[_run].Frames;
                _layout = _decoder.Layouts[_decoder.Runs[_run].Layout];
            }

            return true;
        }

        public bool NextRow()
        {
            if (_place >= _layout.Length) { return false; }
            var slot = _layout[_place++];
            Channel = _channelOfSlot[slot];
            Value = _decoder.Values(slot)[_nextOfSlot[slot]++];
            return true;
        }
    }
}
