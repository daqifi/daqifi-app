using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;

namespace Daqifi.SignalLab;

/// <summary>What the list of kept captures needs of a file, without its samples.</summary>
/// <param name="Counts">The number of samples of each signal.</param>
public sealed record KeptCaptureHeader(
    int Version, long TriggerTicks, bool IsTriggered, double Level, double Hysteresis,
    IReadOnlyList<CaptureSignal> Signals, IReadOnlyList<int> Counts);

/// <summary>A capture that the user keeps.</summary>
public sealed record KeptCapture(string Path, KeptCaptureHeader Header);

/// <summary>
/// Keeps captures in a folder of the app data, one file for each. A file is a header as JSON and then the
/// samples, compressed together. The list reads only the headers.
/// </summary>
public sealed class CaptureLibrary(string folder)
{
    public const string FolderName = "Captures";

    private const string Extension = ".capture";
    private const int Version = 1;

    /// <summary>More than the largest capture of the app. A damaged file must not ask for all the memory.</summary>
    private const int MostSamples = 1 << 22;

    public static CaptureLibrary CreateDefault() => new(Path.Combine(AppDataPaths.DataDirectory, FolderName));

    /// <summary>The kept captures, the newest first. A file that cannot be read stays where it is and is not in the list.</summary>
    public IReadOnlyList<KeptCapture> List()
    {
        if (!Directory.Exists(folder)) { return []; }
        var kept = new List<KeptCapture>();
        foreach (var path in Directory.EnumerateFiles(folder, "*" + Extension))
        {
            try
            {
                using var reader = OpenReader(path);
                kept.Add(new KeptCapture(path, ReadHeader(reader)));
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
                AppLogger.Instance.Warning(ex, $"Could not read the kept capture '{path}'.");
            }
        }

        return [.. kept.OrderByDescending(k => k.Header.TriggerTicks)];
    }

    /// <summary>Whether the user kept a capture. This reads no file.</summary>
    public bool HasAny()
    {
        try
        {
            return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*" + Extension).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public KeptCapture Keep(NamedCapture named)
    {
        var capture = named.Capture;
        var header = new KeptCaptureHeader(Version, capture.TriggerTicks, capture.IsTriggered, capture.Level, capture.Hysteresis,
            named.Signals, [.. capture.Traces.Select(t => t.Values.Length)]);
        Directory.CreateDirectory(folder);
        var time = named.Time.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var path = Path.Combine(folder, $"{time}-{Guid.NewGuid().ToString("N")[..8]}{Extension}");
        AppDataFile.WriteAtomically(path, temporary =>
        {
            using var writer = new BinaryWriter(new GZipStream(File.Create(temporary), CompressionLevel.Fastest));
            writer.Write(JsonSerializer.Serialize(header, CaptureJson.Default.KeptCaptureHeader));
            foreach (var trace in capture.Traces)
            {
                foreach (var seconds in trace.Seconds) { writer.Write(seconds); }
                foreach (var value in trace.Values) { writer.Write(value); }
            }
        });
        return new KeptCapture(path, header);
    }

    /// <summary>Reads the samples of a kept capture. Null when the file is gone or damaged.</summary>
    public NamedCapture? Open(KeptCapture kept)
    {
        try
        {
            using var reader = OpenReader(kept.Path);
            var header = ReadHeader(reader);
            var traces = new List<CaptureTrace>();
            for (var i = 0; i < header.Signals.Count; i++)
            {
                var count = header.Counts[i];
                traces.Add(new CaptureTrace(header.Signals[i].Key, ReadNumbers(reader, count), ReadNumbers(reader, count)));
            }

            return new NamedCapture(
                new Capture(header.Signals[0].Key, header.TriggerTicks, header.IsTriggered, header.Level, header.Hysteresis, traces),
                header.Signals);
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            AppLogger.Instance.Warning(ex, $"Could not read the kept capture '{kept.Path}'.");
            return null;
        }
    }

    public void Delete(KeptCapture kept) => File.Delete(kept.Path);

    private static BinaryReader OpenReader(string path) => new(new GZipStream(File.OpenRead(path), CompressionMode.Decompress));

    private static KeptCaptureHeader ReadHeader(BinaryReader reader)
    {
        var header = JsonSerializer.Deserialize(reader.ReadString(), CaptureJson.Default.KeptCaptureHeader);
        // A later version of the app can write a file that this one does not know.
        return header is { Version: Version, Signals.Count: > 0 } && header.Counts?.Count == header.Signals.Count
            && header.Counts.All(c => c is >= 1 and <= MostSamples)
            && header.TriggerTicks >= 0 && header.TriggerTicks <= DateTime.MaxValue.Ticks
            ? header
            : throw new InvalidDataException("The header is not one of this version.");
    }

    private static double[] ReadNumbers(BinaryReader reader, int count)
    {
        var numbers = new double[count];
        for (var i = 0; i < count; i++) { numbers[i] = reader.ReadDouble(); }
        return numbers;
    }

    private static bool IsUnreadable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or FormatException;
}

[JsonSourceGenerationOptions(NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
[JsonSerializable(typeof(KeptCaptureHeader))]
internal sealed partial class CaptureJson : JsonSerializerContext;
