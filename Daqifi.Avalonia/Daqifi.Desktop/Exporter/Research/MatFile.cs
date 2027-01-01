using System.IO;
using System.IO.Compression;
using System.Text;

namespace Daqifi.Desktop.Exporter.Research;

/// <summary>
/// Writes a MATLAB file of version 7, which MATLAB, GNU Octave, scipy and R read. It knows the file format and nothing of
/// recordings.
/// </summary>
/// <remarks>
/// The format: "MAT-File Format" of MathWorks, level 5, with compressed variables. A variable says its size at its
/// beginning and has all its values in one piece. So the columns go to a temporary file while the recording is read, and
/// into the MATLAB file at the end.
/// </remarks>
internal sealed class MatFile : IDisposable
{
    /// <summary>The rows of the largest column: MATLAB reads no variable with more than 2^31 bytes from such a file.</summary>
    internal const int MAX_ROWS = (int.MaxValue - 1024) / sizeof(double);

    private const int INT8 = 1, INT32 = 5, UINT32 = 6, DOUBLE = 9, MATRIX = 14, COMPRESSED = 15, UTF16 = 17;
    private const byte STRUCT_CLASS = 2, CHAR_CLASS = 4, DOUBLE_CLASS = 6;
    private const int FIELD_NAME_BYTES = 32;

    private readonly Stream _output;
    private readonly FileStream _parts;

    /// <param name="output">An empty stream. It stays open.</param>
    /// <param name="temporaryFile">The path of a file that is made now and is gone after <see cref="Dispose"/>.</param>
    public MatFile(Stream output, string temporaryFile)
    {
        _output = output;
        _parts = new FileStream(temporaryFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);

        var header = new Bytes();
        header.Ascii("MATLAB 5.0 MAT-file, written by DAQiFi");
        while (header.Span.Length < 116) { header.U8((byte)' '); }
        header.PadTo(124);
        header.U16(0x0100);
        header.Ascii("IM");
        _output.Write(header.Span);
    }

    public void Dispose() => _parts.Dispose();

    /// <summary>A column of numbers whose values come piece by piece.</summary>
    public sealed class Column
    {
        internal MemoryStream Compressed { get; } = new();

        internal DeflateStream Deflate { get; }

        /// <summary>Where the compressed values are in the temporary file.</summary>
        internal List<(long Position, int Bytes)> Parts { get; } = [];

        internal Adler32 Checksum { get; } = new();

        internal int Rows { get; set; }

        public Column() => Deflate = new DeflateStream(Compressed, CompressionLevel.Fastest, leaveOpen: true);
    }

    /// <summary>Adds the next values of each of the columns, which the computer compresses at the same time.</summary>
    public void Add(IReadOnlyList<Column> columns, IReadOnlyList<ReadOnlyMemory<double>> values)
    {
        Parallel.For(0, columns.Count, c =>
        {
            var bytes = new Bytes();
            foreach (var value in values[c].Span) { bytes.U64(BitConverter.DoubleToUInt64Bits(value)); }
            columns[c].Checksum.Add(bytes.Span);
            columns[c].Deflate.Write(bytes.Span);
            columns[c].Rows += values[c].Length;
        });
        foreach (var column in columns) { MoveToParts(column); }
    }

    /// <summary>Writes a column as the variable <paramref name="name"/>.</summary>
    public void Write(string name, Column column)
    {
        column.Deflate.Dispose();
        MoveToParts(column);

        var values = column.Rows * sizeof(double);
        var head = Matrix(DOUBLE_CLASS, column.Rows, 1, name, _ => { });
        var start = new Bytes();
        Tag(start, MATRIX, head.Span.Length + 8 + values);
        start.Raw(head.Span);
        Tag(start, DOUBLE, values);

        // A zlib stream: two bytes that say so, the start of the variable as it is, the compressed values, the checksum.
        var checksum = new Adler32();
        checksum.Add(start.Span);
        checksum.Append(column.Checksum);
        Tag(COMPRESSED, 2 + 5 + start.Span.Length + column.Parts.Sum(p => p.Bytes) + 4);
        var zlib = new Bytes();
        zlib.Raw([0x78, 0x01, 0]);
        zlib.U16((ushort)start.Span.Length);
        zlib.U16((ushort)~start.Span.Length);
        zlib.Raw(start.Span);
        _output.Write(zlib.Span);
        var buffer = new byte[1 << 16];
        foreach (var (position, bytes) in column.Parts)
        {
            _parts.Position = position;
            for (var left = bytes; left > 0;)
            {
                var read = _parts.Read(buffer, 0, Math.Min(left, buffer.Length));
                if (read == 0) { throw new EndOfStreamException("The temporary file of the export is not complete."); }

                _output.Write(buffer, 0, read);
                left -= read;
            }
        }

        _output.Write(checksum.ToBytes());
    }

    /// <summary>
    /// Writes a list of records with the same fields as the variable <paramref name="name"/>, a struct array in MATLAB. A
    /// value is a text, a number, or null, which is an empty text.
    /// </summary>
    /// <param name="fields">Names with at most 31 characters.</param>
    public void Write(string name, IReadOnlyList<string> fields, IReadOnlyList<object?[]> records)
    {
        var body = Matrix(STRUCT_CLASS, 1, records.Count, name, m =>
        {
            m.U16(INT32);
            m.U16(4);
            m.U32(FIELD_NAME_BYTES);
            Element(m, INT8, names =>
            {
                for (var f = 0; f < fields.Count; f++)
                {
                    names.Ascii(fields[f]);
                    names.PadTo((f + 1) * FIELD_NAME_BYTES);
                }
            });
            foreach (var value in records.SelectMany(r => r)) { Element(m, MATRIX, e => e.Raw(Value(value).Span)); }
        });
        var variable = new Bytes();
        Tag(variable, MATRIX, body.Span.Length);
        variable.Raw(body.Span);
        _output.Write(variable.Span);
    }

    private static Bytes Value(object? value) => value switch
    {
        null or "" => Matrix(CHAR_CLASS, 0, 0, "", m => Tag(m, UTF16, 0)),
        string text => Matrix(CHAR_CLASS, 1, text.Length, "", m => Element(m, UTF16, e =>
        {
            foreach (var c in text) { e.U16(c); }
        })),
        _ => Matrix(DOUBLE_CLASS, 1, 1, "", m => Element(m, DOUBLE, e =>
            e.U64(BitConverter.DoubleToUInt64Bits(Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture))))),
    };

    private void MoveToParts(Column column)
    {
        if (column.Compressed.Length == 0) { return; }

        _parts.Position = _parts.Length;
        column.Parts.Add((_parts.Position, (int)column.Compressed.Length));
        column.Compressed.WriteTo(_parts);
        column.Compressed.SetLength(0);
    }

    /// <summary>What a variable has behind its tag: its class, its size, its name and its content.</summary>
    private static Bytes Matrix(byte arrayClass, int rows, int columns, string name, Action<Bytes> content)
    {
        var bytes = new Bytes();
        Element(bytes, UINT32, e => { e.U32(arrayClass); e.U32(0); });
        Element(bytes, INT32, e => { e.U32((uint)rows); e.U32((uint)columns); });
        Element(bytes, INT8, e => e.Ascii(name));
        content(bytes);
        return bytes;
    }

    private static void Element(Bytes bytes, int type, Action<Bytes> content)
    {
        var body = new Bytes();
        content(body);
        Tag(bytes, type, body.Span.Length);
        bytes.Raw(body.Span);
        bytes.PadTo((bytes.Span.Length + 7) / 8 * 8);
    }

    private static void Tag(Bytes bytes, int type, int length)
    {
        bytes.U32((uint)type);
        bytes.U32((uint)length);
    }

    private void Tag(int type, int length)
    {
        var tag = new Bytes();
        Tag(tag, type, length);
        _output.Write(tag.Span);
    }
}

/// <summary>The checksum of a zlib stream (RFC 1950).</summary>
internal sealed class Adler32
{
    private const uint MODULUS = 65521;

    /// <summary>So many bytes can be added before a sum is larger than 32 bits.</summary>
    private const int BYTES_BETWEEN_MODULUS = 5552;

    private uint _a = 1;
    private uint _b;
    private ulong _length;

    public void Add(ReadOnlySpan<byte> data)
    {
        _length += (ulong)data.Length;
        while (data.Length > 0)
        {
            var part = data[..Math.Min(data.Length, BYTES_BETWEEN_MODULUS)];
            foreach (var value in part)
            {
                _a += value;
                _b += _a;
            }

            _a %= MODULUS;
            _b %= MODULUS;
            data = data[part.Length..];
        }
    }

    /// <summary>Makes this the checksum of its own bytes with those of <paramref name="next"/> behind them.</summary>
    public void Append(Adler32 next)
    {
        // Each byte of the first part counts once more in b for each byte of the second part.
        _b = (uint)((_b + next._b + next._length % MODULUS * (_a + MODULUS - 1)) % MODULUS);
        _a = (_a + next._a + MODULUS - 1) % MODULUS;
        _length += next._length;
    }

    public byte[] ToBytes() => [(byte)(_b >> 8), (byte)_b, (byte)(_a >> 8), (byte)_a];
}
