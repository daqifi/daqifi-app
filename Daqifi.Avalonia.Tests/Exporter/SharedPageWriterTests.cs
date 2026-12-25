using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Daqifi.Core.Export;
using Daqifi.Desktop.Exporter.SharedPage;
using Daqifi.Desktop.Logger;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// The bytes of a recording as a web page. The reader here does in C# what <c>page.js</c> does in the browser,
/// from the layout that <see cref="SharedPageEncoder"/> documents, so the numbers in the file are checked bit for bit.
/// </summary>
public sealed class SharedPageWriterTests
{
    private static readonly DateTime Start = new(2026, 6, 1, 9, 0, 0);

    public static TheoryData<string, double[]> Signals()
    {
        var random = new Random(1);
        double[] Make(int count, Func<int, double> value) => [.. Enumerable.Range(0, count).Select(value)];
        double Adc(double part, int bits) => Math.Round(part * ((1 << bits) - 1)) / ((1 << bits) - 1) * 5.0;
        return new TheoryData<string, double[]>
        {
            { "one value", [1.5] },
            { "constant", Make(1000, _ => 0.1) },
            { "digital", Make(1000, i => i / 7 % 2) },
            { "12 bits, slow", Make(5000, i => Adc(0.5 + (Math.Sin(i / 500.0) / 2), 12)) },
            { "12 bits, noise", Make(5000, _ => Adc(random.NextDouble(), 12)) },
            { "18 bits, noise", Make(20000, _ => Adc(random.NextDouble(), 18)) },
            { "±10 V, 18 bits", Make(20000, _ => (Adc(random.NextDouble(), 18) * 4) - 10) },
            { "scaled with an offset", Make(20000, _ => (Adc(random.NextDouble(), 12) * 1.8 * 37.7) + 32.123) },
            { "no grid", Make(3000, _ => random.NextDouble()) },
            { "special", [0.0, -0.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity, double.MaxValue, double.Epsilon, -1, double.MinValue] },
            // A NaN with other bits, and a grid that has values far from its line.
            { "strange bits", Make(400, i => i % 97 == 5 ? BitConverter.Int64BitsToDouble(0x7FF8000000000123) : i) },
            { "grid through zero", Make(400, i => (i - 200) * 0.1) },
        };
    }

    [Theory]
    [MemberData(nameof(Signals))]
    public void Each_value_comes_back_bit_for_bit(string signal, double[] values)
    {
        foreach (var missing in new[] { false, true })
        {
            var present = values.Select((_, i) => !missing || i % 3 != 1).ToArray();
            var read = PageFile.Values(SharedPageEncoder.Values(values, present), values.Length);

            for (var i = 0; i < values.Length; i++)
            {
                Assert.True(present[i] == read[i].HasValue, $"{signal}: row {i}");
                if (read[i] is { } value) { Assert.Equal(BitConverter.DoubleToInt64Bits(values[i]), BitConverter.DoubleToInt64Bits(value)); }
            }
        }
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(5000, 3)]
    [InlineData(5000, 100_000)]
    [InlineData(5000, 900_000_000_000_000 / 5000)]
    public void Each_time_comes_back(int count, long jitter)
    {
        var random = new Random(2);
        var ticks = new long[count];
        ticks[0] = 12_345;
        for (var i = 1; i < count; i++) { ticks[i] = ticks[i - 1] + 10_000 + random.NextInt64(jitter + 1); }

        Assert.Equal(ticks, PageFile.Times(SharedPageEncoder.Times(ticks)));
    }

    /// <summary>Longer than one part, with a channel that has half the rate and a pause.</summary>
    [Fact]
    public async Task The_file_has_each_sample()
    {
        var rows = SharedPageEncoder.ROWS_PER_PART + 5000;
        var samples = new List<SampleRow>();
        for (var i = 0; i < rows; i++)
        {
            var ticks = Start.Ticks + (i * 10_000L) + (i > 20_000 ? TimeSpan.TicksPerMinute : 0);
            samples.Add(new SampleRow(ticks, Key("AI0"), Math.Sin(i)));
            if (i % 2 == 0) { samples.Add(new SampleRow(ticks, Key("AI1"), i % 4096 / 819.0)); }
        }

        var page = await WriteAsync(new Source([Channel("AI0"), Channel("AI1")], samples));

        Assert.Equal(samples, page.Samples(Start.Ticks, [Key("AI0"), Key("AI1")]));
        Assert.Contains("1 time without readings", page.Html);
    }

    /// <summary>The gaps of a channel are its own. Only the channels of one board share them.</summary>
    [Fact]
    public async Task A_channel_without_a_gap_does_not_get_the_gap_of_the_channel_before_it()
    {
        var channels = new[] { Channel("AI0"), Channel("AI1"), Channel("AI0", "2"), Channel("AI1", "2") };
        var samples = new List<SampleRow>();
        for (var i = 0; i < 2000; i++)
        {
            samples.AddRange(channels.Where(c => c.DeviceSerialNumber == "2" || i is < 500 or >= 1500)
                .Select(c => new SampleRow(Start.Ticks + (i * 10_000L), c.Key, i)));
        }

        var page = await WriteAsync(new Source(channels, samples));

        double[] gap = [499 * 10_000, 1500 * 10_000];
        Assert.Equal([gap, gap, [], []], Enumerable.Range(0, 4).Select(page.Gaps));
    }

    /// <summary>Two boards that say no serial number are still two boards.</summary>
    [Fact]
    public async Task Each_board_without_a_serial_number_has_its_own_number()
    {
        var channels = new[] { new ChannelDescriptor("Left", "", "AI0", ChannelType.Analog), new ChannelDescriptor("Right", "", "AI0", ChannelType.Analog) };

        var page = await WriteAsync(new Source(channels, [.. channels.Select(c => new SampleRow(Start.Ticks, c.Key, 1))]));

        var text = WebUtility.HtmlDecode(page.Html);
        Assert.Contains("Board 1 · AI0", text);
        Assert.Contains("Board 2 · AI0", text);
    }

    /// <summary>A name is text from a user, and the file goes to somebody else.</summary>
    [Theory]
    [InlineData("</script><script>alert(1)</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("<!--#PARTS--><!--")]
    [InlineData("\" onmouseover=\"alert(1)")]
    [InlineData("Pump \u202Etxt.exe \uD800 \0")]
    public async Task A_name_stays_text(string name)
    {
        var normal = await WriteAsync(Small("AI0"), "Pump test");
        var page = await WriteAsync(Small(name), name);

        string[] Tags(PageFile file) => [.. Regex.Matches(file.Html[file.Html.IndexOf("<section id=\"plain\">", StringComparison.Ordinal)..], "<[^>]*>").Select(m => m.Value)];
        Assert.Equal(Tags(normal), Tags(page));
        Assert.DoesNotContain(name, page.Html);
        Assert.DoesNotContain('\u202E', page.Html);
        Assert.Equal(normal.Samples(0, ["k"]).Count, page.Samples(0, ["k"]).Count);
    }

    /// <summary>The policy lets the page run its own script and style and refuses each request.</summary>
    [Fact]
    public async Task The_policy_names_the_script_and_the_style_of_the_file_and_nothing_else()
    {
        var html = (await WriteAsync(Small("AI0"))).Html;
        string Only(string pattern) => Assert.Single(Regex.Matches(html, pattern, RegexOptions.Singleline)).Groups[1].Value;
        string Hash(string text) => "sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        Assert.Equal(
            $"default-src 'none'; script-src '{Hash(Only("<script>(.*?)</script>"))}'; style-src '{Hash(Only("<style>(.*?)</style>"))}'; "
            + "img-src data:; base-uri 'none'; form-action 'none'",
            Only("<meta http-equiv=\"Content-Security-Policy\" content=\"([^\"]*)\">"));
        Assert.DoesNotContain("http://", html);
        Assert.DoesNotContain("https://", html);
        Assert.True(html.IndexOf("Content-Security-Policy", StringComparison.Ordinal) < html.IndexOf("<title>", StringComparison.Ordinal));
    }

    private static string Key(string name) => Channel(name).Key;

    private static ChannelDescriptor Channel(string name, string serial = "1") => new("", serial, name, ChannelType.Analog);

    private static Source Small(string name) =>
        new([Channel(name)], [.. Enumerable.Range(0, 50).Select(i => new SampleRow(Start.Ticks + (i * 10_000L), Key(name), i))]);

    private static async Task<PageFile> WriteAsync(Source source, string title = "Pump test")
    {
        using var output = new MemoryStream();
        using var scratch = new MemoryStream();
        var boards = source.Channels.Select(c => c.DeviceSerialNumber).Distinct()
            .Select(serial => new SessionDeviceMetadata { DeviceSerialNo = serial, DeviceName = "", SamplingFrequencyHz = 1000 });
        var result = await new SharedPageWriter(source, boards, new SharedPageOptions { Title = title }).WriteAsync(output, scratch);

        Assert.Equal(output.Length, result!.Bytes);
        return new PageFile(Encoding.UTF8.GetString(output.ToArray()));
    }

    private sealed class Source(IReadOnlyList<ChannelDescriptor> channels, IReadOnlyList<SampleRow> samples) : ISampleSource
    {
        public IReadOnlyList<ChannelDescriptor> Channels => channels;
        public string? ValueUnit => null;
        public ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<long?>(samples.Count);

        public async IAsyncEnumerable<SampleRow> StreamSamplesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            foreach (var sample in samples) { yield return sample; }
        }
    }
}

/// <summary>Reads a page, as <c>page.js</c> does.</summary>
internal sealed class PageFile(string html)
{
    internal string Html => html;

    /// <summary>The text of the file, and the text of each compressed block in it.</summary>
    internal string Everything()
    {
        var blocks = Regex.Matches(html, "H4sI[A-Za-z0-9+/=]+").Select(m => Encoding.UTF8.GetString(Unpack(Convert.FromBase64String(m.Value)))).ToList();
        Assert.NotEmpty(blocks);
        return string.Join('\n', blocks.Prepend(html));
    }

    /// <summary>Both sides of each gap of a channel, in ticks since the start.</summary>
    internal double[] Gaps(int channel)
    {
        var lines = Regex.Match(html, "id=\"overview\">(.*?)</script>", RegexOptions.Singleline).Groups[1].Value.Split('\n');
        var line = lines[6 + (3 * channel)];
        if (line == "=") { return Gaps(channel - 1); }
        if (line.Length == 0) { return []; }

        var bytes = Unpack(Convert.FromBase64String(line));
        return MemoryMarshal.Cast<byte, double>(bytes.Select((_, i) => bytes[(i % 8 * (bytes.Length / 8)) + (i / 8)]).ToArray()).ToArray();
    }

    internal List<SampleRow> Samples(long startTicks, string[] keys)
    {
        var samples = new List<SampleRow>();
        foreach (Match part in Regex.Matches(html, "<script type=\"text/plain\" id=\"p\\d+\">(.*?)</script>", RegexOptions.Singleline))
        {
            var blocks = part.Groups[1].Value.Split('\n').Select(Convert.FromBase64String).ToList();
            var times = Times(blocks[0]);
            var channels = keys.Select((_, c) => Values(blocks[c + 1], times.Length)).ToList();
            for (var row = 0; row < times.Length; row++)
            {
                for (var c = 0; c < keys.Length; c++)
                {
                    if (channels[c][row] is { } value) { samples.Add(new SampleRow(startTicks + times[row], keys[c], value)); }
                }
            }
        }

        return samples;
    }

    internal static long[] Times(byte[] block)
    {
        var bytes = Unpack(block).AsSpan();
        var ticks = new long[BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..])];
        long at = (long)BinaryPrimitives.ReadDoubleLittleEndian(bytes[8..]), step = (long)BinaryPrimitives.ReadDoubleLittleEndian(bytes[16..]);
        int width = bytes[0];
        for (var i = 0; i < ticks.Length; i++)
        {
            if (i > 1)
            {
                var change = bytes[(24 + ((i - 2) * width))..];
                step += width == 2 ? BinaryPrimitives.ReadInt16LittleEndian(change)
                    : width == 4 ? BinaryPrimitives.ReadInt32LittleEndian(change) : (long)BinaryPrimitives.ReadDoubleLittleEndian(change);
            }

            if (i > 0) { at += step; }
            ticks[i] = at;
        }

        return ticks;
    }

    internal static double?[] Values(byte[] block, int rows)
    {
        var result = new double?[rows];
        if (block.Length == 0) { return result; }

        var bytes = Unpack(block);
        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8));
        var at = 16;
        T[] Take<T>(int length) where T : unmanaged
        {
            var width = Marshal.SizeOf<T>();
            var joined = new byte[length * width];
            for (var i = 0; i < joined.Length; i++) { joined[i] = bytes[at + (i % width * length) + (i / width)]; }
            at += joined.Length;
            return MemoryMarshal.Cast<byte, T>(joined).ToArray();
        }

        var places = Enumerable.Range(0, rows).ToArray();
        if (bytes[2] == 1)
        {
            places = [.. places.Where(row => (bytes[at + (row >> 3)] & (1 << (row & 7))) != 0)];
            at += (rows + 7) / 8;
        }

        Assert.Equal(count, places.Length);
        double[] readings;
        if (bytes[0] == 3) { readings = Take<double>(count); }
        else
        {
            var list = bytes[3] == 1 ? Grid() : Take<double>(size);
            var indexes = size == 1 ? new int[count] : bytes[0] == 1 ? [.. Take<byte>(count).Select(b => (int)b)] : Take<ushort>(count).Select(b => (int)b).ToArray();
            for (var i = 1; bytes[1] == 1 && i < count; i++) { indexes[i] = (indexes[i] + indexes[i - 1]) & (bytes[0] == 1 ? 0xFF : 0xFFFF); }
            readings = [.. indexes.Select(i => list[i])];
        }

        Assert.Equal(bytes.Length, at);
        for (var i = 0; i < count; i++) { result[places[i]] = readings[i]; }
        return result;

        double[] Grid()
        {
            var line = MemoryMarshal.Cast<byte, double>(bytes.AsSpan(at, 32)).ToArray();
            at += 32;
            var (free, off, list, place) = (Take<ushort>(size), Take<ushort>(size), new double[size], line[2] - 1);
            for (var i = 0; i < size; i++)
            {
                place += free[i] + 1;
                var away = off[i] % 2 == 1 ? -(off[i] + 1) / 2 : off[i] / 2;
                list[i] = BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(line[0] + (place * line[1])) + away);
            }

            var where = Take<ushort>((int)line[3]);
            foreach (var (i, value) in where.Zip(Take<double>(where.Length))) { list[i] = value; }
            return list;
        }
    }

    private static byte[] Unpack(byte[] block)
    {
        using var gzip = new GZipStream(new MemoryStream(block), CompressionMode.Decompress);
        using var bytes = new MemoryStream();
        gzip.CopyTo(bytes);
        return bytes.ToArray();
    }
}
