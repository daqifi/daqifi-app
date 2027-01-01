using System.Globalization;
using System.IO;
using System.Text;

namespace Daqifi.Desktop.Exporter;

/// <summary>
/// Turns the sessions in one export into the file names it writes, and is the only place that
/// decides what those names are. Both export paths use it: the desktop Export dialog
/// (<see cref="Daqifi.Desktop.ViewModels.ExportDialogViewModel"/>) and the mobile Storage tab
/// (<c>LoggedSessionsMobileViewModel</c>).
/// </summary>
/// <remarks>
/// <para>
/// Two sessions must never resolve to the same path. <c>OptimizedLoggingSessionExporter.RunExport</c>
/// opens its <see cref="StreamWriter"/> with <c>append: false</c>, so a repeat path does not merge or
/// fail — the later session silently truncates the earlier one, and both writes report success. That
/// is data loss the user is told did not happen, so the disambiguation belongs somewhere neither
/// caller can forget it (issue #186; the desktop dialog had shipped without it).
/// </para>
/// <para>
/// A session's name is arbitrary user text — it is renameable, and the SD-card importer generates
/// names of its own — so it is sanitized first and disambiguated afterwards, in that order.
/// Sanitizing second would let two names that are distinct beforehand (<c>a/b</c> and <c>a_b</c>)
/// converge on one file afterwards, which is exactly one of the reported collisions.
/// </para>
/// <para>
/// A name is also shortened to fit <see cref="MaxFileNameBytes"/>, with its <c>" (n)"</c> and its
/// <c>.csv</c>. The session NAME box has no length limit, and a file system refuses a longer name:
/// the export of that session failed with a <see cref="PathTooLongException"/>, and Export All
/// stopped at it (issue #683). Shortening comes before disambiguation for the same reason that
/// sanitizing does: two long names that differ only after the cut must still get two files.
/// </para>
/// </remarks>
internal sealed class ExportFileNamer
{
    /// <summary>
    /// The longest file name, in bytes, that every file system this app writes to accepts. Linux and
    /// APFS count 255 bytes of UTF-8. NTFS, exFAT and HFS+ count 255 UTF-16 code units, and a UTF-16
    /// code unit is never fewer bytes than one in UTF-8, so a name inside 255 UTF-8 bytes also fits
    /// there. See <see cref="FileNameBytes"/> for the one exception, HFS+ decomposition.
    /// </summary>
    internal const int MaxFileNameBytes = 255;

    /// <summary>The longest base name: <see cref="MaxFileNameBytes"/> less <c>"." + csv</c>.</summary>
    internal const int MaxBaseNameBytes = MaxFileNameBytes - 1 - 3;

    /// <summary>
    /// Base names already handed out by this instance — i.e. by this one export — each held in the
    /// form <see cref="CollisionKey"/> reduces it to. The key is already case folded, so the
    /// comparison is ordinal.
    /// </summary>
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);

    /// <summary>
    /// The file this session should be written to, inside <paramref name="directory"/>, given
    /// everything already named by this export AND everything already in the folder: a name that is
    /// taken on disk gets the next free <c>" (n)"</c>, so the export never replaces a file it did not
    /// write. The desktop Export All used to replace an unrelated <c>Calibration.csv</c> with the
    /// session of that name, and report success (review of PR #722). The mobile writer makes the same
    /// check through its own folder abstraction.
    /// </summary>
    /// <param name="directory">Directory the export is writing into.</param>
    /// <param name="sessionName">The session's display name, or null when it could not be resolved.</param>
    /// <param name="sessionId">The session's id, used for the fallback name and to keep it unique.</param>
    /// <param name="extension">The extension of the files of this export, without the dot.</param>
    internal string NextPath(string directory, string? sessionName, int sessionId, string extension = CsvExtension)
    {
        var name = NextName(sessionName, sessionId,
            candidate => Path.Exists(Path.Combine(directory, $"{candidate}.{extension}")), extension);
        return Path.Combine(directory, $"{name}.{extension}");
    }

    /// <summary>
    /// The extension every export file has, without the dot. One constant, because the mobile save
    /// picker ALSO appends it: the Android picker adds <c>"." + DefaultExtension</c> to the suggested
    /// name, so a suggestion that already ends in <c>.csv</c> became <c>.csv.csv</c> (issue #587).
    /// </summary>
    internal const string CsvExtension = "csv";

    /// <summary>
    /// As <see cref="NextPath"/>, but returns only the file name (no directory) — for a destination
    /// that is a storage-provider folder rather than a path, such as an Android content URI, where the
    /// file is created by name (<c>IStorageFolder.CreateFileAsync</c>).
    /// </summary>
    internal string NextCsvName(string? sessionName, int sessionId) =>
        $"{NextName(sessionName, sessionId)}.{CsvExtension}";

    /// <summary>
    /// As <see cref="NextPath"/>, but returns the bare base name (no directory, no extension).
    /// </summary>
    /// <param name="sessionName">The session's display name, or null when it could not be resolved.</param>
    /// <param name="sessionId">The session's id, used for the fallback name and to keep it unique.</param>
    /// <param name="isTaken">Optional: true for a base name that cannot be used for another reason —
    /// a file of that name is already in the folder.</param>
    internal string NextName(string? sessionName, int sessionId, Func<string, bool>? isTaken = null, string extension = CsvExtension)
    {
        var baseName = SafeName(sessionName, sessionId, extension);
        var name = baseName;
        var n = 2;
        // The disambiguated name is itself recorded, so a session genuinely called "Run (2)"
        // alongside two called "Run" still gets a file of its own.
        while (!_used.Add(CollisionKey(name)) || isTaken?.Invoke(name) == true)
        {
            // The loop checks the result like any other name.
            name = WithSuffix(baseName, n++, "." + extension, FallbackName(sessionId));
        }

        return name;
    }

    /// <summary>
    /// <paramref name="stem"/> followed by the uniqueness suffix <c>" (<paramref name="n"/>)"</c>,
    /// with the stem cut so that the result plus <paramref name="extension"/> fits
    /// <see cref="MaxFileNameBytes"/>. Returns the name without the extension.
    /// </summary>
    /// <remarks>
    /// The one place a suffix is added to an export file name: this namer uses it for two sessions
    /// in one export, and the mobile writer (<c>StorageExportWriter</c>) for a name already in the
    /// picked folder. The mobile writer used to add the suffix to the full stem, so a second export
    /// of a session whose name filled the limit made a 259-byte name, the create threw
    /// <see cref="PathTooLongException"/>, and Export All skipped that session (review of PR #685).
    /// </remarks>
    /// <param name="stem">The name to make unique, without its extension.</param>
    /// <param name="n">The number in the suffix.</param>
    /// <param name="extension">The extension that will follow, with its dot.</param>
    /// <param name="fallback">Used in place of the stem when not even its first text element fits
    /// beside the suffix.</param>
    internal static string WithSuffix(string stem, int n, string extension, string fallback)
    {
        var suffix = $" ({n})";
        var fitted = FitFileName(stem, MaxFileNameBytes - FileNameBytes(suffix + extension));
        return (fitted.Length == 0 ? fallback : fitted) + suffix;
    }

    /// <summary>
    /// The form a name is REMEMBERED by, which is not the form it is written as.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two names get one key whenever some file system this app writes to opens them as one file.
    /// Without that, the truncating write loses the first session: the very failure this type
    /// exists to prevent. Three rules, each one a file system that merges names:
    /// </para>
    /// <list type="bullet">
    /// <item>An unpaired surrogate becomes U+FFFD, as it does in the UTF-8 name that Linux and
    /// macOS store. So <c>"\uD800"</c>, <c>"\uDC00"</c> and <c>"\uFFFD"</c> are one file there.</item>
    /// <item>Decomposed to NFKD, because macOS volumes are normalization-insensitive: <c>Café</c>
    /// typed (composed) and pasted (decomposed) are one file.</item>
    /// <item>Case folded in full, because a default (case-insensitive) APFS volume folds as
    /// Unicode does: <c>Straße</c> and <c>STRASSE</c> are one file there, and so are <c>ﬁle</c> and
    /// <c>file</c>, <c>ϴ</c> and <c>θ</c>, <c>ᾀ</c> and <c>ἀι</c>. Each of these was checked on a real
    /// APFS volume. .NET has no full case folding, so it is made from parts: NFKD splits the
    /// ligatures and the Greek iota subscript, each code point is upper- then lower-cased, and the
    /// one remaining expansion, <c>ß</c> to <c>ss</c>, is done by hand.</item>
    /// </list>
    /// <para>
    /// The key folds more than any one file system does — <c>①</c> and <c>1</c>, say, which NFKD
    /// also merges, or <c>Run</c> and <c>run</c> on Linux. That over-disambiguation costs a
    /// <c>" (2)"</c>; under-disambiguating costs a session. Only the key is folded. The name actually
    /// written stays exactly as the user spelled it.
    /// </para>
    /// </remarks>
    private static string CollisionKey(string name)
    {
        var folded = new StringBuilder();
        foreach (var rune in WellFormed(name).Normalize(NormalizationForm.FormKD).EnumerateRunes())
        {
            folded.Append(Rune.ToLowerInvariant(Rune.ToUpperInvariant(rune)).ToString());
        }

        return folded.Replace("\u00DF", "ss").ToString();
    }

    /// <summary>
    /// A session's display name reduced to a legal file name, with no disambiguation — for an
    /// export of ONE session, where there is nothing to collide with. The result has at most
    /// <see cref="MaxBaseNameBytes"/>, so the name with <c>.csv</c> fits <see cref="MaxFileNameBytes"/>. A longer
    /// <paramref name="extension"/> makes that less.
    /// </summary>
    /// <remarks>
    /// The blank fallback is defensive rather than routine: <see cref="Logger.LoggingSession.Name"/>
    /// already substitutes <c>"Session {ID}"</c> for a blank stored name, so this fires only when
    /// the caller could not resolve a name at all — the desktop dialog looks the session up by id in
    /// a list it may no longer be in. The underscore spelling is that path's long-standing one. The
    /// same fallback applies when the cut leaves nothing, which needs one text element (a letter
    /// with a very long run of combining marks) that is larger than the whole limit.
    /// <para>
    /// A name that is a Windows device name before its first dot gets a leading <c>_</c>. On
    /// Windows 10, <c>NUL.csv</c> is the NUL device and <c>CON.csv</c> the console, so the export
    /// would report success and write no file.
    /// </para>
    /// </remarks>
    internal static string SafeName(string? sessionName, int sessionId, string extension = CsvExtension)
    {
        if (string.IsNullOrWhiteSpace(sessionName)) { return FallbackName(sessionId); }

        var maxBytes = MaxFileNameBytes - 1 - extension.Length;
        var name = FitFileName(ReplaceInvalidChars(sessionName), maxBytes);
        if (IsWindowsDeviceName(name)) { name = FitFileName("_" + name, maxBytes); }
        return name.Length == 0 ? FallbackName(sessionId) : name;
    }

    /// <summary>
    /// The characters Windows refuses in a file name: the controls, <c>"*/:&lt;&gt;?\|</c>. Linux
    /// and macOS refuse only <c>/</c> and NUL, which are in this set too.
    /// </summary>
    /// <remarks>
    /// The same set on every OS, not <see cref="Path.GetInvalidFileNameChars"/>, which on Linux and
    /// macOS returns only those two. An export is often copied to a Windows PC or written to a
    /// USB stick (FAT and exFAT refuse this set too), and one session gets the same file name on
    /// every OS.
    /// </remarks>
    private static readonly char[] InvalidFileNameChars =
        [.. Enumerable.Range(0, 32).Select(c => (char)c), '"', '*', '/', ':', '<', '>', '?', '\\', '|'];

    /// <summary>
    /// <paramref name="name"/> with every character that a file name cannot contain on Windows,
    /// macOS or Linux replaced by <c>_</c>. No other change: no trim and no length limit.
    /// </summary>
    /// <remarks>
    /// That includes the 66 Unicode noncharacters (see <see cref="IsNoncharacter"/>): macOS refuses
    /// to create a file whose name holds one, so that session's export failed with an
    /// <see cref="IOException"/>. A noncharacter outside the BMP is a surrogate pair, so the name is
    /// read one code point at a time. An unpaired surrogate is kept: it is legal on Windows, and
    /// Linux and macOS store it as U+FFFD.
    /// </remarks>
    internal static string ReplaceInvalidChars(string name)
    {
        var safe = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsSurrogatePair(name, i))
            {
                var pair = name.Substring(i++, 2);
                safe.Append(IsNoncharacter(char.ConvertToUtf32(pair, 0)) ? "_" : pair);
            }
            else
            {
                var c = name[i];
                safe.Append(Array.IndexOf(InvalidFileNameChars, c) >= 0 || IsNoncharacter(c) ? '_' : c);
            }
        }

        return safe.ToString();
    }

    /// <summary>
    /// Whether <paramref name="codePoint"/> is a Unicode noncharacter: U+FDD0 to U+FDEF, and the
    /// last two code points of every plane (U+FFFE, U+FFFF, U+1FFFE, ... U+10FFFF).
    /// </summary>
    private static bool IsNoncharacter(int codePoint) =>
        (codePoint & 0xFFFE) == 0xFFFE || codePoint is >= 0xFDD0 and <= 0xFDEF;

    /// <summary>The extensions a typed name keeps. Any other text after a dot is part of the name.</summary>
    private static readonly string[] TextExtensions = ["." + CsvExtension, ".txt", ".tsv"];

    /// <summary>The extension of an export as a web page.</summary>
    internal const string PageExtension = "html";

    /// <summary>The extension of an export as an Excel workbook.</summary>
    internal const string WorkbookExtension = "xlsx";

    private static readonly string[] PageExtensions = ["." + PageExtension, ".htm"];

    /// <summary>
    /// <paramref name="text"/> as a path: without the quotation marks that Windows "Copy as path"
    /// adds, and with <c>~/</c> as the home folder on macOS and Linux. It can be a relative path.
    /// </summary>
    internal static string TypedPath(string text)
    {
        var path = text.Trim();
        if (path.Length > 2 && path[0] == '"' && path[^1] == '"') { path = path[1..^1]; }

        return !OperatingSystem.IsWindows() && path.StartsWith("~/", StringComparison.Ordinal)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..]
            : path;
    }

    /// <summary>
    /// The folder Export All means by <paramref name="text"/>. A full path is taken as it is, because
    /// a folder name on macOS and Linux can end in a space. Any other text is a <see cref="TypedPath"/>.
    /// </summary>
    internal static string TypedFolder(string text) => Path.IsPathFullyQualified(text) ? text : TypedPath(text);

    /// <summary>
    /// The file a one-file export means by <paramref name="text"/>: its <see cref="TypedPath"/>, with
    /// <c>.csv</c> unless it already ends in one of <see cref="TextExtensions"/> (issue #1280).
    /// </summary>
    /// <remarks>
    /// The extensions are a list because users type names such as <c>run 1.5</c> and
    /// <c>2026.12.21</c>, where <see cref="Path.HasExtension(string)"/> sees an extension. Text that
    /// ends in a separator names no file and stays as it is. This reads the text only: it runs for
    /// each change in the path box, and a folder on a network share can take seconds to answer.
    /// </remarks>
    internal static string CompleteCsvPath(string text) => CompletePath(text, TextExtensions, CsvExtension);

    /// <summary>As <see cref="CompleteCsvPath"/>, for an export as a web page.</summary>
    internal static string CompletePagePath(string text) => CompletePath(text, PageExtensions, PageExtension);

    /// <summary>As <see cref="CompleteCsvPath"/>, for an export as an Excel workbook.</summary>
    internal static string CompleteWorkbookPath(string text) => CompletePath(text, ["." + WorkbookExtension], WorkbookExtension);

    private static string CompletePath(string text, string[] extensions, string extension)
    {
        var path = TypedPath(text);
        return Path.GetFileName(path).Trim(' ', '.').Length == 0
            || extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            ? path
            : $"{path.TrimEnd(' ', '.')}.{extension}";
    }

    /// <summary>
    /// For a user-typed path, follow the current file system rather than sanitizing a name for
    /// every OS. Skip the root (including a drive colon or UNC prefix) and the separators.
    /// </summary>
    internal static string? DestinationNameError(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) { return null; }

        var relative = path[Path.GetPathRoot(path.AsSpan()).Length..];
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var name in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var index = name.IndexOfAny(invalid);
            if (index >= 0)
            {
                return char.IsControl(name[index])
                    ? "Remove control characters from the file or folder name."
                    : $"Remove ‘{name[index]}’ from the file or folder name.";
            }

            if (OperatingSystem.IsWindows() && IsWindowsDeviceName(name))
            {
                return "Choose a different name. Windows reserves this name for a device.";
            }
        }
        return null;
    }

    /// <summary>The names Windows keeps for devices, with or without an extension.</summary>
    private static readonly HashSet<string> WindowsDeviceNames = new(
        ["CON", "PRN", "AUX", "NUL", .. "0123456789\u00B9\u00B2\u00B3".SelectMany(d => new[] { $"COM{d}", $"LPT{d}" })],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether Windows would open <paramref name="name"/> as a device: the part before its first
    /// dot, less trailing spaces, is a device name (<c>aux.txt</c>, <c>CON </c>).
    /// </summary>
    private static bool IsWindowsDeviceName(string name)
    {
        var dot = name.IndexOf('.');
        return WindowsDeviceNames.Contains((dot < 0 ? name : name[..dot]).TrimEnd(' '));
    }

    /// <summary>
    /// The longest start of <paramref name="name"/> whose <see cref="FileNameBytes"/> is at most
    /// <paramref name="maxBytes"/>. The cut is on a text element boundary, so it never splits a
    /// surrogate pair, or an accent from its letter. Returns <paramref name="name"/> itself when it
    /// fits, and an empty string when not even its first text element fits.
    /// </summary>
    internal static string FitFileName(string name, int maxBytes)
    {
        if (FileNameBytes(name) <= maxBytes) { return name; }

        var elements = StringInfo.GetTextElementEnumerator(name);
        var cut = new StringBuilder();
        var bytes = 0;
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            // Counted per element, which is never less than the count of the joined text: the
            // decomposed form of a whole name is the decomposed forms of its text elements.
            bytes += FileNameBytes(element);
            if (bytes > maxBytes) { break; }
            cut.Append(element);
        }

        return cut.ToString();
    }

    /// <summary>
    /// How many bytes <paramref name="text"/> takes in a file name: its UTF-8 length, or the UTF-8
    /// length of its decomposed (NFD) form when that is larger.
    /// </summary>
    /// <remarks>
    /// The decomposed form is there for HFS+, which stores a name decomposed and counts the
    /// result in UTF-16 code units. A few characters grow more than that: <c>ΐ</c> (U+0390) is two
    /// bytes of UTF-8 but three code points when decomposed, so 120 of them are 240 bytes and still
    /// 360 code units, too long for HFS+. The UTF-8 length of the decomposed form is never less than
    /// its UTF-16 length, so the larger of the two numbers is safe on every one of these file
    /// systems.
    /// <para>
    /// The text is decomposed as macOS stores it, with each unpaired surrogate as U+FFFD (see
    /// <see cref="WellFormed"/>). Skipping the decomposed count for such a name, as this once did,
    /// let one unpaired surrogate in front of 120 <c>ΐ</c> through at 246 bytes, though it is 360
    /// code units on HFS+.
    /// </para>
    /// </remarks>
    internal static int FileNameBytes(string text) =>
        Math.Max(
            Encoding.UTF8.GetByteCount(text),
            Encoding.UTF8.GetByteCount(WellFormed(text).Normalize(NormalizationForm.FormD)));

    /// <summary>
    /// <paramref name="text"/> with each unpaired surrogate and each noncharacter replaced by
    /// U+FFFD, so that it can be normalized: <see cref="string.Normalize()"/> throws on both (on
    /// U+FFFE, at least, on every OS this was tried on). An unpaired surrogate is also stored as
    /// U+FFFD by Linux and macOS, which keep names as UTF-8. A noncharacter never reaches a written
    /// name (<see cref="ReplaceInvalidChars"/>), but these two also count and compare text that
    /// does not come through it, such as the stem <c>StorageExportWriter</c> hands to
    /// <see cref="WithSuffix"/>, and must not throw on it.
    /// </summary>
    private static string WellFormed(string text)
    {
        var wellFormed = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            // EnumerateRunes already yields U+FFFD for an unpaired surrogate.
            wellFormed.Append((IsNoncharacter(rune.Value) ? Rune.ReplacementChar : rune).ToString());
        }

        return wellFormed.ToString();
    }

    /// <summary>The name of a session whose own name cannot be used.</summary>
    private static string FallbackName(int sessionId) => $"Session_{sessionId}";
}
