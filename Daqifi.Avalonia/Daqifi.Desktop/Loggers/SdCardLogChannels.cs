using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Loggers;

/// <summary>
/// The channels a device had enabled when it started an SD card log: analog channel numbers in
/// the order the device writes their values, and digital channel numbers, which are bit positions
/// in the logged digital port. Downstream addition (#777).
/// </summary>
/// <remarks>
/// The log itself does not say which channels it holds. A protobuf log carries only the values
/// of the enabled analog channels, so a log of AI5 alone has one value per entry and nothing that
/// names it; it carries the digital port only when a digital channel was enabled. The app knows
/// the set when it starts the log, so it keeps it here, keyed by the file name the device gave the
/// log, for the import to read back.
/// </remarks>
/// <param name="Analog">Enabled analog channel numbers, ascending.</param>
/// <param name="Digital">Enabled digital channel numbers, ascending.</param>
/// <param name="Scales">
/// The scale expression of each analog channel that had SCALING on, by channel number (#1345); empty
/// when none had. The log holds raw counts, so nothing else says how the user scaled them. <c>null</c>
/// in a record from before the app kept this: the scaling of that recording is not known.
/// </param>
/// <param name="Names">
/// The name each channel would have had in a recording to the app that started then, by input ("AI5",
/// "DIO0"), so an import names it the same (#1355). <c>null</c> in a record from before the app kept this: an import then names a channel by
/// its input.
/// </param>
/// <param name="Colors">
/// The colour of each channel then, by input, as a sample of a recording to the app keeps it
/// ("#ff123456"), so an import has the same colours (#1378). <c>null</c> in a record from before the app
/// kept this: an import then uses the default colour of the channel number.
/// </param>
public sealed record SdCardLogChannels(
    IReadOnlyList<int> Analog, IReadOnlyList<int> Digital, IReadOnlyDictionary<int, string>? Scales = null,
    IReadOnlyDictionary<string, string>? Names = null, IReadOnlyDictionary<string, string>? Colors = null);

/// <summary>
/// Keeps the <see cref="SdCardLogChannels"/> of each SD card log this app started, in a small text
/// file in the app data directory, which follows <c>DAQIFI_DATA_DIR</c>. Downstream addition
/// (#777).
/// </summary>
/// <remarks>
/// One line per log: serial, file name, analog channels, digital channels, scales, names, colours,
/// separated by tabs. A scale is <c>5:x%2A10</c>, a name <c>AI5:Motor%20temp</c> and a colour
/// <c>AI5:%23ff123456</c>, the text escaped so that no character of it can end the field or the line.
/// Each new field went to the end: a line with no scales is a record from before #1345, one with no
/// names from before #1355, and one with no colours from before #1378.
/// Only the newest <see cref="MAX_ENTRIES"/> are kept. A missing or unreadable file, or a bad line,
/// is no record; a failed write is logged and never stops a log from starting.
/// </remarks>
public sealed partial class SdCardLogChannelStore(string path)
{
    public const string FILE_NAME = "SdCardLogChannels.txt";

    /// <summary>How many logs the file remembers. Older lines are dropped on the next write.</summary>
    internal const int MAX_ENTRIES = 500;

    private static readonly Lazy<SdCardLogChannelStore> DefaultStore =
        new(() => new SdCardLogChannelStore(Path.Combine(AppDataPaths.DataDirectory, FILE_NAME)));

    /// <summary>The store the app uses: <see cref="FILE_NAME"/> in <see cref="AppDataPaths.DataDirectory"/>.</summary>
    public static SdCardLogChannelStore Default => DefaultStore.Value;

    private readonly object _gate = new();

    /// <summary>
    /// Remembers that <paramref name="serial"/> started the log <paramref name="fileName"/> with
    /// <paramref name="channels"/> enabled. A later record of the same log replaces this one.
    /// </summary>
    public void Record(string serial, string fileName, SdCardLogChannels channels)
    {
        if (!IsStorable(serial) || !IsStorable(fileName))
        {
            return;
        }

        var line = string.Join('\t', serial, fileName, Join(channels.Analog), Join(channels.Digital));
        if (channels.Scales is { } scales)
        {
            line += '\t' + JoinTexts(scales.Select(s => (s.Key.ToString(CultureInfo.InvariantCulture), s.Value)));
            if (channels.Names is { } names)
            {
                line += '\t' + JoinTexts(names.Select(n => (n.Key, n.Value)));
                if (channels.Colors is { } colors)
                {
                    line += '\t' + JoinTexts(colors.Select(c => (c.Key, c.Value)));
                }
            }
        }

        lock (_gate)
        {
            try
            {
                var kept = ReadLines()
                    .Where(l => !SameLog(l, serial, fileName))
                    .Append(line)
                    .TakeLast(MAX_ENTRIES)
                    .ToList();

                // Write aside and move into place, so a crash mid-write never leaves half a file.
                var temp = path + ".tmp";
                File.WriteAllLines(temp, kept);
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLogger.Instance.Warning(ex,
                    $"Could not record the channels of SD card log '{fileName}' in '{path}'. An import " +
                    "of that log will name its channels from the device or by position.");
            }
        }
    }

    /// <summary>
    /// The channels recorded for the log <paramref name="fileName"/>, or <c>null</c> when this app
    /// did not record it, or cannot tell which log a record belongs to.
    /// </summary>
    /// <param name="serial">
    /// The device the log is on. Required: two boards can give two logs the same file name, so a
    /// file name alone never identifies a log.
    /// </param>
    /// <param name="fileName">
    /// The log's path on the card (<c>P001/log_....bin</c> for a log in a bucket folder) or its
    /// file name. A split part of a recorded log (<c>log_...-1.bin</c> of <c>log_....bin</c>)
    /// matches that log, unless a log of exactly this name was recorded.
    /// </param>
    /// <param name="nameIsUnique">
    /// Whether no other log on the card has the given file name in another folder; <c>null</c> when the
    /// card is not known, which counts as unique. For a split part it is also asked about the name of
    /// the recording, because that is the name of the record. A log start is recorded by its file name only, because the firmware selects the bucket folder after the
    /// start. When two folders hold the name, that record can belong to either log, and the wrong
    /// one gives the values another recording's channel numbers and calibration (#1085, review of
    /// PR #1189). Then only a record made by <see cref="Bind"/> for this exact path is used.
    /// </param>
    public SdCardLogChannels? Find(string serial, string fileName, Func<string, bool>? nameIsUnique = null)
    {
        var name = Path.GetFileName(fileName);
        if (string.IsNullOrEmpty(Path.GetFileNameWithoutExtension(name)))
        {
            return null;
        }

        string[] lines;
        lock (_gate)
        {
            try
            {
                lines = ReadLines();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLogger.Instance.Warning(ex, $"Could not read the SD card log channels from '{path}'.");
                return null;
            }
        }

        var folder = FolderOf(fileName);

        // The log's own record first: a log can have a name that only looks like the name of a part.
        var recordingName = RecordingNameOf(name);
        return FindLog(name, IsUnique(name))
               ?? FindLog(recordingName, IsUnique(name) && IsUnique(recordingName));

        bool IsUnique(string logName) => nameIsUnique?.Invoke(logName) ?? true;

        // A record bound to this folder first, then a record by name alone when the name is unique.
        // Newest first in each: a reused file name belongs to the latest log. The extension counts:
        // the firmware keeps the one the log was started with, so another one is another log.
        SdCardLogChannels? FindLog(string logName, bool unique) =>
            (folder.Length > 0 ? Search(recorded => IsIn(recorded, folder, logName)) : null)
            ?? (unique ? Search(recorded => IsIn(recorded, string.Empty, logName)) : null);

        static bool IsIn(string recorded, string inFolder, string logName) =>
            string.Equals(FolderOf(recorded), inFolder, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(recorded), logName, StringComparison.OrdinalIgnoreCase);

        SdCardLogChannels? Search(Func<string, bool> isMatch)
        {
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var fields = lines[i].Split('\t');
                IReadOnlyDictionary<int, string>? scales = null;
                Dictionary<string, string>? names = null;
                Dictionary<string, string>? colors = null;
                if (fields.Length is < 4 or > 7
                    || !string.Equals(fields[0], serial, StringComparison.Ordinal)
                    || !isMatch(fields[1])
                    || !TryParse(fields[2], out var analog)
                    || !TryParse(fields[3], out var digital)
                    || (fields.Length > 4 && !TryParseScales(fields[4], out scales))
                    || (fields.Length > 5 && !TryParseTexts(fields[5], out names))
                    || (fields.Length > 6 && !TryParseTexts(fields[6], out colors)))
                {
                    continue;
                }

                return new SdCardLogChannels(analog, digital, scales, names, colors);
            }

            return null;
        }
    }

    /// <summary>
    /// Keeps <paramref name="channels"/>, found by the file name of a log, also under the log's
    /// path <paramref name="relativePath"/>, so a later log with the same name in another folder
    /// cannot take them over (#1085). Does nothing for a log at the top of the folder, whose path
    /// is its name.
    /// </summary>
    public void Bind(string serial, string relativePath, SdCardLogChannels channels)
    {
        if (FolderOf(relativePath).Length > 0)
        {
            Record(serial, relativePath, channels);
        }
    }

    /// <summary>The folder part of a path on the card, or empty for a bare file name.</summary>
    private static string FolderOf(string fileName) =>
        fileName.LastIndexOf('/') is > 0 and var slash ? fileName[..slash] : string.Empty;

    private string[] ReadLines() => File.Exists(path) ? File.ReadAllLines(path) : [];

    private static bool SameLog(string line, string serial, string fileName) =>
        line.Split('\t') is [var s, var f, ..]
        && string.Equals(s, serial, StringComparison.Ordinal)
        && string.Equals(f, fileName, StringComparison.Ordinal);

    /// <summary>
    /// The file name the recording of <paramref name="name"/> started with, when that is the name of a
    /// split part; otherwise <paramref name="name"/> itself.
    /// </summary>
    internal static string RecordingNameOf(string name) => PartName().Replace(name, "$1$2");

    /// <summary>
    /// The name the firmware gives a split part: the recording's, with <c>-N</c> ahead of the extension.
    /// N is 1 to 9999, not zero padded.
    /// </summary>
    [GeneratedRegex(@"^(.+)-[1-9][0-9]{0,3}(\.[^.]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PartName();

    private static bool IsStorable(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.IndexOfAny(['\t', '\r', '\n']) < 0;

    private static string Join(IReadOnlyList<int> numbers) =>
        string.Join(',', numbers.Select(n => n.ToString(CultureInfo.InvariantCulture)));

    private static string JoinTexts(IEnumerable<(string Key, string Text)> texts) =>
        string.Join(',', texts.Select(t => $"{t.Key}:{Uri.EscapeDataString(t.Text)}"));

    private static bool TryParseTexts(string field, out Dictionary<string, string>? texts)
    {
        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in field.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Split(':') is not [var key, var text] || !parsed.TryAdd(key, Uri.UnescapeDataString(text)))
            {
                texts = null;
                return false;
            }
        }

        texts = parsed;
        return true;
    }

    private static bool TryParseScales(string field, out IReadOnlyDictionary<int, string>? scales)
    {
        scales = null;
        if (!TryParseTexts(field, out var texts))
        {
            return false;
        }

        var parsed = new Dictionary<int, string>();
        foreach (var (number, expression) in texts!)
        {
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var channel)
                || !parsed.TryAdd(channel, expression))
            {
                return false;
            }
        }

        scales = parsed;
        return true;
    }

    private static bool TryParse(string field, out IReadOnlyList<int> numbers)
    {
        var parsed = new List<int>();
        foreach (var part in field.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                numbers = [];
                return false;
            }

            parsed.Add(n);
        }

        numbers = parsed;
        return true;
    }
}

/// <summary>
/// Thrown when an SD card log is imported through a device other than the one that recorded it
/// (#777, review of PR #792). The import does not start: the reading device's calibration is not
/// the recording device's, so it cannot give the log's voltages. Core finds the mismatch and
/// throws <see cref="Daqifi.Core.Device.SdCard.SdCardConfigurationMismatchException"/>, whose
/// message is for a developer (daqifi-core#1100); this is the app's refusal for the user.
/// </summary>
public sealed class SdCardLogFromAnotherDeviceException(string fileName, string recorderSerial, string readerSerial)
    : Exception(
        $"'{fileName}' was recorded by device {recorderSerial}, not by device {readerSerial} that it was " +
        "read through, so its values cannot be converted with this device's calibration. The import was not started.")
{
    /// <summary>The serial of the device that recorded the log.</summary>
    public string RecorderSerial { get; } = recorderSerial;
}
