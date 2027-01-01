using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace Daqifi.Desktop.Exporter.Research;

/// <summary>
/// Writes a Parquet file with one table, a group of rows at a time. It knows the file format and nothing of recordings.
/// </summary>
/// <remarks>
/// <para>The format: https://github.com/apache/parquet-format, with its first kind of data page and with GZIP, which every
/// reader has. Each column has one page in each group of rows.</para>
/// <para>An input with 12 bits has at most 4,096 different values. So a column with few different values has a list of them
/// and the place in the list for each row, which is a quarter of the size and quicker to read.</para>
/// </remarks>
internal sealed class ParquetFile
{
    private const int INT64 = 2, DOUBLE = 5;
    private const int PLAIN = 0, RLE = 3, RLE_DICTIONARY = 8;
    private const int GZIP = 2;
    private const int TIMESTAMP_MICROS = 10;
    private const int DATA_PAGE = 0, DICTIONARY_PAGE = 2;

    /// <summary>With more different values than this, the list of them costs more than it saves.</summary>
    private const int MAX_DIFFERENT_VALUES = 1 << 15;

    private readonly Stream _output;
    private readonly IReadOnlyList<Column> _columns;
    private readonly List<(long Rows, List<Chunk> Chunks)> _groups = [];
    private long _position;

    public ParquetFile(Stream output, IReadOnlyList<Column> columns)
    {
        _output = output;
        _columns = columns;
        Write("PAR1"u8);
    }

    public enum ColumnKind
    {
        /// <summary>Microseconds since 1970 in UTC.</summary>
        UtcTime,

        /// <summary>Microseconds since 1970 in a zone that the file does not know.</summary>
        LocalTime,

        Number,

        /// <summary>A number where NaN means that there is no value.</summary>
        OptionalNumber,
    }

    public sealed record Column(string Name, ColumnKind Kind)
    {
        internal bool IsTime => Kind is ColumnKind.UtcTime or ColumnKind.LocalTime;
    }

    /// <summary>What the end of the file says about a column of a group. Not its bytes: those of a long recording do not fit in memory.</summary>
    private sealed record Chunk(int CompressedBytes, long UncompressedBytes, int DictionaryBytes, bool HasDictionary, long First, long Last)
    {
        public long Position { get; set; }
    }

    /// <summary>Writes a group of rows.</summary>
    /// <param name="values">The bits of each value of each column: a whole number for a time, else a number.</param>
    public void Add(int rows, IReadOnlyList<Func<int, ulong>> values)
    {
        var encoded = new (Chunk Chunk, Bytes Bytes)[_columns.Count];
        Parallel.For(0, encoded.Length, c => encoded[c] = Encode(_columns[c], values[c], rows));
        foreach (var (chunk, bytes) in encoded)
        {
            chunk.Position = _position;
            Write(bytes.Span);
        }

        _groups.Add((rows, [.. encoded.Select(e => e.Chunk)]));
    }

    /// <summary>Writes the end of the file, which says where everything is.</summary>
    /// <param name="about">Texts that describe the table.</param>
    public void Finish(IReadOnlyList<(string Key, string Value)> about, string createdBy)
    {
        var footer = new Thrift();
        footer.Int(1, 2);
        footer.List(2, [null, .. _columns], (e, column) =>
        {
            if (column is null)
            {
                e.Text(4, "recording");
                e.Int(5, _columns.Count);
                return;
            }

            e.Int(1, column.IsTime ? INT64 : DOUBLE);
            e.Int(3, column.Kind == ColumnKind.OptionalNumber ? 1 : 0);
            e.Text(4, column.Name);
            if (!column.IsTime) { return; }

            // The old form of the type is always in UTC.
            if (column.Kind == ColumnKind.UtcTime) { e.Int(6, TIMESTAMP_MICROS); }
            e.Struct(10, type => type.Struct(8, timestamp =>
            {
                timestamp.Bool(1, column.Kind == ColumnKind.UtcTime);
                timestamp.Struct(2, unit => unit.Struct(2, _ => { }));
            }));
        });
        footer.Long(3, _groups.Sum(g => g.Rows));
        footer.List(4, _groups, (g, group) =>
        {
            g.List(1, group.Chunks.Zip(_columns).ToList(), (c, pair) => DescribeChunk(c, pair.First, pair.Second, group.Rows));
            g.Long(2, group.Chunks.Sum(c => c.UncompressedBytes));
            g.Long(3, group.Rows);
        });
        footer.List(5, about, (e, entry) => { e.Text(1, entry.Key); e.Text(2, entry.Value); });
        footer.Text(6, createdBy);
        footer.List(7, _columns, (e, _) => e.Struct(1, _ => { }));
        footer.Stop();

        Write(footer.Span);
        var end = new Bytes();
        end.U32((uint)footer.Span.Length);
        end.Ascii("PAR1");
        Write(end.Span);
    }

    private static void DescribeChunk(Thrift chunk, Chunk data, Column column, long rows)
    {
        chunk.Long(2, data.Position);
        chunk.Struct(3, m =>
        {
            m.Int(1, column.IsTime ? INT64 : DOUBLE);
            m.Ints(2, data.HasDictionary ? [PLAIN, RLE, RLE_DICTIONARY] : [PLAIN, RLE]);
            m.Texts(3, [column.Name]);
            m.Int(4, GZIP);
            m.Long(5, rows);
            m.Long(6, data.UncompressedBytes);
            m.Long(7, data.CompressedBytes);
            m.Long(9, data.Position + data.DictionaryBytes);
            if (data.HasDictionary) { m.Long(11, data.Position); }
            if (!column.IsTime) { return; }

            // So that a program can skip the groups of rows that are not in the time it looks for.
            m.Struct(12, s =>
            {
                s.Long(3, 0);
                s.Binary(5, BitConverter.GetBytes(data.Last));
                s.Binary(6, BitConverter.GetBytes(data.First));
            });
        });
    }

    private static (Chunk Chunk, Bytes Bytes) Encode(Column column, Func<int, ulong> valueAt, int rows)
    {
        var optional = column.Kind == ColumnKind.OptionalNumber;
        var values = new ulong[rows];
        var has = new bool[optional ? rows : 0];
        var count = 0;
        for (var row = 0; row < rows; row++)
        {
            var value = valueAt(row);
            if (optional)
            {
                has[row] = !double.IsNaN(BitConverter.UInt64BitsToDouble(value));
                if (!has[row]) { continue; }
            }

            values[count++] = value;
        }

        var page = new Bytes();
        if (optional)
        {
            var levels = new Bytes();
            if (count == rows)
            {
                VarInt(levels, (ulong)rows << 1);
                levels.U8(1);
            }
            else
            {
                Pack(levels, rows, 1, row => has[row] ? 1u : 0u);
            }

            page.U32((uint)levels.Span.Length);
            page.Raw(levels.Span);
        }

        var used = values.AsSpan(0, count);
        List<ulong> different = [];
        var places = column.IsTime || count == 0 ? null : Places(used, different);
        var chunk = new Bytes();
        long uncompressed = 0;
        var dictionaryBytes = 0;
        if (places != null)
        {
            var list = new Bytes();
            foreach (var value in different) { list.U64(value); }
            Page(DICTIONARY_PAGE, list, h => h.Struct(7, d => { d.Int(1, different.Count); d.Int(2, PLAIN); }));
            dictionaryBytes = chunk.Span.Length;

            var bits = Math.Max(1, 32 - BitOperations.LeadingZeroCount((uint)different.Count - 1));
            page.U8((byte)bits);
            Pack(page, count, bits, i => places[i]);
        }
        else
        {
            foreach (var value in used) { page.U64(value); }
        }

        Page(DATA_PAGE, page, h => h.Struct(5, d =>
        {
            d.Int(1, rows);
            d.Int(2, places != null ? RLE_DICTIONARY : PLAIN);
            d.Int(3, RLE);
            d.Int(4, RLE);
        }));
        return (new Chunk(chunk.Span.Length, uncompressed, dictionaryBytes, places != null,
            count == 0 ? 0 : (long)values[0], count == 0 ? 0 : (long)values[count - 1]), chunk);

        void Page(int type, Bytes content, Action<Thrift> describe)
        {
            var compressed = new MemoryStream(content.Span.Length / 4);
            using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) { gzip.Write(content.Span); }

            var header = new Thrift();
            header.Int(1, type);
            header.Int(2, content.Span.Length);
            header.Int(3, (int)compressed.Length);
            describe(header);
            header.Stop();
            chunk.Raw(header.Span);
            chunk.Raw(compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
            uncompressed += header.Span.Length + content.Span.Length;
        }
    }

    /// <summary>The place of each value in <paramref name="different"/>, or null when there are too many different ones.</summary>
    private static uint[]? Places(ReadOnlySpan<ulong> values, List<ulong> different)
    {
        var known = new Dictionary<ulong, uint>();
        var places = new uint[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            if (!known.TryGetValue(values[i], out var place))
            {
                if (different.Count == MAX_DIFFERENT_VALUES) { return null; }

                place = (uint)different.Count;
                known.Add(values[i], place);
                different.Add(values[i]);
            }

            places[i] = place;
        }

        return places;
    }

    /// <summary>Small numbers with <paramref name="bits"/> bits each, in one "bit-packed run".</summary>
    private static void Pack(Bytes bytes, int count, int bits, Func<int, uint> valueAt)
    {
        var groups = (count + 7) / 8;
        VarInt(bytes, ((ulong)groups << 1) | 1);
        ulong waiting = 0;
        var waitingBits = 0;
        for (var i = 0; i < groups * 8; i++)
        {
            waiting |= (ulong)(i < count ? valueAt(i) : 0) << waitingBits;
            for (waitingBits += bits; waitingBits >= 8; waitingBits -= 8)
            {
                bytes.U8((byte)waiting);
                waiting >>= 8;
            }
        }
    }

    private static void VarInt(Bytes bytes, ulong value)
    {
        for (; value >= 0x80; value >>= 7) { bytes.U8((byte)(value | 0x80)); }
        bytes.U8((byte)value);
    }

    private void Write(ReadOnlySpan<byte> bytes)
    {
        _output.Write(bytes);
        _position += bytes.Length;
    }

    /// <summary>The fields of one struct in the compact form of Apache Thrift, in which Parquet describes itself.</summary>
    private sealed class Thrift
    {
        private const byte TRUE = 1, FALSE = 2, I32 = 5, I64 = 6, BINARY = 8, LIST = 9, STRUCT = 12;

        private readonly Bytes _bytes = new();
        private int _lastField;

        public ReadOnlySpan<byte> Span => _bytes.Span;

        public void Int(int field, int value) { Field(field, I32); ZigZag(value); }

        public void Long(int field, long value) { Field(field, I64); ZigZag(value); }

        public void Bool(int field, bool value) => Field(field, value ? TRUE : FALSE);

        public void Text(int field, string value) => Binary(field, Encoding.UTF8.GetBytes(value));

        public void Binary(int field, byte[] value) { Field(field, BINARY); Content(value); }

        public void Struct(int field, Action<Thrift> fields) { Field(field, STRUCT); Nested(fields); }

        public void List<T>(int field, IReadOnlyList<T> items, Action<Thrift, T> fields)
        {
            Begin(field, items.Count, STRUCT);
            foreach (var item in items) { Nested(s => fields(s, item)); }
        }

        public void Ints(int field, IReadOnlyList<int> values)
        {
            Begin(field, values.Count, I32);
            foreach (var value in values) { ZigZag(value); }
        }

        public void Texts(int field, IReadOnlyList<string> values)
        {
            Begin(field, values.Count, BINARY);
            foreach (var value in values) { Content(Encoding.UTF8.GetBytes(value)); }
        }

        public void Stop() => _bytes.U8(0);

        private void Begin(int field, int count, byte type)
        {
            Field(field, LIST);
            if (count < 15) { _bytes.U8((byte)((count << 4) | type)); }
            else
            {
                _bytes.U8((byte)(0xF0 | type));
                VarInt(_bytes, (ulong)count);
            }
        }

        private void Nested(Action<Thrift> fields)
        {
            var nested = new Thrift();
            fields(nested);
            nested.Stop();
            _bytes.Raw(nested.Span);
        }

        private void Content(byte[] value)
        {
            VarInt(_bytes, (ulong)value.Length);
            _bytes.Raw(value);
        }

        /// <param name="field">Larger than the one before, by at most 15.</param>
        private void Field(int field, byte type)
        {
            _bytes.U8((byte)(((field - _lastField) << 4) | type));
            _lastField = field;
        }

        private void ZigZag(long value) => VarInt(_bytes, (ulong)((value << 1) ^ (value >> 63)));
    }
}
