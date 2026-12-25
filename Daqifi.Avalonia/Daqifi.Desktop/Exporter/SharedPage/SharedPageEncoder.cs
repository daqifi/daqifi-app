// Avalonia-only: no upstream counterpart, so no @port marker.

using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Daqifi.Desktop.Exporter.SharedPage;

/// <summary>
/// Packs the numbers of a shared page into small blocks without any loss. The reader of these blocks
/// is <c>page.js</c> in this folder: change the two together, and raise <see cref="VERSION"/>.
/// </summary>
/// <remarks>
/// <para>An ADC gives few different values, so a block of one channel is a sorted list of its different
/// 64-bit values and one small index for each reading. The index, or its step from the last one, takes a
/// few bits after compression, and the reading that comes back is the recorded number bit for bit.
/// The values of an ADC are also at equal distances, so the list itself is a line through them and how
/// far each value is from it (<see cref="Grid"/>). A channel with nearly all values different and at no
/// equal distances keeps its 64-bit values as they are.</para>
/// <para>Each block is a gzip stream, so the browser checks its length and its CRC when it unpacks it.
/// A damaged file gives an error and not a wrong value.</para>
/// </remarks>
internal static class SharedPageEncoder
{
    internal const int VERSION = 1;

    /// <summary>Rows (timestamps) in one part of the file.</summary>
    internal const int ROWS_PER_PART = 32768;

    private const byte VALUES_LIST_8 = 1;
    private const byte VALUES_LIST_16 = 2;
    private const byte VALUES_RAW = 3;

    /// <summary>
    /// The times of a part, in ticks since the start of the recording: the first time, the first step,
    /// and then how much each step differs from the one before it, which is nearly always zero.
    /// </summary>
    internal static byte[] Times(ReadOnlySpan<long> ticks)
    {
        var steps = new long[Math.Max(0, ticks.Length - 2)];
        var firstStep = ticks.Length > 1 ? ticks[1] - ticks[0] : 0;
        var last = firstStep;
        long largest = 0;
        for (var i = 2; i < ticks.Length; i++)
        {
            var step = ticks[i] - ticks[i - 1];
            steps[i - 2] = step - last;
            largest = Math.Max(largest, Math.Abs(step - last));
            last = step;
        }

        var width = largest <= short.MaxValue ? 2 : largest <= int.MaxValue ? 4 : 8;
        var bytes = new byte[24 + (steps.Length * width)];
        bytes[0] = (byte)width;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)ticks.Length);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(8), ticks.Length > 0 ? ticks[0] : 0);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(16), firstStep);
        for (var i = 0; i < steps.Length; i++)
        {
            var at = bytes.AsSpan(24 + (i * width));
            switch (width)
            {
                case 2: BinaryPrimitives.WriteInt16LittleEndian(at, (short)steps[i]); break;
                case 4: BinaryPrimitives.WriteInt32LittleEndian(at, (int)steps[i]); break;
                default: BinaryPrimitives.WriteDoubleLittleEndian(at, steps[i]); break;
            }
        }

        return Gzip(bytes);
    }

    /// <summary>
    /// The readings of one channel in a part, or an empty array when it has none. Layout: kind, step
    /// flag, missing flag, grid flag, the number of readings, the length of the value list, 0; then one bit for
    /// each row when readings are missing; then the list and the indexes, or the values.
    /// </summary>
    internal static byte[] Values(ReadOnlySpan<double> values, ReadOnlySpan<bool> present)
    {
        var kept = new long[values.Length];
        var count = 0;
        for (var i = 0; i < values.Length; i++)
        {
            if (present[i]) { kept[count++] = BitConverter.DoubleToInt64Bits(values[i]); }
        }

        if (count == 0) { return []; }

        var readings = kept.AsSpan(0, count);
        using var body = new MemoryStream(count * 2);
        var hasMissing = count < values.Length;
        var list = DifferentValues(readings, ushort.MaxValue + 1);
        var grid = list == null ? null : Grid(list);
        if (grid == null && list?.Length > Math.Max(256, count / 2)) { list = null; }

        body.WriteByte(list == null ? VALUES_RAW : list.Length <= 256 ? VALUES_LIST_8 : VALUES_LIST_16);
        body.WriteByte(0); // the step flag, set below
        body.WriteByte(hasMissing ? (byte)1 : (byte)0);
        body.WriteByte(grid != null ? (byte)1 : (byte)0);
        Span<byte> number = stackalloc byte[12];
        number.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(number, (uint)count);
        BinaryPrimitives.WriteUInt32LittleEndian(number[4..], (uint)(list?.Length ?? 0));
        body.Write(number);

        if (hasMissing)
        {
            var bits = new byte[(values.Length + 7) / 8];
            for (var i = 0; i < values.Length; i++)
            {
                if (present[i]) { bits[i >> 3] |= (byte)(1 << (i & 7)); }
            }

            body.Write(bits);
        }

        if (list == null)
        {
            body.Write(Planes(MemoryMarshal.AsBytes(readings), 8));
            return Gzip(body.ToArray());
        }

        body.Write(grid ?? Planes(MemoryMarshal.AsBytes<long>(list), 8));
        if (list.Length > 1)
        {
            var places = new Dictionary<long, int>(list.Length);
            for (var i = 0; i < list.Length; i++) { places.Add(list[i], i); }

            var indexes = new ushort[count];
            for (var i = 0; i < count; i++) { indexes[i] = (ushort)places[readings[i]]; }

            var mask = list.Length <= 256 ? 0xFF : 0xFFFF;
            var steps = new ushort[count];
            var last = 0;
            for (var i = 0; i < count; i++)
            {
                steps[i] = (ushort)((indexes[i] - last) & mask);
                last = indexes[i];
            }

            // A slow signal has small steps. Pure noise is smaller without them.
            var useSteps = Entropy(steps) < Entropy(indexes);
            var chosen = useSteps ? steps : indexes;
            if (list.Length <= 256)
            {
                var narrow = new byte[count];
                for (var i = 0; i < count; i++) { narrow[i] = (byte)chosen[i]; }
                body.Write(narrow);
            }
            else
            {
                body.Write(Planes(MemoryMarshal.AsBytes<ushort>(chosen), 2));
            }

            if (useSteps)
            {
                body.Position = 1;
                body.WriteByte(1);
            }
        }

        return Gzip(body.ToArray());
    }

    /// <summary>A list of 64-bit numbers, as they are.</summary>
    internal static byte[] Doubles(ReadOnlySpan<double> values) => Gzip(Planes(MemoryMarshal.AsBytes(values), 8));

    /// <summary>The different values in ascending order, or null when there are more than <paramref name="limit"/>.</summary>
    private static long[]? DifferentValues(ReadOnlySpan<long> readings, int limit)
    {
        var seen = new HashSet<long>();
        var last = readings[0];
        seen.Add(last);
        foreach (var reading in readings)
        {
            if (reading == last) { continue; }
            last = reading;
            if (seen.Add(reading) && seen.Count > limit) { return null; }
        }

        var list = seen.ToArray();
        // The bits decide between equal numbers, so -0 and 0, and two kinds of NaN, stay apart.
        Array.Sort(list, static (a, b) =>
        {
            var order = BitConverter.Int64BitsToDouble(a).CompareTo(BitConverter.Int64BitsToDouble(b));
            return order != 0 ? order : a.CompareTo(b);
        });
        return list;
    }

    /// <summary>A shorter list has little to win.</summary>
    private const int SHORTEST_GRID = 32;

    /// <summary>
    /// The sorted <paramref name="list"/> as <c>origin + place × step</c>, or null when its values are not
    /// at multiples of one distance. Layout: origin, step, the place of the first value and the number of
    /// exceptions, each a 64-bit number; then how many places are free between two values; then how many
    /// representable numbers each value is above or below the line (0, −1, 1, −2 … as 0, 1, 2, 3 …); then
    /// the exceptions, which are too far from the line: their indexes and their values.
    /// </summary>
    /// <remarks>
    /// The reader does the same one multiplication and one addition of 64-bit numbers, which IEEE 754 gives
    /// one result for, and the differences are taken from that result. So this has no loss either.
    /// </remarks>
    private static byte[]? Grid(long[] list)
    {
        if (list.Length < SHORTEST_GRID) { return null; }

        var values = new double[list.Length];
        for (var i = 0; i < list.Length; i++)
        {
            values[i] = BitConverter.Int64BitsToDouble(list[i]);
            if (!double.IsFinite(values[i])) { return null; }
        }

        if (Distance(values) is not { } step) { return null; }

        // A straight 0 to 5 V input has its line through 0. Then the small values are near the line too.
        var top = Math.Abs(values[^1]) > Math.Abs(values[0]) ? values[^1] : values[0];
        var origin = values[0];
        var throughZero = Math.Round(top / step);
        if (Math.Abs(top - (throughZero * step)) < 0.01 * step)
        {
            origin = 0;
            step = top / throughZero;
        }
        else
        {
            step = (values[^1] - origin) / Math.Round((values[^1] - origin) / step);
        }

        var first = Math.Round((values[0] - origin) / step);
        var free = new ushort[list.Length];
        var off = new ushort[list.Length];
        var exceptions = new List<ushort>();
        var last = first - 1;
        for (var i = 0; i < list.Length; i++)
        {
            var place = Math.Round((values[i] - origin) / step);
            var between = place - last - 1;
            if (between is not (>= 0 and <= ushort.MaxValue)) { return null; }

            free[i] = (ushort)between;
            last = place;
            var line = BitConverter.DoubleToInt64Bits(origin + (place * step));
            var away = list[i] - line;
            if ((list[i] ^ line) < 0 || away is > short.MaxValue or < -short.MaxValue) { exceptions.Add((ushort)i); }
            else { off[i] = (ushort)(away < 0 ? (-2 * away) - 1 : 2 * away); }
        }

        if (exceptions.Count > list.Length / 4) { return null; }

        using var bytes = new MemoryStream();
        bytes.Write(MemoryMarshal.AsBytes<double>(new[] { origin, step, first, exceptions.Count }));
        bytes.Write(Planes(MemoryMarshal.AsBytes<ushort>(free), 2));
        bytes.Write(Planes(MemoryMarshal.AsBytes<ushort>(off), 2));
        bytes.Write(Planes(MemoryMarshal.AsBytes<ushort>(exceptions.ToArray()), 2));
        bytes.Write(Planes(MemoryMarshal.AsBytes<long>(exceptions.Select(i => list[i]).ToArray()), 8));
        return bytes.ToArray();
    }

    /// <summary>The distance that all steps between the sorted <paramref name="values"/> are multiples of, or null.</summary>
    private static double? Distance(double[] values)
    {
        var range = values[^1] - values[0];
        var step = double.PositiveInfinity;
        for (var i = 1; i < values.Length; i++)
        {
            if (values[i] > values[i - 1]) { step = Math.Min(step, values[i] - values[i - 1]); }
        }

        // The smallest step can be two or three distances. What is left over is then a smaller one.
        for (var tries = 0; tries < 16; tries++)
        {
            // Too fine to tell a place from a rounding error of the values.
            if (!(range / step < 1 << 30)) { return null; }

            var left = 0.0;
            for (var i = 1; i < values.Length && left == 0; i++)
            {
                var size = values[i] - values[i - 1];
                var rest = Math.Abs(size - (Math.Round(size / step) * step));
                if (rest > 0.01 * step) { left = rest; }
            }

            if (left == 0) { return step; }
            step = left;
        }

        return null;
    }

    private static double Entropy(ReadOnlySpan<ushort> symbols)
    {
        var counts = new int[ushort.MaxValue + 1];
        foreach (var symbol in symbols) { counts[symbol]++; }

        var bits = 0.0;
        foreach (var count in counts)
        {
            if (count > 0) { bits -= count * Math.Log2((double)count / symbols.Length); }
        }

        return bits;
    }

    /// <summary>
    /// All first bytes, then all second bytes, and so on. The high bytes of near numbers are the same,
    /// so they compress to almost nothing this way.
    /// </summary>
    private static byte[] Planes(ReadOnlySpan<byte> bytes, int width)
    {
        var result = new byte[bytes.Length];
        var count = bytes.Length / width;
        for (var i = 0; i < count; i++)
        {
            for (var plane = 0; plane < width; plane++)
            {
                result[(plane * count) + i] = bytes[(i * width) + plane];
            }
        }

        return result;
    }

    internal static byte[] Gzip(byte[] bytes)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(bytes);
        }

        return packed.ToArray();
    }
}
