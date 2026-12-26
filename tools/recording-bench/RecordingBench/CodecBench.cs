using Daqifi.Desktop.Logger;
using System.Diagnostics;
using System.IO.Compression;

namespace RecordingBench;

/// <summary>The size and the speed of one value or chunk format, with no store around it.</summary>
internal static class CodecBench
{
    public static void Run()
    {
        Console.WriteLine("| set | frames | codec B/sample | +Deflate fastest | +Brotli 1 | +Brotli 4 | XOR+shuffle+Deflate | ADC counts, steps+shuffle+Deflate | encode Msamples/s | verified | decode Msamples/s |");
        Console.WriteLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var set in new[] { "typical", "scaled", "wide", "random" })
        {
            foreach (var frames in new[] { 352, 1024, 4096, 16384 }) { One(set, frames); }
        }
    }

    private static void One(string set, int frames)
    {
        const int C = Generator.Channels;
        var chunks = Math.Max(2, 400_000 / frames);
        var generator = new Generator(set, 3518);
        var ticks = new long[frames];
        var values = new double[frames * C];
        var encoder = new SampleChunkEncoder();
        var decoder = new SampleChunkDecoder();
        long plain = 0, deflate = 0, brotli1 = 0, brotli4 = 0, xor = 0, counts = 0;
        double encodeSeconds = 0, verifiedSeconds = 0, decodeSeconds = 0;
        for (var n = 0; n < chunks; n++)
        {
            generator.Next(ticks, values);
            var start = Stopwatch.GetTimestamp();
            encoder.Clear();
            for (var f = 0; f < frames; f++)
            {
                for (var c = 0; c < C; c++) { encoder.Add(ticks[f], c, values[f * C + c]); }
            }

            var bytes = encoder.EncodeUnchecked();
            encodeSeconds += Stopwatch.GetElapsedTime(start).TotalSeconds;
            start = Stopwatch.GetTimestamp();
            var verified = encoder.Encode(decoder);
            verifiedSeconds += Stopwatch.GetElapsedTime(start).TotalSeconds;
            if (!verified.AsSpan().SequenceEqual(bytes)) { throw new InvalidOperationException("Not exact."); }

            start = Stopwatch.GetTimestamp();
            for (var i = 0; i < 4; i++) { decoder.Decode(bytes); }
            decodeSeconds += Stopwatch.GetElapsedTime(start).TotalSeconds / 4;
            for (var c = 0; c < C; c++)
            {
                var column = decoder.Values(c);
                for (var f = 0; f < frames; f++)
                {
                    if (BitConverter.DoubleToInt64Bits(column[f]) != BitConverter.DoubleToInt64Bits(values[f * C + c]))
                    {
                        throw new InvalidOperationException("Not exact.");
                    }
                }
            }

            plain += bytes.Length;
            if (n % 8 != 0) { continue; }
            deflate += 8 * Deflate(bytes);
            brotli1 += 8 * Brotli(bytes, 1);
            brotli4 += 8 * Brotli(bytes, 4);
            xor += 8 * XorShuffle(values, frames);
            if (set != "random") { counts += 8 * CountSteps(generator, (long)n * frames, frames); }
        }

        var samples = (double)chunks * frames * C;
        var rounded = Math.Ceiling(chunks / 8.0) * 8 * frames * C;
        Console.WriteLine(
            $"| {set} | {frames} | {plain / samples:0.00} | {deflate / rounded:0.00} | {brotli1 / rounded:0.00} | {brotli4 / rounded:0.00} | " +
            $"{xor / rounded:0.00} | {(set == "random" ? "–" : $"{counts / rounded:0.00}")} | {samples / encodeSeconds / 1e6:0} | {samples / (encodeSeconds + verifiedSeconds) / 1e6:0} | {samples / decodeSeconds / 1e6:0} |");
    }

    private static long Deflate(byte[] bytes)
    {
        using var to = new MemoryStream();
        using (var stream = new DeflateStream(to, CompressionLevel.Fastest, leaveOpen: true)) { stream.Write(bytes); }
        return to.Length;
    }

    private static long Brotli(byte[] bytes, int quality)
    {
        var to = new byte[BrotliEncoder.GetMaxCompressedLength(bytes.Length)];
        BrotliEncoder.TryCompress(bytes, to, out var written, quality, 22);
        return written;
    }

    /// <summary>The usual way with no knowledge of the values: XOR with the one before, bytes by place, Deflate.</summary>
    private static long XorShuffle(double[] values, int frames)
    {
        const int C = Generator.Channels;
        var bytes = new byte[frames * C * 8];
        var at = 0;
        for (var c = 0; c < C; c++)
        {
            for (var b = 0; b < 8; b++)
            {
                long previous = 0;
                for (var f = 0; f < frames; f++)
                {
                    var bits = BitConverter.DoubleToInt64Bits(values[f * C + c]);
                    bytes[at++] = (byte)((bits ^ previous) >> (b * 8));
                    previous = bits;
                }
            }
        }

        return Deflate(bytes);
    }

    /// <summary>What a store could reach if Core also gave the integer ADC counts, with the usual way for integers.</summary>
    private static long CountSteps(Generator generator, long first, int frames)
    {
        const int C = Generator.Channels;
        var counts = new int[frames * C];
        generator.Counts(first, counts);
        var bytes = new byte[frames * C * 4];
        for (var c = 0; c < C; c++)
        {
            var previous = 0;
            for (var f = 0; f < frames; f++)
            {
                var step = counts[f * C + c] - previous;
                previous += step;
                var zigzag = (uint)((step << 1) ^ (step >> 31));
                for (var b = 0; b < 4; b++) { bytes[(c * 4 + b) * frames + f] = (byte)(zigzag >> (8 * b)); }
            }
        }

        return Deflate(bytes);
    }
}
