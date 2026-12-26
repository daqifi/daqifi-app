using System.Diagnostics;
using System.Globalization;
using System.Text;
using Daqifi.Core.Export;

namespace RecordingBench;

/// <summary>The measures of one candidate. Each line of output is "candidate,set,minutes,measure,value".</summary>
internal static class Measure
{
    private const int Hz = 3518, FramesInCommit = 352, Parts = 2000;

    internal static void Report(string id, string set, double minutes, string measure, double value) =>
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{id},{set},{minutes},{measure},{value:0.####}"));

    /// <summary>Write, size, plot, delete. <paramref name="export"/> also exports, which is slow.</summary>
    public static void All(string id, string set, double minutes, string root, bool export)
    {
        var folder = Path.Combine(root, $"{id}-{set}-{minutes}-{Environment.ProcessId}");
        try
        {
            using var store = Store.Create(id, folder);

            // Other recordings before and after, so a delete is from the middle of the store.
            Write(store, 1, set, 0.2, null);
            store.GiveSpaceBack();
            var before = store.DiskBytes();
            var commits = new List<double>();
            var frames = Write(store, 2, set, minutes, commits);
            store.GiveSpaceBack();
            var samples = (double)frames * Generator.Channels;
            var size = store.DiskBytes() - before;
            Write(store, 3, set, 0.2, null);
            store.GiveSpaceBack();

            commits.Sort();
            Report(id, set, minutes, "bytes-per-sample", size / samples);
            Report(id, set, minutes, "write-samples-per-s", samples / commits.Sum() * 1000);
            Report(id, set, minutes, "write-x-load", samples / commits.Sum() * 1000 / (Hz * Generator.Channels));
            Report(id, set, minutes, "commit-median-ms", commits[commits.Count / 2]);
            Report(id, set, minutes, "commit-p99-ms", commits[(int)(commits.Count * 0.99)]);
            Report(id, set, minutes, "commit-max-ms", commits[^1]);

            List<(long Ticks, double Value)>[] picture = [];
            for (var i = 0; i < 3; i++) { Report(id, set, minutes, "first-picture-ms", Time(() => picture = store.FirstPicture(2))); }
            Bucket[][] envelope = [];
            for (var i = 0; i < 3; i++) { Report(id, set, minutes, "exact-picture-ms", Time(() => envelope = store.Envelope(2, Parts))); }
            Report(id, set, minutes, "exact-picture-hash", Hash(envelope));
            CheckFirstPicture(picture, envelope, store.FirstPictureHasPeaks);
            Report(id, set, minutes, "first-picture-points", picture.Sum(points => points.Count));

            if (export) { Export(store.Source(2), id, set, minutes, folder + ".csv"); }

            var all = store.DiskBytes();
            var delete = Time(() => store.Delete(2));
            Report(id, set, minutes, "delete-ms", delete);
            Report(id, set, minutes, "space-back-ms", delete + Time(store.GiveSpaceBack));
            Report(id, set, minutes, "space-back-percent", 100.0 * (all - store.DiskBytes()) / size);
            Verify(store, 1, set, Frames(0.2));
            Verify(store, 3, set, Frames(0.2));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Each channel must have points, inside of the range of the exact picture, and in time order.</summary>
    private static void CheckFirstPicture(List<(long Ticks, double Value)>[] picture, Bucket[][] exact, bool hasPeaks)
    {
        for (var c = 0; c < Generator.Channels; c++)
        {
            var parts = exact[c].Where(part => part.Count > 0).ToList();
            double low = parts.Min(part => part.Min), high = parts.Max(part => part.Max);
            double pictureLow = picture[c].Min(point => point.Value), pictureHigh = picture[c].Max(point => point.Value);
            var isInOrder = picture[c].Zip(picture[c].Skip(1)).All(pair => pair.First.Ticks <= pair.Second.Ticks);
            if (!isInOrder || pictureLow < low || pictureHigh > high || (hasPeaks && (pictureLow != low || pictureHigh != high)))
            {
                throw new InvalidOperationException($"The first picture of channel {c} is wrong: {pictureLow} to {pictureHigh}, and not {low} to {high}.");
            }
        }
    }

    /// <summary>Criterion 4: the load of a real recording, one commit each 100 ms, beside a reader.</summary>
    public static void Paced(string id, string set, int seconds, string root)
    {
        var folder = Path.Combine(root, $"paced-{id}-{Environment.ProcessId}");
        try
        {
            using var store = Store.Create(id, folder);
            var generator = new Generator(set, Hz);
            var ticks = new long[FramesInCommit];
            var values = new double[FramesInCommit * Generator.Channels];
            var commits = new List<double>();
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            store.Begin(1);
            var clock = Stopwatch.StartNew();
            for (var n = 1; n <= seconds * 10; n++)
            {
                generator.Next(ticks, values);
                commits.Add(Time(() => store.Commit(ticks, values)));
                var wait = n * 100 - clock.ElapsedMilliseconds;
                if (wait > 0) { Thread.Sleep((int)wait); }
            }

            store.End();
            commits.Sort();
            var used = Process.GetCurrentProcess().TotalProcessorTime - cpu;
            Report(id, set, seconds / 60.0, "paced-commit-median-ms", commits[commits.Count / 2]);
            Report(id, set, seconds / 60.0, "paced-commit-max-ms", commits[^1]);
            Report(id, set, seconds / 60.0, "paced-cpu-percent-of-a-core", 100 * used.TotalSeconds / seconds);
            Verify(store, 1, set, seconds * 10L * FramesInCommit);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The export of one recording, on its own: it is long, and it is limited by one core.</summary>
    public static void ExportOnly(string id, string set, double minutes, string root)
    {
        var folder = Path.Combine(root, $"export-{id}-{Environment.ProcessId}");
        try
        {
            using var store = Store.Create(id, folder);
            Write(store, 2, set, minutes, null);
            Export(store.Source(2), id, set, minutes, folder + ".csv");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static long Frames(double minutes) => (long)(minutes * 60 * Hz);

    internal static long Write(Store store, int session, string set, double minutes, List<double>? commits)
    {
        var generator = new Generator(set, Hz);
        var ticks = new long[FramesInCommit];
        var values = new double[FramesInCommit * Generator.Channels];
        var frames = Frames(minutes);
        store.Begin(session);
        for (long f = 0; f < frames; f += FramesInCommit)
        {
            var n = (int)Math.Min(FramesInCommit, frames - f);
            generator.Next(ticks.AsSpan(0, n), values.AsSpan(0, n * Generator.Channels));
            var start = Stopwatch.GetTimestamp();
            store.Commit(ticks.AsSpan(0, n), values.AsSpan(0, n * Generator.Channels));
            commits?.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        var end = Stopwatch.GetTimestamp();
        store.End();
        commits?.Add(Stopwatch.GetElapsedTime(end).TotalMilliseconds);
        return frames;
    }

    /// <summary>Every row, bit for bit. Returns the number of frames.</summary>
    internal static long Verify(Store store, int session, string set, long? expected)
    {
        var generator = new Generator(set, Hz);
        long count = 0;
        var wantedTicks = new long[1];
        var wanted = new double[Generator.Channels];
        store.ReadFrames(session, (ticks, values) =>
        {
            for (var f = 0; f < ticks.Length; f++, count++)
            {
                generator.Next(wantedTicks, wanted);
                if (ticks[f] != wantedTicks[0] || !System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.Slice(f * wanted.Length, wanted.Length))
                        .SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(wanted.AsSpan())))
                {
                    throw new InvalidOperationException($"Frame {count} of session {session} is not what was written.");
                }
            }
        });
        return expected is null || count == expected ? count
            : throw new InvalidOperationException($"Session {session} has {count} frames and not {expected}.");
    }

    /// <summary>The export of the app: Core's CSV writer over the store's source.</summary>
    internal static void Export(ISampleSource source, string id, string set, double minutes, string path)
    {
        try
        {
            double first = double.NaN;
            var start = Stopwatch.GetTimestamp();
            Csv(source, path, new Sink(p =>
            {
                if (p > 0 && double.IsNaN(first)) { first = Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
            }), CancellationToken.None);
            Report(id, set, minutes, "export-s", Stopwatch.GetElapsedTime(start).TotalSeconds);
            Report(id, set, minutes, "export-first-percent-ms", first);
            Report(id, set, minutes, "export-bytes", new FileInfo(path).Length);
            foreach (var at in new[] { 100, 500, 2000 })
            {
                using var cancel = new CancellationTokenSource(at);
                start = Stopwatch.GetTimestamp();
                try { Csv(source, path, new Sink(_ => { }), cancel.Token); }
                catch (OperationCanceledException)
                {
                    Report(id, set, minutes, $"cancel-at-{at}-ms", Stopwatch.GetElapsedTime(start).TotalMilliseconds - at);
                }
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void Csv(ISampleSource source, string path, IProgress<int> progress, CancellationToken cancel)
    {
        using var writer = new StreamWriter(File.Create(path), Encoding.UTF8, 1 << 16);
        new CsvExporter().ExportAsync(source, writer, new CsvExportOptions { Delimiter = ',' }, progress, cancel).GetAwaiter().GetResult();
    }

    private sealed class Sink(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    internal static double Time(Action action)
    {
        var start = Stopwatch.GetTimestamp();
        action();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    /// <summary>The same for two stores only when each part of each channel has the same extremes at the same time.</summary>
    internal static double Hash(Bucket[][] envelope)
    {
        ulong hash = 14695981039346656037;
        foreach (var bucket in envelope.SelectMany(channel => channel))
        {
            foreach (var value in new[] { BitConverter.DoubleToInt64Bits(bucket.Min), BitConverter.DoubleToInt64Bits(bucket.Max), bucket.MinTicks, bucket.MaxTicks, bucket.Count })
            {
                hash = unchecked((hash ^ (ulong)value) * 1099511628211);
            }
        }

        return hash >> 20;
    }
}
