using System.Buffers.Binary;
using System.Numerics;

namespace RecordingBench;

/// <summary>
/// Packs the rows of one device, in their insert order, into one block of bytes and back, bit for bit.
/// See docs/recording-engine/DESIGN.md, "The chunk". A row is (ticks, channel, value).
/// </summary>
internal sealed class ChunkEncoder
{
    internal const byte Version = 1;
    private const int Block = 128;

    private readonly List<int> _channelIds = [];
    private readonly Dictionary<int, int> _slotOf = [];
    private readonly List<GrowArray> _columns = [];
    private readonly List<int> _lastFrameOfSlot = [];
    private long[] _frameTicks = new long[4096];
    private int _frames;

    // The channel order of a frame is one of a few layouts. Runs of frames share one.
    private readonly List<int[]> _layouts = [];
    private readonly List<(int Layout, int Frames)> _runs = [];
    private int[] _frame = new int[16];
    private int _frameLength;
    private bool _frameOpen;
    private ByteSink _sink = new(1 << 16);

    public int Rows { get; private set; }

    public int Frames => _frames;

    public long MinTicks { get; private set; } = long.MaxValue;

    public long MaxTicks { get; private set; } = long.MinValue;

    public void Clear()
    {
        _channelIds.Clear();
        _slotOf.Clear();
        _columns.Clear();
        _lastFrameOfSlot.Clear();
        _layouts.Clear();
        _runs.Clear();
        _frames = 0;
        _frameLength = 0;
        _frameOpen = false;
        Rows = 0;
        MinTicks = long.MaxValue;
        MaxTicks = long.MinValue;
    }

    public void Add(long ticks, int channelId, double value)
    {
        // Rows come in a fixed order, so the slot is nearly always the one after the last.
        int slot;
        if (_frameLength < _channelIds.Count && _channelIds[_frameLength] == channelId) { slot = _frameLength; }
        else if (!_slotOf.TryGetValue(channelId, out slot))
        {
            slot = _channelIds.Count;
            _slotOf.Add(channelId, slot);
            _channelIds.Add(channelId);
            _columns.Add(new GrowArray());
            _lastFrameOfSlot.Add(-1);
        }

        // A frame is the rows with one tick, and at most one of each channel.
        if (!_frameOpen || _frameTicks[_frames - 1] != ticks || _lastFrameOfSlot[slot] == _frames - 1)
        {
            CloseFrame();
            if (_frames == _frameTicks.Length) { Array.Resize(ref _frameTicks, _frames * 2); }
            _frameTicks[_frames++] = ticks;
            _frameOpen = true;
            if (ticks < MinTicks) { MinTicks = ticks; }
            if (ticks > MaxTicks) { MaxTicks = ticks; }
        }

        _lastFrameOfSlot[slot] = _frames - 1;
        if (_frameLength == _frame.Length) { Array.Resize(ref _frame, _frameLength * 2); }
        _frame[_frameLength++] = slot;
        _columns[slot].Add(value);
        Rows++;
    }

    private void CloseFrame()
    {
        if (!_frameOpen) { return; }

        var frame = _frame.AsSpan(0, _frameLength);
        var layout = _runs.Count > 0 && frame.SequenceEqual(_layouts[_runs[^1].Layout]) ? _runs[^1].Layout : -1;
        for (var i = 0; layout < 0 && i < _layouts.Count; i++)
        {
            if (frame.SequenceEqual(_layouts[i])) { layout = i; }
        }

        if (layout < 0)
        {
            layout = _layouts.Count;
            _layouts.Add(frame.ToArray());
        }

        if (_runs.Count > 0 && _runs[^1].Layout == layout) { _runs[^1] = (layout, _runs[^1].Frames + 1); }
        else { _runs.Add((layout, 1)); }

        _frameLength = 0;
        _frameOpen = false;
    }

    /// <summary>The chunk of the rows added since <see cref="Clear"/>. The rows stay.</summary>
    /// <param name="rawChannels">Channels to store with 8 bytes for each value, whatever they hold.</param>
    public byte[] Encode(HashSet<int>? rawChannels = null)
    {
        // The open frame is closed for the bytes only: the next rows can belong to it.
        var wasOpen = _frameOpen;
        var frameLength = _frameLength;
        var runsBefore = wasOpen && _runs.Count > 0 ? _runs[^1] : default;
        var runCount = _runs.Count;
        var layoutCount = _layouts.Count;
        CloseFrame();

        _sink.Clear();
        _sink.Byte(Version);
        _sink.VarUInt((uint)Rows);
        _sink.VarUInt((uint)_frames);
        _sink.VarUInt((uint)_channelIds.Count);
        foreach (var id in _channelIds) { _sink.VarUInt((uint)id); }

        _sink.VarUInt((uint)_layouts.Count);
        foreach (var layout in _layouts)
        {
            _sink.VarUInt((uint)layout.Length);
            foreach (var slot in layout) { _sink.VarUInt((uint)slot); }
        }

        _sink.VarUInt((uint)_runs.Count);
        foreach (var (layout, frames) in _runs)
        {
            _sink.VarUInt((uint)layout);
            _sink.VarUInt((uint)frames);
        }

        EncodeTicks();
        for (var slot = 0; slot < _columns.Count; slot++)
        {
            EncodeColumn(_columns[slot].Span, rawChannels?.Contains(_channelIds[slot]) == true);
        }

        _sink.UInt32(Crc(_sink.Written));
        var bytes = _sink.Written.ToArray();

        if (wasOpen)
        {
            _frameOpen = true;
            _frameLength = frameLength;
            if (_runs.Count > runCount) { _runs.RemoveAt(_runs.Count - 1); }
            else { _runs[^1] = runsBefore; }
            if (_layouts.Count > layoutCount) { _layouts.RemoveAt(_layouts.Count - 1); }
        }

        return bytes;
    }

    /// <summary>
    /// <see cref="Encode"/>, then a decode that compares every row. A channel that does not come back
    /// bit for bit is stored raw, so a defect in the packer costs space and not data.
    /// </summary>
    public byte[] EncodeVerified(ChunkDecoder decoder)
    {
        var bytes = Encode();
        HashSet<int>? wrong = null;
        decoder.Decode(bytes);
        for (var slot = 0; slot < _columns.Count; slot++)
        {
            if (!SameBits(_columns[slot].Span, decoder.Values(slot))) { (wrong ??= []).Add(_channelIds[slot]); }
        }

        if (!_frameTicks.AsSpan(0, _frames).SequenceEqual(decoder.FrameTicks))
        {
            throw new InvalidOperationException("The times of a chunk did not come back.");
        }

        return wrong is null ? bytes : Encode(wrong);
    }

    /// <summary>The summary of each channel: see <see cref="ChannelSummary"/>.</summary>
    public byte[] Summary()
    {
        var bytes = new byte[_columns.Count * ChannelSummary.Size];
        for (var slot = 0; slot < _columns.Count; slot++)
        {
            ChannelSummary.Of(_channelIds[slot], _columns[slot].Span).Write(bytes.AsSpan(slot * ChannelSummary.Size));
        }

        return bytes;
    }

    private static bool SameBits(ReadOnlySpan<double> a, ReadOnlySpan<double> b) =>
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(a)
            .SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(b));

    #region Ticks
    private void EncodeTicks()
    {
        _sink.Int64(_frameTicks[0]);
        if (_frames == 1) { return; }

        // The step most frames have. A real recording has one step, and a few others at gaps.
        var step = MostCommonStep();
        var exceptions = 0;
        long min = long.MaxValue, max = long.MinValue;
        for (var i = 1; i < _frames; i++)
        {
            var delta = unchecked(_frameTicks[i] - _frameTicks[i - 1]);
            if (delta != step) { exceptions++; }
            if (delta < min) { min = delta; }
            if (delta > max) { max = delta; }
        }

        var width = Width(unchecked((ulong)(max - min)));
        var packedSize = 9 + (_frames * width + 7) / 8;
        if (exceptions * 6L <= packedSize)
        {
            _sink.Byte(0);
            _sink.VarInt(step);
            _sink.VarUInt((uint)exceptions);
            var last = 0;
            for (var i = 1; i < _frames && exceptions > 0; i++)
            {
                var delta = unchecked(_frameTicks[i] - _frameTicks[i - 1]);
                if (delta == step) { continue; }
                _sink.VarUInt((uint)(i - last));
                _sink.VarInt(unchecked(delta - step));
                last = i;
            }

            return;
        }

        _sink.Byte(1);
        _sink.VarInt(min);
        _sink.Byte((byte)width);
        var bits = new BitWriter(_sink);
        for (var i = 1; i < _frames; i++)
        {
            bits.Write(unchecked((ulong)(_frameTicks[i] - _frameTicks[i - 1] - min)), width);
        }

        bits.Flush();
    }

    private long MostCommonStep()
    {
        // Boyer-Moore: exact when one step has the majority, and only a guess otherwise, which is enough.
        long candidate = 0;
        var votes = 0;
        for (var i = 1; i < _frames; i++)
        {
            var delta = unchecked(_frameTicks[i] - _frameTicks[i - 1]);
            if (votes == 0) { candidate = delta; votes = 1; }
            else if (delta == candidate) { votes++; }
            else { votes--; }
        }

        return candidate;
    }
    #endregion

    #region Values
    internal const byte Raw = 0, Constant = 1, Table = 2, Single = 3;

    private long[] _keys = [];
    private uint[] _codes = [];
    private int[] _hash = [];
    private long[] _distinct = [];

    private void EncodeColumn(ReadOnlySpan<double> values, bool raw)
    {
        var n = values.Length;
        if (raw || n < 2)
        {
            WriteRaw(values);
            return;
        }

        var singles = true;
        foreach (var v in values)
        {
            if (BitConverter.DoubleToInt64Bits((float)v) != BitConverter.DoubleToInt64Bits(v)) { singles = false; break; }
        }

        var limit = singles ? n * 4 : n * 8;
        var distinct = FindDistinct(values, limit / 8);
        if (distinct == 1)
        {
            _sink.Byte(Constant);
            _sink.Double(values[0]);
            return;
        }

        if (distinct > 0)
        {
            var start = _sink.Length;
            _sink.Byte(Table);
            WriteTable(distinct);
            WriteCodes(n);
            if (_sink.Length - start < limit) { return; }
            _sink.Truncate(start);
        }

        if (singles)
        {
            _sink.Byte(Single);
            foreach (var v in values) { _sink.UInt32(BitConverter.SingleToUInt32Bits((float)v)); }
            return;
        }

        WriteRaw(values);
    }

    private void WriteRaw(ReadOnlySpan<double> values)
    {
        _sink.Byte(Raw);
        foreach (var v in values) { _sink.Double(v); }
    }

    /// <summary>
    /// Fills <see cref="_distinct"/> with the sorted distinct values (as ordered bits) and
    /// <see cref="_codes"/> with the place of each value in it. 0 when there are more than <paramref name="max"/>.
    /// </summary>
    private int FindDistinct(ReadOnlySpan<double> values, int max)
    {
        var n = values.Length;
        if (_codes.Length < n) { _codes = new uint[n]; _keys = new long[n]; _distinct = new long[n]; }
        var size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, Math.Min(n, max) * 2 + 2));
        if (_hash.Length < size) { _hash = new int[size]; }
        var hash = _hash.AsSpan(0, size);
        hash.Clear();
        var shift = 64 - BitOperations.Log2((uint)size);

        var count = 0;
        for (var i = 0; i < n; i++)
        {
            var key = Ordered(values[i]);
            var h = (int)(unchecked((ulong)key * 0x9E3779B97F4A7C15UL) >> shift);
            while (true)
            {
                var at = hash[h];
                if (at == 0)
                {
                    if (count >= max) { return 0; }
                    _distinct[count++] = key;
                    hash[h] = count;
                    _codes[i] = (uint)(count - 1);
                    break;
                }

                if (_distinct[at - 1] == key) { _codes[i] = (uint)(at - 1); break; }
                h = (h + 1) & (size - 1);
            }
        }

        // Sort, and move each code to the place of its value.
        var order = _keys.AsSpan(0, count);
        Span<int> places = count <= 1024 ? stackalloc int[count] : new int[count];
        var ids = new int[count];
        for (var i = 0; i < count; i++) { order[i] = _distinct[i]; ids[i] = i; }
        MemoryExtensions.Sort(order, ids.AsSpan());
        for (var i = 0; i < count; i++) { places[ids[i]] = i; _distinct[i] = order[i]; }
        for (var i = 0; i < n; i++) { _codes[i] = (uint)places[(int)_codes[i]]; }
        return count;
    }

    /// <summary>
    /// The distinct values, sorted. An ADC gives values on a grid (first + n x step), so each one is
    /// stored as its distance on the grid from the one before, and how many representable doubles it is
    /// away from the grid point. Raw when that is not smaller.
    /// </summary>
    private void WriteTable(int count)
    {
        _sink.VarUInt((uint)count);
        var start = _sink.Length;
        if (count > 2 && TryGrid(count, out var first, out var step))
        {
            _sink.Byte(1);
            _sink.Double(first);
            _sink.Double(step);
            long last = 0;
            for (var i = 1; i < count; i++)
            {
                var value = FromOrdered(_distinct[i]);
                var place = (long)Math.Round((value - first) / step);
                _sink.VarUInt((ulong)(place - last));
                _sink.VarInt(unchecked(_distinct[i] - Ordered(Math.FusedMultiplyAdd(place, step, first))));
                last = place;
            }

            if (_sink.Length - start < 1 + count * 8) { return; }
            _sink.Truncate(start);
        }

        _sink.Byte(0);
        for (var i = 0; i < count; i++) { _sink.Double(FromOrdered(_distinct[i])); }
    }

    private bool TryGrid(int count, out double first, out double step)
    {
        first = FromOrdered(_distinct[0]);
        step = 0;
        var last = FromOrdered(_distinct[count - 1]);
        if (!double.IsFinite(first) || !double.IsFinite(last)) { return false; }

        var smallest = double.PositiveInfinity;
        for (var i = 1; i < count; i++)
        {
            var gap = FromOrdered(_distinct[i]) - FromOrdered(_distinct[i - 1]);
            if (gap > 0 && gap < smallest) { smallest = gap; }
        }

        var places = Math.Round((last - first) / smallest);
        if (!(places >= 1 && places < 1L << 40)) { return false; }
        step = (last - first) / places;
        return step > 0 && double.IsFinite(step);
    }

    /// <summary>The place of each value in the table: the places themselves, or their steps.</summary>
    private void WriteCodes(int n)
    {
        var codes = _codes.AsSpan(0, n);
        long direct = 0, stepped = 0;
        uint previous = 0;
        for (var from = 0; from < n; from += Block)
        {
            uint min = uint.MaxValue, max = 0, minStep = uint.MaxValue, maxStep = 0;
            var block = codes.Slice(from, Math.Min(Block, n - from));
            foreach (var code in block)
            {
                if (code < min) { min = code; }
                if (code > max) { max = code; }
                var step = ZigZag((int)code - (int)previous);
                if (step < minStep) { minStep = step; }
                if (step > maxStep) { maxStep = step; }
                previous = code;
            }

            direct += 16 + block.Length * Width(max - min);
            stepped += 16 + block.Length * Width(maxStep - minStep);
        }

        var useSteps = stepped < direct;
        _sink.Byte(useSteps ? (byte)1 : (byte)0);
        if (useSteps)
        {
            previous = 0;
            for (var i = 0; i < n; i++)
            {
                var code = codes[i];
                codes[i] = ZigZag((int)code - (int)previous);
                previous = code;
            }
        }

        for (var from = 0; from < n; from += Block)
        {
            var block = codes.Slice(from, Math.Min(Block, n - from));
            uint min = uint.MaxValue, max = 0;
            foreach (var code in block)
            {
                if (code < min) { min = code; }
                if (code > max) { max = code; }
            }

            var width = Width(max - min);
            _sink.VarUInt(min);
            _sink.Byte((byte)width);
            var bits = new BitWriter(_sink);
            foreach (var code in block) { bits.Write(code - min, width); }
            bits.Flush();
        }
    }

    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

    private static int Width(ulong range) => 64 - BitOperations.LeadingZeroCount(range);
    #endregion

    /// <summary>The bits of a double as an integer that sorts as the doubles do.</summary>
    internal static long Ordered(double value)
    {
        var bits = BitConverter.DoubleToInt64Bits(value);
        return bits ^ ((bits >> 63) & long.MaxValue);
    }

    internal static double FromOrdered(long key) => BitConverter.Int64BitsToDouble(key ^ ((key >> 63) & long.MaxValue));

    internal static uint Crc(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        while (bytes.Length >= 8)
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            bytes = bytes[8..];
        }

        foreach (var b in bytes) { crc = BitOperations.Crc32C(crc, b); }
        return ~crc;
    }

    private sealed class GrowArray
    {
        private double[] _items = new double[256];
        private int _count;

        public ReadOnlySpan<double> Span => _items.AsSpan(0, _count);

        public void Add(double value)
        {
            if (_count == _items.Length) { Array.Resize(ref _items, _count * 2); }
            _items[_count++] = value;
        }
    }
}

/// <summary>The lowest, highest, sum and count of one channel in one chunk, and where the extremes are.</summary>
internal readonly record struct ChannelSummary(
    int ChannelId, int Count, double Min, double Max, double Sum, int MinAt, int MaxAt, double First, double Last)
{
    internal const int Size = 56;

    public static ChannelSummary Of(int channelId, ReadOnlySpan<double> values)
    {
        double min = values[0], max = values[0], sum = 0;
        int minAt = 0, maxAt = 0;
        for (var i = 0; i < values.Length; i++)
        {
            var v = values[i];
            sum += v;
            if (v < min) { min = v; minAt = i; }
            if (v > max) { max = v; maxAt = i; }
        }

        return new(channelId, values.Length, min, max, sum, minAt, maxAt, values[0], values[^1]);
    }

    public void Write(Span<byte> to)
    {
        BinaryPrimitives.WriteInt32LittleEndian(to, ChannelId);
        BinaryPrimitives.WriteInt32LittleEndian(to[4..], Count);
        BinaryPrimitives.WriteDoubleLittleEndian(to[8..], Min);
        BinaryPrimitives.WriteDoubleLittleEndian(to[16..], Max);
        BinaryPrimitives.WriteDoubleLittleEndian(to[24..], Sum);
        BinaryPrimitives.WriteInt32LittleEndian(to[32..], MinAt);
        BinaryPrimitives.WriteInt32LittleEndian(to[36..], MaxAt);
        BinaryPrimitives.WriteDoubleLittleEndian(to[40..], First);
        BinaryPrimitives.WriteDoubleLittleEndian(to[48..], Last);
    }

    public static ChannelSummary Read(ReadOnlySpan<byte> from) => new(
        BinaryPrimitives.ReadInt32LittleEndian(from), BinaryPrimitives.ReadInt32LittleEndian(from[4..]),
        BinaryPrimitives.ReadDoubleLittleEndian(from[8..]), BinaryPrimitives.ReadDoubleLittleEndian(from[16..]),
        BinaryPrimitives.ReadDoubleLittleEndian(from[24..]), BinaryPrimitives.ReadInt32LittleEndian(from[32..]),
        BinaryPrimitives.ReadInt32LittleEndian(from[36..]), BinaryPrimitives.ReadDoubleLittleEndian(from[40..]),
        BinaryPrimitives.ReadDoubleLittleEndian(from[48..]));
}

/// <summary>Reads a chunk of <see cref="ChunkEncoder"/>. Keeps its buffers, so use one for many chunks.</summary>
internal sealed class ChunkDecoder
{
    private const int Block = 128;
    private const int MaxRows = 1 << 26;

    private double[][] _values = [];
    private int[] _counts = [];
    private long[] _ticks = [];
    private double[] _table = [];

    public int Rows { get; private set; }

    public int[] ChannelIds { get; private set; } = [];

    public int[][] Layouts { get; private set; } = [];

    public (int Layout, int Frames)[] Runs { get; private set; } = [];

    public int Frames { get; private set; }

    public ReadOnlySpan<long> FrameTicks => _ticks.AsSpan(0, Frames);

    public ReadOnlySpan<double> Values(int slot) => _values[slot].AsSpan(0, _counts[slot]);

    /// <summary>Every frame has every channel in the same order: the frame of value i of each channel is i.</summary>
    public bool IsRegular => Layouts.Length == 1 && Layouts[0].Length == ChannelIds.Length;

    /// <exception cref="InvalidDataException">The bytes are not a chunk, or are damaged.</exception>
    public void Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(bytes[^4..]) != ChunkEncoder.Crc(bytes[..^4]))
        {
            throw new InvalidDataException("A chunk of samples is damaged.");
        }

        var source = new ByteSource(bytes[..^4]);
        var version = source.Byte();
        if (version != ChunkEncoder.Version) { throw new InvalidDataException($"Unknown chunk version {version}."); }

        Rows = source.Count(MaxRows);
        Frames = source.Count(Rows);
        var channels = source.Count(Rows);
        if (ChannelIds.Length != channels) { ChannelIds = new int[channels]; }
        for (var i = 0; i < channels; i++) { ChannelIds[i] = source.Count(int.MaxValue); }

        var layouts = source.Count(Frames);
        if (Layouts.Length != layouts) { Layouts = new int[layouts][]; }
        for (var i = 0; i < layouts; i++)
        {
            var length = source.Count(channels);
            if (Layouts[i]?.Length != length) { Layouts[i] = new int[length]; }
            for (var j = 0; j < length; j++) { Layouts[i][j] = source.Count(channels - 1); }
        }

        var runs = source.Count(Frames);
        if (Runs.Length != runs) { Runs = new (int, int)[runs]; }
        if (_counts.Length < channels) { _counts = new int[channels]; }
        Array.Clear(_counts);
        var frames = 0;
        for (var i = 0; i < runs; i++)
        {
            var run = (Layout: source.Count(layouts - 1), Frames: source.Count(Frames));
            Runs[i] = run;
            frames += run.Frames;
            foreach (var slot in Layouts[run.Layout]) { _counts[slot] += run.Frames; }
        }

        if (frames != Frames) { throw new InvalidDataException("The frames of a chunk do not add up."); }

        DecodeTicks(ref source);
        if (_values.Length < channels) { Array.Resize(ref _values, channels); }
        for (var slot = 0; slot < channels; slot++)
        {
            if (_values[slot] is null || _values[slot].Length < _counts[slot]) { _values[slot] = new double[_counts[slot]]; }
            DecodeColumn(ref source, _values[slot].AsSpan(0, _counts[slot]));
        }
    }

    private void DecodeTicks(ref ByteSource source)
    {
        if (_ticks.Length < Frames) { _ticks = new long[Frames]; }
        var ticks = _ticks.AsSpan(0, Frames);
        ticks[0] = source.Int64();
        if (Frames == 1) { return; }

        if (source.Byte() == 0)
        {
            var step = source.VarInt();
            var exceptions = source.Count(Frames);
            var at = 0;
            for (var e = 0; e < exceptions; e++)
            {
                var next = at + source.Count(Frames);
                if (next >= Frames || next == at) { throw new InvalidDataException("A chunk has a time outside it."); }
                Fill(ticks, at + 1, next, step);
                ticks[next] = unchecked(ticks[next - 1] + step + source.VarInt());
                at = next;
            }

            Fill(ticks, at + 1, Frames, step);
            return;
        }

        var min = source.VarInt();
        var width = source.Byte();
        var bits = new BitReader(source.Take((int)(((Frames - 1) * (long)width + 7) / 8)));
        for (var i = 1; i < Frames; i++) { ticks[i] = unchecked(ticks[i - 1] + min + (long)bits.ReadWide(width)); }

        static void Fill(Span<long> ticks, int from, int to, long step)
        {
            var value = ticks[from - 1];
            for (var i = from; i < to; i++) { ticks[i] = value = unchecked(value + step); }
        }
    }

    private void DecodeColumn(ref ByteSource source, Span<double> values)
    {
        switch (source.Byte())
        {
            case ChunkEncoder.Raw:
                var raw = source.Take(values.Length * 8);
                for (var i = 0; i < values.Length; i++) { values[i] = BinaryPrimitives.ReadDoubleLittleEndian(raw[(i * 8)..]); }
                return;
            case ChunkEncoder.Constant:
                values.Fill(source.Double());
                return;
            case ChunkEncoder.Single:
                var singles = source.Take(values.Length * 4);
                for (var i = 0; i < values.Length; i++) { values[i] = BinaryPrimitives.ReadSingleLittleEndian(singles[(i * 4)..]); }
                return;
            case ChunkEncoder.Table:
                break;
            default:
                throw new InvalidDataException("A chunk has values of an unknown kind.");
        }

        var count = source.Count(values.Length);
        if (_table.Length < count) { _table = new double[count]; }
        var table = _table.AsSpan(0, count);
        if (source.Byte() == 0)
        {
            foreach (ref var entry in table) { entry = source.Double(); }
        }
        else
        {
            var first = table[0] = source.Double();
            var step = source.Double();
            long place = 0;
            for (var i = 1; i < count; i++)
            {
                place += (long)source.VarUInt();
                // Fused, so that every processor and compiler rounds it in the same way.
                table[i] = ChunkEncoder.FromOrdered(unchecked(
                    ChunkEncoder.Ordered(Math.FusedMultiplyAdd(place, step, first)) + source.VarInt()));
            }
        }

        var steps = source.Byte() == 1;
        var previous = 0;
        for (var from = 0; from < values.Length; from += Block)
        {
            var block = values.Slice(from, Math.Min(Block, values.Length - from));
            var min = (uint)source.VarUInt();
            var width = source.Byte();
            if (width > 32) { throw new InvalidDataException("A chunk has values of an unknown width."); }
            var bits = new BitReader(source.Take((block.Length * width + 7) / 8));
            if (steps)
            {
                for (var i = 0; i < block.Length; i++)
                {
                    var zigzag = bits.Read(width) + min;
                    previous += (int)(zigzag >> 1) ^ -(int)(zigzag & 1);
                    block[i] = table[previous];
                }
            }
            else
            {
                for (var i = 0; i < block.Length; i++) { block[i] = table[(int)(bits.Read(width) + min)]; }
            }
        }
    }
}

internal sealed class ByteSink(int capacity)
{
    private byte[] _bytes = new byte[capacity];

    public int Length { get; private set; }

    public ReadOnlySpan<byte> Written => _bytes.AsSpan(0, Length);

    public void Clear() => Length = 0;

    public void Truncate(int length) => Length = length;

    public Span<byte> Reserve(int count)
    {
        if (Length + count > _bytes.Length) { Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, Length + count)); }
        var span = _bytes.AsSpan(Length, count);
        Length += count;
        return span;
    }

    public void Byte(byte value) => Reserve(1)[0] = value;

    public void UInt32(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), value);

    public void Int64(long value) => BinaryPrimitives.WriteInt64LittleEndian(Reserve(8), value);

    public void Double(double value) => BinaryPrimitives.WriteInt64LittleEndian(Reserve(8), BitConverter.DoubleToInt64Bits(value));

    public void VarInt(long value) => VarUInt((ulong)((value << 1) ^ (value >> 63)));

    public void VarUInt(ulong value)
    {
        while (value >= 0x80)
        {
            Byte((byte)(value | 0x80));
            value >>= 7;
        }

        Byte((byte)value);
    }
}

internal ref struct ByteSource(ReadOnlySpan<byte> bytes)
{
    private ReadOnlySpan<byte> _bytes = bytes;

    public ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > _bytes.Length) { throw new InvalidDataException("A chunk of samples is too short."); }
        var taken = _bytes[..count];
        _bytes = _bytes[count..];
        return taken;
    }

    public byte Byte() => Take(1)[0];

    public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

    public double Double() => BitConverter.Int64BitsToDouble(Int64());

    public long VarInt()
    {
        var value = VarUInt();
        return (long)(value >> 1) ^ -(long)(value & 1);
    }

    public ulong VarUInt()
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = Byte();
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) { return value; }
        }

        throw new InvalidDataException("A chunk has a number that is too long.");
    }

    public int Count(int max)
    {
        var value = VarUInt();
        return value <= (ulong)Math.Max(0, max) ? (int)value : throw new InvalidDataException("A chunk has a count that cannot be.");
    }
}

internal struct BitWriter(ByteSink sink)
{
    private ulong _held;
    private int _count;

    public void Write(ulong value, int width)
    {
        if (width == 0) { return; }
        _held |= value << _count;
        if (_count + width < 64)
        {
            _count += width;
            return;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(sink.Reserve(8), _held);
        var used = 64 - _count;
        _held = used == 64 ? 0 : value >> used;
        _count = width - used;
    }

    public void Flush()
    {
        for (; _count > 0; _count -= 8, _held >>= 8) { sink.Byte((byte)_held); }
        _count = 0;
        _held = 0;
    }
}

internal ref struct BitReader(ReadOnlySpan<byte> bytes)
{
    private readonly ReadOnlySpan<byte> _bytes = bytes;
    private ulong _held;
    private int _count;
    private int _at;

    /// <summary>Up to 32 bits.</summary>
    public uint Read(int width)
    {
        if (_count < width)
        {
            if (_at + 4 <= _bytes.Length)
            {
                _held |= (ulong)BinaryPrimitives.ReadUInt32LittleEndian(_bytes[_at..]) << _count;
                _at += 4;
                _count += 32;
            }
            else
            {
                while (_count < width) { _held |= (ulong)_bytes[_at++] << _count; _count += 8; }
            }
        }

        var value = (uint)(_held & ((1UL << width) - 1));
        _held >>= width;
        _count -= width;
        return value;
    }

    public ulong ReadWide(int width) => width <= 32 ? Read(width) : Read(32) | ((ulong)Read(width - 32) << 32);
}
