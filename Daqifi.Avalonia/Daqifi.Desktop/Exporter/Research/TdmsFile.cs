using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Daqifi.Desktop.Exporter.Research;

/// <summary>
/// Writes a TDMS file, the format of LabVIEW and DIAdem. It knows the file format and nothing of recordings.
/// </summary>
/// <remarks>
/// The format: https://www.ni.com/en/support/documentation/supplemental/07/tdms-file-format-internal-structure.html. The
/// file is a row of segments. Each one names its channels and has the next values of them, so the values of a channel are
/// all those of its segments. What describes an object can come in any segment.
/// </remarks>
internal sealed class TdmsFile(Stream output)
{
    private const uint HAS_METADATA = 1 << 1, HAS_NEW_LIST = 1 << 2, HAS_VALUES = 1 << 3;
    private const uint VERSION = 4713;
    private const uint DOUBLE = 10;
    private const uint NO_VALUES = 0xFFFF_FFFF;

    /// <summary>The time zero of the format, in UTC.</summary>
    private static readonly long Epoch = new DateTime(1904, 1, 1).Ticks;

    /// <summary>A file, a group or a channel, with what has been said about it since the last segment.</summary>
    public sealed class Node
    {
        private readonly List<(string Name, uint Type, Action<Bytes> Write)> _properties = [];

        private Node(string path) => Path = path;

        public static Node Root() => new("/");

        public static Node Group(string name) => new("/" + Quoted(name));

        public Node Channel(string name) => new(Path + "/" + Quoted(name));

        internal string Path { get; }

        public void Describe(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value)) { Add(name, 0x20, b => Text(b, value)); }
        }

        public void Describe(string name, int? value)
        {
            if (value is { } number) { Add(name, 3, b => b.U32((uint)number)); }
        }

        public void Describe(string name, double value) => Add(name, DOUBLE, b => b.U64(BitConverter.DoubleToUInt64Bits(value)));

        /// <param name="ticks">A time in UTC, as <see cref="DateTime.Ticks"/>.</param>
        public void DescribeTime(string name, long ticks)
        {
            var (seconds, rest) = Math.DivRem(ticks - Epoch, TimeSpan.TicksPerSecond);
            if (rest < 0) { (seconds, rest) = (seconds - 1, rest + TimeSpan.TicksPerSecond); }
            // Rounded up, so that a program that cuts digits off gets the same time again.
            var fraction = ((UInt128)(ulong)rest * (UInt128.One << 64) + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond;
            Add(name, 0x44, b => { b.U64((ulong)fraction); b.U64((ulong)seconds); });
        }

        internal void WriteProperties(Bytes bytes)
        {
            bytes.U32((uint)_properties.Count);
            foreach (var (name, type, write) in _properties)
            {
                Text(bytes, name);
                bytes.U32(type);
                write(bytes);
            }

            _properties.Clear();
        }

        private void Add(string name, uint type, Action<Bytes> write) => _properties.Add((name, type, write));

        private static string Quoted(string name) => "'" + name.Replace("'", "''") + "'";
    }

    /// <summary>Writes a segment.</summary>
    /// <param name="described">The objects that have no values in this segment.</param>
    /// <param name="channels">The channels that have values in this segment.</param>
    /// <param name="values">The values of each channel, as many for each.</param>
    public void Add(IReadOnlyList<Node> described, IReadOnlyList<Node> channels, IReadOnlyList<ReadOnlyMemory<double>> values)
    {
        var metadata = new Bytes();
        metadata.U32((uint)(described.Count + channels.Count));
        foreach (var node in described)
        {
            Text(metadata, node.Path);
            metadata.U32(NO_VALUES);
            node.WriteProperties(metadata);
        }

        foreach (var (channel, column) in channels.Zip(values))
        {
            Text(metadata, channel.Path);
            metadata.U32(20);
            metadata.U32(DOUBLE);
            metadata.U32(1);
            metadata.U64((ulong)column.Length);
            channel.WriteProperties(metadata);
        }

        var start = new Bytes();
        start.Ascii("TDSm");
        start.U32(HAS_METADATA | HAS_NEW_LIST | (channels.Count > 0 ? HAS_VALUES : 0));
        start.U32(VERSION);
        start.U64((ulong)(metadata.Span.Length + values.Sum(v => (long)v.Length * sizeof(double))));
        start.U64((ulong)metadata.Span.Length);
        output.Write(start.Span);
        output.Write(metadata.Span);
        foreach (var column in values) { output.Write(MemoryMarshal.AsBytes(column.Span)); }
    }

    private static void Text(Bytes bytes, string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        bytes.U32((uint)utf8.Length);
        bytes.Raw(utf8);
    }
}
