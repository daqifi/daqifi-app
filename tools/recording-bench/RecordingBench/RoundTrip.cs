using Daqifi.Desktop.Logger;
namespace RecordingBench;

/// <summary>
/// Criterion 12: rows that a recording can hold but should not surprise the codec. Every row must come
/// back with the same tick, channel and bits, in the same order. Damaged bytes must be refused.
/// </summary>
internal static class RoundTrip
{
    public static void Run(int rounds)
    {
        var encoder = new SampleChunkEncoder();
        var decoder = new SampleChunkDecoder();
        long rows = 0, damaged = 0;
        for (var round = 0; round < rounds; round++)
        {
            var random = new Random(round);
            var written = Make(random);
            encoder.Clear();
            for (var i = 0; i < written.Count; i++)
            {
                encoder.Add(written[i].Ticks, written[i].Channel, written[i].Value);
                // An encode in the middle must not change the chunk that follows.
                if (random.Next(500) == 0) { Compare(written, i + 1, encoder.EncodeUnchecked(), decoder, round); }
            }

            var plain = encoder.EncodeUnchecked();
            Compare(written, written.Count, plain, decoder, round);
            if (!plain.AsSpan().SequenceEqual(encoder.Encode(decoder))) { throw new InvalidOperationException($"Round {round}: a channel fell back to raw."); }
            rows += written.Count;

            for (var i = 0; i < 20; i++)
            {
                var bad = plain.ToArray();
                if (random.Next(2) == 0) { bad[random.Next(bad.Length)] ^= (byte)(1 << random.Next(8)); }
                else { bad = bad[..random.Next(bad.Length)]; }
                try { decoder.Decode(bad); } catch (InvalidDataException) { damaged++; continue; }
                throw new InvalidOperationException($"Round {round}: damaged bytes were read.");
            }
        }

        Console.WriteLine($"round trip,rounds,{rounds},rows,{rows},damaged-chunks-refused,{damaged}");
    }

    private static void Compare(List<(long Ticks, int Channel, double Value)> written, int count, byte[] bytes, SampleChunkDecoder decoder, int round)
    {
        decoder.Decode(bytes);
        var next = new int[decoder.ChannelIds.Length];
        int row = 0, frame = 0;
        foreach (var (layout, frames) in decoder.Runs)
        {
            for (var f = 0; f < frames; f++, frame++)
            {
                foreach (var slot in decoder.Layouts[layout])
                {
                    var (ticks, channel, value) = written[row++];
                    if (decoder.FrameTicks[frame] != ticks || decoder.ChannelIds[slot] != channel ||
                        BitConverter.DoubleToInt64Bits(decoder.Values(slot)[next[slot]++]) != BitConverter.DoubleToInt64Bits(value))
                    {
                        throw new InvalidOperationException($"Round {round}: row {row - 1} did not come back.");
                    }
                }
            }
        }

        if (row != count) { throw new InvalidOperationException($"Round {round}: {row} rows came back, not {count}."); }
    }

    private static readonly double[] Odd =
    [
        0.0, -0.0, double.PositiveInfinity, double.NegativeInfinity, double.Epsilon, -double.Epsilon, double.MaxValue,
        double.MinValue, 2.2250738585072009e-308, 1, -1, 1e-300, 0.1, 1.0 / 3, double.NaN,
        BitConverter.Int64BitsToDouble(0x7FF8000000001234), BitConverter.Int64BitsToDouble(unchecked((long)0xFFF0000000000001)),
    ];

    private static List<(long Ticks, int Channel, double Value)> Make(Random random)
    {
        var rows = new List<(long Ticks, int Channel, double Value)>();
        var channels = random.Next(1, 40);
        var frames = random.Next(4) == 0 ? random.Next(1, 5) : random.Next(1, 1500);
        var ids = Enumerable.Range(0, channels).Select(_ => random.Next(100_000)).Distinct().ToArray();
        var kinds = ids.Select(_ => random.Next(9)).ToArray();
        var scales = ids.Select(_ => (random.NextDouble() - 0.5) * Math.Pow(10, random.Next(-12, 12))).ToArray();
        var missing = random.Next(3) == 0 ? random.NextDouble() * 0.5 : 0;
        var steady = random.Next(3) > 0;
        var ticks = random.Next(6) switch { 0 => long.MinValue, 1 => long.MaxValue - 1000, 2 => 0L, _ => DateTime.Now.Ticks };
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
                // The same channel twice at one time, as a repeated device message gives.
                if (random.Next(1000) == 0) { rows.Add((ticks, ids[c], value + 1)); }
            }
        }

        if (rows.Count == 0) { rows.Add((ticks, 3, 1.5)); }
        return rows;
    }
}
