using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Daqifi.Desktop.Exporter.Research;

/// <summary>
/// Writes an HDF5 file with columns of numbers, in the form that version 1.8 of the HDF5 library (2008) and each later one
/// reads. It knows the file format and nothing of recordings.
/// </summary>
/// <remarks>
/// <para>The format: "HDF5 File Format Specification Version 3.0" of The HDF Group. The chunks of the columns are
/// written as they come. Everything that describes them goes behind them at the end.</para>
/// <para>Each column has the filters "shuffle" and "deflate", which every HDF5 library has.</para>
/// </remarks>
internal sealed class Hdf5File
{
    private const ulong UNDEFINED = ulong.MaxValue;
    private const int SUPERBLOCK_BYTES = 48;

    private readonly Stream _output;
    private readonly Heap _heap = new();

    /// <param name="output">An empty stream that can seek. It stays open.</param>
    public Hdf5File(Stream output)
    {
        _output = output;
        _output.Write(new byte[SUPERBLOCK_BYTES]); // Finish fills it, so a file that was cut off is not a file.
    }

    /// <summary>A text, a whole number or a number that describes an object.</summary>
    public readonly record struct Attribute(string Name, object Value);

    /// <summary>A group or a column.</summary>
    public abstract class Node
    {
        internal List<Attribute> Attributes { get; } = [];

        internal ulong Address { get; set; }

        /// <summary>Describes the object. A value that is null or empty is left out.</summary>
        public void Describe(string name, object? value)
        {
            if (value is null or "") { return; }

            Attributes.Add(new Attribute(name, value));
        }
    }

    public sealed class Group : Node
    {
        internal List<(string Name, Node Node)> Children { get; } = [];

        /// <param name="name">Any text that is not empty and not ".", and has no "/" and no NUL.</param>
        public void Add(string name, Node node) => Children.Add((name, node));
    }

    /// <summary>A column of 64-bit floating-point numbers.</summary>
    /// <param name="chunkRows">The rows of each chunk but the last.</param>
    public sealed class Column(int chunkRows) : Node
    {
        internal List<(ulong Address, uint Bytes)> Chunks { get; } = [];

        internal ulong Rows { get; set; }

        /// <summary>The rows of a chunk in the file: fewer than asked for when there is only one chunk, which is shorter.</summary>
        internal int ChunkRows { get; set; } = chunkRows;

        internal ulong IndexAddress { get; set; } = UNDEFINED;

        /// <summary>The name of the column as an axis of others. Null for a column that is none.</summary>
        internal string? ScaleName { get; set; }

        internal List<Column> ScaleOf { get; } = [];

        internal Column? Scale { get; set; }

        /// <summary>
        /// Says that <paramref name="time"/> has the place of each row of this column on an axis with that name, so that
        /// a program can label the axis ("HDF5 Dimension Scale Specification").
        /// </summary>
        public void SetAxis(Column time, string name)
        {
            Scale = time;
            time.ScaleName = name;
            time.ScaleOf.Add(this);
        }
    }

    /// <summary>Writes the next chunk of each of the columns, which the computer compresses at the same time.</summary>
    public void Add(IReadOnlyList<Column> columns, IReadOnlyList<ReadOnlyMemory<double>> values)
    {
        var chunks = new MemoryStream[columns.Count];
        Parallel.For(0, columns.Count, c =>
        {
            var column = columns[c];
            if (column.Chunks.Count == 0) { column.ChunkRows = values[c].Length; }
            chunks[c] = Compress(values[c].Span, column.ChunkRows);
        });
        for (var c = 0; c < columns.Count; c++)
        {
            columns[c].Chunks.Add(((ulong)_output.Position, (uint)chunks[c].Length));
            columns[c].Rows += (ulong)values[c].Length;
            chunks[c].WriteTo(_output);
        }
    }

    /// <summary>Writes the description of the file, which begins at <paramref name="root"/>.</summary>
    public void Finish(Group root)
    {
        var nodes = new List<Node>();
        Collect(root, nodes);
        foreach (var column in nodes.OfType<Column>()) { WriteIndex(column); }

        // The headers point at each other, and their sizes do not depend on that. So they are made twice.
        Align();
        var address = (ulong)_output.Position;
        foreach (var node in nodes)
        {
            node.Address = address;
            address += (ulong)Header(node).Length;
        }

        _heap.Address = address;
        foreach (var node in nodes) { _output.Write(Header(node)); }
        _output.Write(_heap.ToBytes());

        var end = (ulong)_output.Position;
        var superblock = new Bytes();
        superblock.Raw([0x89, (byte)'H', (byte)'D', (byte)'F', 0x0D, 0x0A, 0x1A, 0x0A, 2, 8, 8, 0]);
        superblock.U64(0);
        superblock.U64(UNDEFINED);
        superblock.U64(end);
        superblock.U64(root.Address);
        superblock.U32(Checksum(superblock.Span));
        _output.Position = 0;
        _output.Write(superblock.Span);
        _output.Position = (long)end;
    }

    private static void Collect(Node node, List<Node> nodes)
    {
        nodes.Add(node);
        if (node is not Group group) { return; }

        foreach (var (_, child) in group.Children) { Collect(child, nodes); }
    }

    private void Align()
    {
        while (_output.Position % 8 != 0) { _output.WriteByte(0); }
    }

    /// <summary>
    /// The bytes of each number in the order of their place (all first bytes, all second bytes, …), which compresses well,
    /// and then a zlib stream of them.
    /// </summary>
    private static MemoryStream Compress(ReadOnlySpan<double> values, int chunkRows)
    {
        var shuffled = new byte[chunkRows * sizeof(double)];
        for (var row = 0; row < values.Length; row++)
        {
            var bits = BitConverter.DoubleToUInt64Bits(values[row]);
            for (var b = 0; b < sizeof(double); b++) { shuffled[b * chunkRows + row] = (byte)(bits >> (8 * b)); }
        }

        var output = new MemoryStream(shuffled.Length / 4);
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)) { zlib.Write(shuffled); }
        return output;
    }

    /// <summary>Writes the tree that finds the chunk of a row ("Version 1 B-trees").</summary>
    private void WriteIndex(Column column)
    {
        const int MAX_CHILDREN = 64; // Twice the K of chunks, which is 32 in a file that does not say it.
        const int KEY_BYTES = 24;
        const int NODE_BYTES = 24 + (MAX_CHILDREN + 1) * KEY_BYTES + MAX_CHILDREN * 8;

        var children = column.Chunks.Select((chunk, i) => (chunk.Address, chunk.Bytes, Row: (ulong)i * (ulong)column.ChunkRows)).ToList();
        var behind = (ulong)children.Count * (ulong)column.ChunkRows;
        for (byte level = 0; children.Count > 0; level++)
        {
            Align();
            var first = (ulong)_output.Position;
            var nodes = children.Chunk(MAX_CHILDREN).ToList();
            for (var n = 0; n < nodes.Count; n++)
            {
                var node = new Bytes();
                node.Ascii("TREE");
                node.U8(1);
                node.U8(level);
                node.U16((ushort)nodes[n].Length);
                node.U64(n == 0 ? UNDEFINED : first + (ulong)(n - 1) * NODE_BYTES);
                node.U64(n == nodes.Count - 1 ? UNDEFINED : first + (ulong)(n + 1) * NODE_BYTES);
                foreach (var child in nodes[n])
                {
                    Key(child.Bytes, child.Row);
                    node.U64(child.Address);
                }

                Key(0, n == nodes.Count - 1 ? behind : nodes[n + 1][0].Row);
                node.PadTo(NODE_BYTES);
                _output.Write(node.Span);

                void Key(uint bytes, ulong row)
                {
                    node.U32(bytes);
                    node.U32(0); // No filter was left out.
                    node.U64(row);
                    node.U64(0); // The place in the number, which is a dimension of its own.
                }
            }

            children = [.. nodes.Select((node, n) => (first + (ulong)n * NODE_BYTES, node[0].Bytes, node[0].Row))];
            if (children.Count > 1) { continue; }

            column.IndexAddress = first;
            return;
        }
    }

    /// <summary>The object header (version 2) of <paramref name="node"/>, with the addresses that are known now.</summary>
    private byte[] Header(Node node)
    {
        var messages = new Bytes();
        if (node is Group group)
        {
            Message(messages, 0x02, m => { m.U8(0); m.U8(0); m.U64(UNDEFINED); m.U64(UNDEFINED); }); // The links are in this header.
            Message(messages, 0x0A, m => { m.U8(0); m.U8(0); });
            foreach (var (name, child) in group.Children)
            {
                Message(messages, 0x06, m =>
                {
                    var text = Encoding.UTF8.GetBytes(name);
                    m.U8(1);
                    m.U8(0x11); // The length of the name has 2 bytes, and the name is UTF-8.
                    m.U8(1);
                    m.U16((ushort)text.Length);
                    m.Raw(text);
                    m.U64(child.Address);
                });
            }
        }
        else if (node is Column column)
        {
            Message(messages, 0x01, m => { m.U8(2); m.U8(1); m.U8(1); m.U8(1); m.U64(column.Rows); m.U64(column.Rows); });
            Message(messages, 0x03, Float64);
            Message(messages, 0x05, m => { m.U8(3); m.U8(0x0B); });
            Message(messages, 0x08, m =>
            {
                m.U8(3);
                m.U8(2);
                m.U8(2);
                m.U64(column.IndexAddress);
                m.U32((uint)column.ChunkRows);
                m.U32(sizeof(double));
            });
            Message(messages, 0x0B, m =>
            {
                m.U8(2);
                m.U8(2);
                Filter(m, id: 2, sizeof(double)); // Shuffle
                Filter(m, id: 1, 1); // Deflate
            });
            DescribeAxis(messages, column);
        }

        foreach (var attribute in node.Attributes) { Describe(messages, node, attribute); }

        var header = new Bytes();
        header.Ascii("OHDR");
        header.U8(2);
        header.U8(2); // The size has 4 bytes.
        header.U32((uint)messages.Span.Length);
        header.Raw(messages.Span);
        header.U32(Checksum(header.Span));
        return header.Span.ToArray();

        static void Filter(Bytes m, ushort id, uint value)
        {
            m.U16(id);
            m.U16(0);
            m.U16(1);
            m.U32(value);
        }
    }

    private void DescribeAxis(Bytes messages, Column column)
    {
        if (column.ScaleName is { } name)
        {
            AttributeMessage(messages, "CLASS", m => FixedText(m, 16), Scalar, m => { m.Ascii("DIMENSION_SCALE"); m.U8(0); });
            AttributeMessage(messages, "NAME", m => FixedText(m, name.Length + 1), Scalar, m => { m.Ascii(name); m.U8(0); });
            AttributeMessage(messages, "REFERENCE_LIST",
                m =>
                {
                    m.Raw([0x36, 2, 0, 0]);
                    m.U32(16);
                    m.Ascii("dataset\0");
                    m.U8(0);
                    Reference(m);
                    m.Ascii("dimension\0");
                    m.U8(8);
                    m.Raw([0x10, 0x08, 0, 0]);
                    m.U32(4);
                    m.U16(0);
                    m.U16(32);
                },
                m => List(m, column.ScaleOf.Count),
                m =>
                {
                    foreach (var user in column.ScaleOf)
                    {
                        m.U64(user.Address);
                        m.U64(0);
                    }
                });
        }

        if (column.Scale is { } scale)
        {
            AttributeMessage(messages, "DIMENSION_LIST", m => { m.Raw([0x19, 0, 0, 0]); m.U32(16); Reference(m); }, m => List(m, 1), m =>
            {
                var address = new Bytes();
                address.U64(scale.Address);
                InHeap(m, (column, "DIMENSION_LIST"), address.Span.ToArray(), length: 1);
            });
        }

        static void Reference(Bytes m)
        {
            m.Raw([0x17, 0, 0, 0]);
            m.U32(8);
        }

        static void FixedText(Bytes m, int bytes)
        {
            m.Raw([0x13, 0, 0, 0]);
            m.U32((uint)bytes);
        }
    }

    private void Describe(Bytes messages, Node node, Attribute attribute)
    {
        switch (attribute.Value)
        {
            case string text:
                AttributeMessage(messages, attribute.Name,
                    // A text of any length, in UTF-8, which Python and MATLAB give back as a text.
                    m => { m.Raw([0x19, 0x01, 0x01, 0]); m.U32(16); m.Raw([0x13, 0x10, 0, 0]); m.U32(1); },
                    Scalar,
                    m =>
                    {
                        var bytes = Encoding.UTF8.GetBytes(text);
                        InHeap(m, (node, attribute.Name), bytes, bytes.Length);
                    });
                break;
            case double number:
                AttributeMessage(messages, attribute.Name, Float64, Scalar, m => m.U64(BitConverter.DoubleToUInt64Bits(number)));
                break;
            case long or int:
                AttributeMessage(messages, attribute.Name,
                    m => { m.Raw([0x10, 0x08, 0, 0]); m.U32(8); m.U16(0); m.U16(64); }, Scalar,
                    m => m.U64((ulong)Convert.ToInt64(attribute.Value, System.Globalization.CultureInfo.InvariantCulture)));
                break;
            default:
                throw new NotSupportedException($"An attribute cannot be a {attribute.Value.GetType().Name}.");
        }
    }

    private void InHeap(Bytes message, object owner, byte[] content, int length)
    {
        var index = _heap.Put(owner, content);
        message.U32((uint)length);
        message.U64(_heap.Address);
        message.U32(index);
    }

    private static void AttributeMessage(Bytes messages, string name, Action<Bytes> type, Action<Bytes> space, Action<Bytes> value) =>
        Message(messages, 0x0C, m =>
        {
            var text = Encoding.UTF8.GetBytes(name + "\0");
            var typeBytes = Made(type);
            var spaceBytes = Made(space);
            m.U8(3);
            m.U8(0);
            m.U16((ushort)text.Length);
            m.U16((ushort)typeBytes.Span.Length);
            m.U16((ushort)spaceBytes.Span.Length);
            m.U8(1);
            m.Raw(text);
            m.Raw(typeBytes.Span);
            m.Raw(spaceBytes.Span);
            value(m);
        });

    private static void Message(Bytes messages, byte type, Action<Bytes> content)
    {
        var body = Made(content);
        messages.U8(type);
        messages.U16(checked((ushort)body.Span.Length));
        messages.U8(0);
        messages.Raw(body.Span);
    }

    private static Bytes Made(Action<Bytes> content)
    {
        var bytes = new Bytes();
        content(bytes);
        return bytes;
    }

    private static void Scalar(Bytes m) => m.Raw([2, 0, 0, 0]);

    private static void List(Bytes m, int count)
    {
        m.Raw([2, 1, 0, 1]);
        m.U64((ulong)count);
    }

    private static void Float64(Bytes m)
    {
        m.Raw([0x11, 0x20, 0x3F, 0]);
        m.U32(8);
        m.U16(0);
        m.U16(64);
        m.Raw([52, 11, 0, 52]);
        m.U32(1023);
    }

    /// <summary>"lookup3" of Bob Jenkins (public domain), which the format uses for its checksums.</summary>
    internal static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint a, b, c;
        a = b = c = 0xdeadbeef + (uint)data.Length;
        while (data.Length > 12)
        {
            a += BinaryPrimitives.ReadUInt32LittleEndian(data);
            b += BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            c += BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
            a -= c; a ^= uint.RotateLeft(c, 4); c += b;
            b -= a; b ^= uint.RotateLeft(a, 6); a += c;
            c -= b; c ^= uint.RotateLeft(b, 8); b += a;
            a -= c; a ^= uint.RotateLeft(c, 16); c += b;
            b -= a; b ^= uint.RotateLeft(a, 19); a += c;
            c -= b; c ^= uint.RotateLeft(b, 4); b += a;
            data = data[12..];
        }

        if (data.Length == 0) { return c; }

        Span<byte> rest = stackalloc byte[12];
        rest.Clear();
        data.CopyTo(rest);
        a += BinaryPrimitives.ReadUInt32LittleEndian(rest);
        b += BinaryPrimitives.ReadUInt32LittleEndian(rest[4..]);
        c += BinaryPrimitives.ReadUInt32LittleEndian(rest[8..]);
        c ^= b; c -= uint.RotateLeft(b, 14);
        a ^= c; a -= uint.RotateLeft(c, 11);
        b ^= a; b -= uint.RotateLeft(a, 25);
        c ^= b; c -= uint.RotateLeft(b, 16);
        a ^= c; a -= uint.RotateLeft(c, 4);
        b ^= a; b -= uint.RotateLeft(a, 14);
        c ^= b; c -= uint.RotateLeft(b, 24);
        return c;
    }

    /// <summary>The place of the values that have no fixed length ("Global Heap").</summary>
    private sealed class Heap
    {
        private const int MIN_BYTES = 4096;

        private readonly Dictionary<object, uint> _places = [];
        private readonly List<byte[]> _contents = [];

        public ulong Address { get; set; }

        /// <summary>Keeps the value of <paramref name="owner"/>, or replaces it, and gives its number in the heap.</summary>
        public uint Put(object owner, byte[] content)
        {
            if (_places.TryGetValue(owner, out var place))
            {
                _contents[(int)place - 1] = content;
                return place;
            }

            _contents.Add(content);
            return _places[owner] = checked((ushort)_contents.Count);
        }

        public byte[] ToBytes()
        {
            var used = 16 + _contents.Sum(c => 16 + Padded(c.Length));
            var size = Math.Max(MIN_BYTES, used + 16);
            var heap = new Bytes();
            heap.Ascii("GCOL");
            heap.U32(1);
            heap.U64((ulong)size);
            for (var i = 0; i < _contents.Count; i++)
            {
                heap.U16((ushort)(i + 1));
                heap.U16(1);
                heap.U32(0);
                heap.U64((ulong)_contents[i].Length);
                heap.Raw(_contents[i]);
                heap.PadTo(heap.Span.Length + Padded(_contents[i].Length) - _contents[i].Length);
            }

            // Object 0 is the space that is free.
            heap.U64(0);
            heap.U64((ulong)(size - used));
            heap.PadTo(size);
            return heap.Span.ToArray();
        }

        private static int Padded(int length) => (length + 7) / 8 * 8;
    }
}

/// <summary>Bytes of a file format with the low byte of each number first.</summary>
internal sealed class Bytes
{
    private byte[] _buffer = new byte[256];
    private int _used;

    public ReadOnlySpan<byte> Span => _buffer.AsSpan(0, _used);

    public void U8(byte value) => Next(1)[0] = value;

    public void U16(ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Next(2), value);

    public void U32(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Next(4), value);

    public void U64(ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Next(8), value);

    public void Raw(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Next(bytes.Length));

    public void Ascii(string text) => Encoding.ASCII.GetBytes(text, Next(text.Length));

    /// <summary>Adds zeros until there are <paramref name="length"/> bytes.</summary>
    public void PadTo(int length) => Next(length - _used).Clear();

    private Span<byte> Next(int bytes)
    {
        if (_used + bytes > _buffer.Length) { Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _used + bytes)); }

        _used += bytes;
        return _buffer.AsSpan(_used - bytes, bytes);
    }
}
