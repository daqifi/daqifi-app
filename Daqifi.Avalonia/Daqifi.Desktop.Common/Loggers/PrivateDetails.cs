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

    /// <summary>Shorter words would also take parts of ordinary sentences away.</summary>
    private const int SHORTEST_WORD = 4;

    private const RegexOptions OPTIONS = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>The serial numbers and names of the devices that the app has seen, and what stands for each.</summary>
    private static readonly ConcurrentDictionary<string, string> Words = new(StringComparer.OrdinalIgnoreCase);

    // A path starts after a space, a quote or a bracket, so "m/s" and a web address are none. It can hold
    // spaces and apostrophes, so it goes up to the first known file type.
    private const string PATH_START = @"(?<![\w.:/\\~>])(?:[a-z]:[\\/]|\\\\|~[\\/]|/(?!dev/))(?=[^\s/])";

    private static readonly Regex FilePath = new(
        PATH_START + @"[^\r\n]*?(?<name>[^\\/\r\n]*\.(?<type>" + FILE_TYPES + @"))(?![\w.])", OPTIONS);

    private static readonly Regex QuotedFolder = new(@"(?<=')" + PATH_START + @"[^'\r\n]*(?=')", OPTIONS);

    private static readonly Regex Folder = new(PATH_START + @"[^\s'"",;)]*", OPTIONS);

    private static readonly Regex QuotedFileName = new(
        @"(?<=')(?<name>[^'\\/\r\n<>]+\.(?<type>" + FILE_TYPES + "))(?=')", OPTIONS);

    private static readonly Regex FileName = new(
        @"(?<![\w.\\/<>-])(?<name>[\w.()-]+\.(?<type>" + FILE_TYPES + @"))(?![\w.])", OPTIONS);

    /// <summary>The files that the app names itself.</summary>
    private static readonly Regex OwnFileName = new(@"^(DAQ[\w]*|daqifi-[\w-]*)\.\w+$", OPTIONS);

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
        if (word is { Length: >= SHORTEST_WORD }) { Words[word] = placeholder; }
    }

    [return: NotNullIfNotNull(nameof(text))]
    internal static string? Remove(string? text)
    {
        if (string.IsNullOrEmpty(text)) { return text; }

        // Long words first: a name can contain another one.
        foreach (var (word, placeholder) in Words.OrderByDescending(pair => pair.Key.Length))
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                text = Regex.Replace(text, @"(?<!\w)" + Regex.Escape(word) + @"(?!\w)", _ => placeholder, OPTIONS);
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
        OwnFileName.IsMatch(match.Groups["name"].Value) ? match.Groups["name"].Value : $"<file>.{match.Groups["type"].Value}";
}
