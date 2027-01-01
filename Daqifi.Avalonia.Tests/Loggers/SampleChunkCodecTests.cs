using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>A chunk gives back each row that it got: the time, the channel, each bit of the value, and the order.</summary>
public sealed class SampleChunkCodecTests
{
    /// <summary>
    /// 400 random recordings, with what a recording can hold and what it should not: infinities, -0.0,
    /// subnormals, every kind of NaN, one time for all, a clock that goes back or overflows, channels that miss
    /// samples, change their order, or come two times in one frame.
    /// </summary>
    [Fact]
    public void Every_row_comes_back_bit_for_bit()
    {
        var encoder = new SampleChunkEncoder();
        var decoder = new SampleChunkDecoder();
        for (var seed = 0; seed < 400; seed++)
        {
            var written = RandomRows(new Random(seed));
            var read = new List<(long, int, double)>();
            decoder.Decode(Encode(encoder, decoder, written));
            decoder.AddRowsTo(read);

            Assert.Equal(written.Count, decoder.Rows);
            Assert.True(written.Select(Bits).SequenceEqual(read.Select(Bits)), $"seed {seed}");
        }
    }

    /// <summary>The steps differ by up to <paramref name="bits"/> bits: with more than 32, a time is stored in two parts.</summary>
    [Theory]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(40)]
    public void Times_with_long_gaps_all_over_come_back(int bits)
    {
        var random = new Random(bits);
        var ticks = 638_000_000_000_000_000L;
        var rows = new List<(long Ticks, int Channel, double Value)>();
        for (var i = 0; i < 500; i++)
        {
            ticks += i switch { 0 => 0, 1 => 1, 2 => (1L << bits - 1) + 1, _ => 1 + random.NextInt64(1L << bits - 1) };
            rows.Add((ticks, 1, i));
        }

        var decoder = new SampleChunkDecoder();
        var read = new List<(long, int, double)>();
        decoder.Decode(Encode(new SampleChunkEncoder(), decoder, rows));
        decoder.AddRowsTo(read);

        Assert.Equal(rows.Select(Bits), read.Select(Bits));
    }

    /// <summary>What <see cref="SampleChunkEncoder.Encode(SampleChunkDecoder)"/> does when a packed channel does not come back.</summary>
    [Fact]
    public void A_channel_that_is_stored_raw_comes_back_and_takes_more_space()
    {
        var encoder = new SampleChunkEncoder();
        var decoder = new SampleChunkDecoder();
        for (var seed = 0; seed < 20; seed++)
        {
            var rows = FixedRows(seed);
            var packed = Encode(encoder, decoder, rows);
            var raw = encoder.EncodeUnchecked([0, 300]);
            Assert.True(raw.Length > packed.Length);

            var read = new List<(long, int, double)>();
            decoder.Decode(raw);
            decoder.AddRowsTo(read);
            Assert.Equal(rows.Select(Bits), read.Select(Bits));
        }
    }

    /// <summary>The columns of the other channels are skipped, and nothing in them moves the wanted one.</summary>
    [Fact]
    public void One_channel_comes_back_without_the_others()
    {
        var encoder = new SampleChunkEncoder();
        var decoder = new SampleChunkDecoder();
        for (var seed = 0; seed < 200; seed++)
        {
            var written = RandomRows(new Random(seed));
            var bytes = Encode(encoder, decoder, written);
            var channels = written.Select(row => row.Channel).Distinct().ToArray();
            foreach (var only in channels.Select(channel => new[] { channel }).Append(channels[..^(channels.Length / 2)]).Append([-5]))
            {
                var read = new List<(long, int, double)>();
                decoder.Decode(bytes, only);
                decoder.AddRowsTo(read, only);
                Assert.True(written.Where(row => only.Contains(row.Channel)).Select(Bits).SequenceEqual(read.Select(Bits)), $"seed {seed}");
            }
        }
    }

    [Fact]
    public void A_damaged_chunk_is_refused_and_never_read_as_other_samples()
    {
        var encoder = new SampleChunkEncoder();
        var decoder = new SampleChunkDecoder();
        for (var seed = 0; seed < 100; seed++)
        {
            var random = new Random(seed);
            var bytes = Encode(encoder, decoder, RandomRows(random));
            for (var i = 0; i < 20; i++)
            {
                var damaged = random.Next(2) == 0 ? bytes[..random.Next(bytes.Length)] : bytes.ToArray();
                if (damaged.Length == bytes.Length) { damaged[random.Next(bytes.Length)] ^= (byte)(1 << random.Next(8)); }
                Assert.Throws<InvalidDataException>(() => decoder.Decode(damaged));
            }
        }
    }

    /// <summary>
    /// The bytes that version 1 has. They are on the disks of users, and every platform must read what another
    /// one wrote. If this test fails, do not change the bytes here: read the remarks of <see cref="SampleChunkEncoder"/>.
    /// </summary>
    [Fact]
    public void Version_1_does_not_change()
    {
        // Two frames of an ADC channel on a grid and a digital channel, a frame without the digital one
        // after a gap, and a last frame.
        (long, int, double)[] rows =
        [
            (1000, 7, 0.1), (1000, 9, 1), (1010, 7, 0.1 + 0.2), (1010, 9, 1), (1090, 7, 0.5), (1100, 7, 0.1), (1100, 9, 0),
        ];
        var decoder = new SampleChunkDecoder();
        var bytes = Encode(new SampleChunkEncoder(), decoder, rows);
        Assert.Equal(GoldenBytes, Convert.ToHexString(bytes));

        var read = new List<(long, int, double)>();
        decoder.Decode(Convert.FromHexString(GoldenBytes));
        decoder.AddRowsTo(read);
        Assert.Equal(rows.Select(Bits), read.Select(Bits));

        // A longer one, for each way to store times and values.
        var all = new List<byte>();
        for (var seed = 0; seed < 20; seed++) { all.AddRange(Encode(new SampleChunkEncoder(), decoder, FixedRows(seed))); }
        Assert.Equal(GoldenHash, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(all.ToArray()))[..16]);
    }

    private const string GoldenBytes =
        "01070402070902020001010003000201010001E803000000000000001401028C010203019A999" +
        "9999999B93F9A9999999999C93F0100010000000224030000803F0000803F0000000022385A39";
    private const string GoldenHash = "B45F7C312CCEC93F";

    /// <summary>The size is the reason for the format, so a change that makes it worse must fail.</summary>
    [Fact]
    public void An_ADC_recording_needs_less_than_2_bytes_for_each_sample()
    {
        const int frames = 4096, channels = 16;
        var random = new Random(1);
        var encoder = new SampleChunkEncoder();
        for (var f = 0; f < frames; f++)
        {
            for (var c = 0; c < channels; c++)
            {
                var noise = random.NextDouble() + random.NextDouble() + random.NextDouble() - 1.5;
                var count = Math.Round(2000 + 1500 * Math.Sin(f * 0.002 * (c + 1)) + 3 * noise);
                encoder.Add(f * 2842L, c, (count / 4095 * 5 * 1.00237 + 0.00213) * 12.34);
            }
        }

        var size = encoder.Encode(new SampleChunkDecoder()).Length + encoder.Summary().Length;
        Assert.True(size < 2 * frames * channels, $"{size / (double)(frames * channels):0.00} bytes for each sample");
    }

    [Fact]
    public void The_summary_has_the_first_lowest_highest_and_last_sample_of_each_channel()
    {
        var encoder = new SampleChunkEncoder();
        Encode(encoder, new SampleChunkDecoder(), [(10, 5, 2), (10, 6, -1), (20, 5, 9), (30, 6, -7), (30, 5, 1), (40, 5, 3)]);
        var bytes = encoder.Summary();
        var all = SampleChunkSummary.ReadAll(bytes)!;
        Assert.Equal(2, all.Length);

        var five = all[0];
        Assert.Equal((5L, (10L, 2.0), (30L, 1.0), (20L, 9.0), (40L, 3.0)), (five.ChannelId, five.First, five.Min, five.Max, five.Last));
        var six = all[1];
        Assert.Equal((6L, (10L, -1.0), (30L, -7.0), (10L, -1.0), (30L, -7.0)), (six.ChannelId, six.First, six.Min, six.Max, six.Last));

        // The bytes are on the disks of users, so they must stay as they are.
        Assert.Equal("1726ED02", Convert.ToHexString(bytes.AsSpan(^4..)));
        for (var bit = 0; bit < bytes.Length * 8; bit++)
        {
            bytes[bit / 8] ^= (byte)(1 << bit % 8);
            Assert.Null(SampleChunkSummary.ReadAll(bytes));
            bytes[bit / 8] ^= (byte)(1 << bit % 8);
        }

        for (var length = 0; length < bytes.Length; length++) { Assert.Null(SampleChunkSummary.ReadAll(bytes.AsSpan(0, length))); }
    }

    private static (long, int, long) Bits((long Ticks, int Channel, double Value) row) =>
        (row.Ticks, row.Channel, BitConverter.DoubleToInt64Bits(row.Value));

    private static byte[] Encode(SampleChunkEncoder encoder, SampleChunkDecoder check, IEnumerable<(long, int, double)> rows)
    {
        encoder.Clear();
        foreach (var (ticks, channel, value) in rows) { encoder.Add(ticks, channel, value); }
        return encoder.Encode(check);
    }

    private static readonly double[] Odd =
    [
        0.0, -0.0, double.PositiveInfinity, double.NegativeInfinity, double.Epsilon, -double.Epsilon, double.MaxValue,
        double.MinValue, 2.2250738585072009e-308, 1, -1, 1e-300, 0.1, 1.0 / 3, double.NaN,
        BitConverter.Int64BitsToDouble(0x7FF8000000001234), BitConverter.Int64BitsToDouble(unchecked((long)0xFFF0000000000001)),
    ];

    /// <summary>Rows with no function of the processor's math library in them, so they are the same on each platform.</summary>
    private static List<(long, int, double)> FixedRows(int seed)
    {
        var rows = new List<(long, int, double)>();
        var state = (uint)seed + 1;
        uint Next(uint max) { state = state * 1664525 + 1013904223; return (state >> 8) % max; }
        var ticks = 638_000_000_000_000_000L;
        for (var f = 0; f < 300; f++)
        {
            ticks += seed % 3 == 0 ? Next(9000) : Next(50) == 0 ? 90_000 : 2842;
            for (var c = 0; c < 5; c++)
            {
                if (seed % 4 == 1 && Next(4) == 0) { continue; }
                rows.Add((ticks, c * 100, c switch
                {
                    0 => Next(4096) / 4095.0 * 5 * 1.00237 + 0.00213,
                    1 => Next(2),
                    2 => 3.25,
                    3 => Next(1 << 24) * 0.5f,
                    _ => Next(1 << 24) / 3.0,
                }));
            }
        }

        return rows;
    }

    internal static List<(long Ticks, int Channel, double Value)> RandomRows(Random random)
    {
        var rows = new List<(long Ticks, int Channel, double Value)>();
        var channels = random.Next(1, 40);
        var frames = random.Next(4) == 0 ? random.Next(1, 5) : random.Next(1, 700);
        var ids = Enumerable.Range(0, channels).Select(_ => random.Next(100_000)).Distinct().ToArray();
        var kinds = ids.Select(_ => random.Next(9)).ToArray();
        var scales = ids.Select(_ => (random.NextDouble() - 0.5) * Math.Pow(10, random.Next(-12, 12))).ToArray();
        var missing = random.Next(3) == 0 ? random.NextDouble() * 0.5 : 0;
        var steady = random.Next(3) > 0;
        var ticks = random.Next(6) switch { 0 => long.MinValue, 1 => long.MaxValue - 1000, 2 => 0L, _ => 638_000_000_000_000_000L };
        for (var f = 0; f < frames; f++)
        {
            ticks = unchecked(ticks + (steady && random.Next(100) > 0 ? 2842 : random.Next(8) switch
            {
                0 => 0, 1 => -random.Next(1_000_000), 2 => random.NextInt64(), _ => random.Next(5000),
            }));
            var backwards = random.Next(200) == 0;
            for (var i = 0; i < ids.Length; i++)
            {
                var c = backwards ? ids.Length - 1 - i : i;
                if (random.NextDouble() < missing) { continue; }
                var value = kinds[c] switch
                {
                    0 => scales[c],
                    1 => Odd[random.Next(Odd.Length)],
                    2 => random.Next(4096) / 4095.0 * 5 * scales[c] + scales[0],
                    3 => random.NextDouble() * scales[c],
                    4 => (float)(random.NextDouble() * scales[c]),
                    5 => random.Next(2),
                    6 => BitConverter.Int64BitsToDouble(random.NextInt64(long.MinValue, long.MaxValue)),
                    7 => (random.Next(20) - 10) * 0.1 + 0.3,
                    _ => Math.Log(random.Next(1, 60)) * scales[c],
                };
                rows.Add((ticks, ids[c], value));
                if (random.Next(1000) == 0) { rows.Add((ticks, ids[c], value + 1)); }
            }
        }

        if (rows.Count == 0) { rows.Add((ticks, 3, 1.5)); }
        return rows;
    }
}
