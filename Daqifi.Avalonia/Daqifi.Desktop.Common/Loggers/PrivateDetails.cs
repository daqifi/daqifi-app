using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Daqifi.Desktop.Common.Loggers;

/// <summary>
/// Takes out of a text what names a person, a file or a device, before the text goes to Sentry. The log
/// file on the computer keeps everything.
/// </summary>
/// <remarks>
/// Here, and not where the messages are written: .NET and Core put a path, an address or a serial
/// number into the messages of their own exceptions. What a file is (".csv") and the app's own file names stay,
/// because they explain a failure. A name that only the user knows, such as a profile's, has no shape to find, so the
/// code that writes a report message leaves it out.
/// </remarks>
internal static class PrivateDetails
{
    private const string FILE_TYPES =
        "csv|xlsx|h5|mat|parquet|tdms|bin|json|dat|log|xml|db|png|pdf|txt|hex|zip|partial|tmp|bak";

    /// <summary>A shorter word ("Lab") goes only as the user wrote it: "the lab" in a sentence is another word.</summary>
    private const int SHORTEST_WORD_IN_ANY_CASE = 4;

    private const RegexOptions OPTIONS = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex KnownType = new(@"^\.(?:" + FILE_TYPES + ")$", OPTIONS);

    /// <summary>The names and serial numbers that the app has seen, and what stands for each.</summary>
    private static readonly ConcurrentDictionary<string, string> Words = new(StringComparer.Ordinal);

    // A path starts after a space, a quote or a bracket, so "m/s" and a web address are none. It can hold
    // spaces and apostrophes, so it goes up to the first known file type.
    private const string PATH_START = @"(?<![\w.:/\\~>])(?:[a-z]:[\\/]|\\\\|~[\\/]|/(?!dev/))(?=[^\s/])";

    private static readonly Regex FilePath = new(
        PATH_START + @"[^\r\n]*?(?<name>[^\\/\r\n]*\.(?<type>" + FILE_TYPES + @"))(?![\w.])", OPTIONS);

    // A folder can hold an apostrophe too, so a quote ends the path only if no more of it follows.
    private static readonly Regex QuotedFolder = new(
        @"(?<=')" + PATH_START + @"[^\r\n]*?(?='(?![^'\r\n]*[\\/][^'\r\n]*')(?:[\s.,;:)]|$))", OPTIONS);

    // Without quotes nothing shows where a path with spaces ends. It goes on to a quote, or to a sign after which no
    // more of a path follows: rather lose the end of a message than send a part of a name.
    private static readonly Regex Folder = new(
        PATH_START + @"[^'""\r\n]*?(?=['""\r\n]|(?:[,;:)]\s|\.?$|\s[—(])(?![^\r\n]*[\\/]))", OPTIONS);

    private static readonly Regex QuotedFileName = new(
        @"(?<=')(?<name>[^'\\/\r\n<>]+\.(?<type>" + FILE_TYPES + "))(?=')", OPTIONS);

    private static readonly Regex FileName = new(
        @"(?<![\w.\\/<>-])(?<name>[\w.()-]+\.(?<type>" + FILE_TYPES + @"))(?![\w.])", OPTIONS);

    /// <summary>The files that the app names itself. Each one in full: a user's file can begin like them.</summary>
    private static readonly HashSet<string> OwnFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DAQiFiDatabase.db", "DAQifiAppLog.log", "DAQifiConfiguration.xml", "DAQifiProfilesConfiguration.xml",
        "ExportChoices.xml", "LimitTests.json", "LiveGraphSettings.txt", "ManualConnection.xml", "SdCardLogChannels.txt",
        "SignalLab.json", "SignalLabRecordings.json", "ThirdPartyNotices.txt", "window-placement.json",
    };

    // Not after "=" or a letter: "Version=10.0.16.0" in the name of an assembly has the same shape.
    private static readonly Regex Ip4 = new(
        @"(?<![\w.=-])(?!127\.)(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?![\w.]*\w)", OPTIONS);

    private static readonly Regex Ip6 = new(@"(?<![\w:])(?:fe80|f[cd][0-9a-f]{2}):[0-9a-f:]+(?:%\w+)?", OPTIONS);

    private static readonly Regex Mac = new(@"(?<![\w:-])(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}(?![\w:-])", OPTIONS);

    // The 64-bit serial number of a board, as the app shows it (16 hex digits) and as it stores it.
    private static readonly Regex Serial = new(@"(?<![\w.-])(?:[0-9a-f]{16}|\d{15,20})(?![\w-])", OPTIONS);

    /// <summary>From now on, <paramref name="word"/> goes out as <paramref name="placeholder"/>.</summary>
    internal static void Hide(string? word, string placeholder)
    {
        word = word?.Trim();
        if (word is { Length: > 1 }) { Words[word] = placeholder; }
    }

    /// <summary>
    /// For a file or folder that the user chose: its name from now on goes out as <paramref name="placeholder"/>, also in
    /// the message of an exception, where it can stand without its folder or its type.
    /// </summary>
    internal static void HideFile(string? name, string placeholder = "<file>")
    {
        Hide(name, placeholder + TypeOf(name));
        Hide(Path.GetFileNameWithoutExtension(name), placeholder);
    }

    /// <summary>".csv" and the like, or nothing: the end of "Visit of Dr. Smith" is no type of a file.</summary>
    internal static string TypeOf(string? fileName) =>
        Path.GetExtension(fileName) is { Length: > 1 } type && KnownType.IsMatch(type) ? type.ToLowerInvariant() : "";

    [return: NotNullIfNotNull(nameof(text))]
    internal static string? Remove(string? text)
    {
        if (string.IsNullOrEmpty(text)) { return text; }

        // Long words first: a name can contain another one.
        foreach (var (word, placeholder) in Words.OrderByDescending(pair => pair.Key.Length))
        {
            var anyCase = word.Length >= SHORTEST_WORD_IN_ANY_CASE;
            if (text.Contains(word, anyCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                text = Regex.Replace(text, @"(?<!\w)" + Regex.Escape(word) + @"(?!\w)", _ => placeholder,
                    anyCase ? OPTIONS : RegexOptions.CultureInvariant);
            }
        }

        text = FilePath.Replace(text, match => "<folder>/" + NameOf(match));
        text = QuotedFolder.Replace(text, "<folder>");
        text = Folder.Replace(text, "<folder>");
        text = QuotedFileName.Replace(text, NameOf);
        text = FileName.Replace(text, NameOf);
        text = Mac.Replace(text, "<address>");
        text = Ip6.Replace(text, "<address>");
        text = Ip4.Replace(text, "<address>");
        return Serial.Replace(text, "<serial>");
    }

    private static string NameOf(Match match) =>
        OwnFileNames.Contains(match.Groups["name"].Value) ? match.Groups["name"].Value : $"<file>.{match.Groups["type"].Value}";
}
