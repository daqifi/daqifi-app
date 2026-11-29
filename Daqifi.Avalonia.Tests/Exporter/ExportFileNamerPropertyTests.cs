using System.Text;
using Daqifi.Desktop.Exporter;
using Xunit;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// Fixed-seed randomized property tests for <see cref="ExportFileNamer"/>: every file name it
/// hands out for one export is legal on Windows, macOS and Linux, fits 255 bytes, and opens a
/// file of its own.
///
/// <para>
/// The names are built from the inputs that broke file namers before: canonically equivalent
/// spellings, case variants (including the full case folding of the default macOS volume, where
/// <c>Straße</c> and <c>STRASSE</c> are one file), unpaired surrogates, control characters, path
/// separators, Windows device names, trailing dots and spaces, blank names, long runs of
/// combining marks and names longer than 255 bytes. The seed is fixed, so a failure is the same
/// failure on every run and on CI.
/// </para>
///
/// <para>
/// Each limit is a literal in this file and not the namer's own constant, so the test states
/// the rule by itself.
/// </para>
/// </summary>
public sealed class ExportFileNamerPropertyTests : IDisposable
{
    private const int Seed = 20261129;
    private const int Batches = 200;
    private const int MaxFileNameBytes = 255;

    /// <summary>The characters Windows refuses in a file name. Linux and macOS refuse only
    /// <c>/</c> and NUL, which are in this set too.</summary>
    private static readonly char[] InvalidOnAnyDesktop =
        [.. Enumerable.Range(0, 32).Select(c => (char)c), '"', '*', '/', ':', '<', '>', '?', '\\', '|'];

    /// <summary>The Windows device names, which a name must not start with before its first dot
    /// (<c>NUL.csv</c> is the NUL device on Windows 10, and the write is silently thrown away).</summary>
    private static readonly string[] WindowsDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    ];

    /// <summary>
    /// Groups of names that are ONE file somewhere: canonically equivalent (every macOS volume),
    /// case variants (macOS and Windows), and the full case folding of a case-insensitive APFS
    /// volume. Every APFS pair here was checked on a real APFS volume (macOS 26, 2026-11-29) by
    /// creating the first name and finding the second. Spelled with escapes, so an editor that
    /// normalizes this file cannot merge them.
    /// </summary>
    private static readonly string[][] SameFileGroups =
    [
        ["Run", "run", "RUN"],
        ["Caf\u00E9", "Cafe\u0301", "CAF\u00C9", "CAFE\u0301"],
        ["\u00C5", "A\u030A", "\u212B", "\u00E5"],                // Å, A + ring, Angstrom sign, å
        ["Stra\u00DFe", "STRASSE", "strasse", "STRA\u1E9EE"],     // ß, SS, ss, capital sharp s
        ["\uFB01le", "file", "FILE"],                             // ﬁ ligature
        ["\u03F4", "\u03B8", "\u0398"],                           // ϴ, θ, Θ
        ["\u1F80", "\u1F00\u03B9", "\u1F88"],                     // ᾀ, ἀι, ᾈ
        ["\U00010400", "\U00010428"],                             // Deseret capital and small long I
        ["\u01C5", "\u01C6", "\u01C4"],                           // ǅ, ǆ, Ǆ
        ["\u212A", "k", "K"],                                     // Kelvin sign
        ["\u017F", "s", "S"],                                     // long s
        // An unpaired surrogate is stored as U+FFFD by Linux and macOS, which keep names as UTF-8.
        ["\uD800", "\uDC00", "\uFFFD"],
    ];

    /// <summary>Fragments that are hostile on their own, glued together at random below.</summary>
    private static readonly string[] Fragments =
    [
        "", " ", "  ", "\t", ".", "..", " .", ". ", "x", "Run", "run 1", "a/b", "a\\b", "a_b",
        "a:b", "*", "?", "\"", "<", ">", "|", "\0", "\u0001", "\u001F", "\u007F", "\r\n",
        "CON", "con", "NUL", "nul.tar.gz", "aux.txt", "COM1", "lpt9", "COM\u00B9", "CON ", "PRN .x",
        "\uD800", "\uDBFF", "\uDC00", "\uFFFD", "\U0001F600", "\u200B", "\uFEFF",
        "e" + new string('\u0301', 300),                          // one text element of 601 bytes
        new string('\u6570', 120),                                // 360 bytes of UTF-8
        string.Concat(Enumerable.Repeat("\u0390", 120)),          // ΐ: 240 bytes, 360 decomposed
        string.Concat(Enumerable.Repeat("\U0001F600", 70)),     // 280 bytes of emoji
        new string('x', 260),
        "Session_4", "Run (2)", "run (2)",
        // Noncharacters: .NET's Normalize throws on U+FFFE, and macOS refuses a file name holding any.
        "\uFFFE", "\uFFFF", "\uFDD0", "\uFDEF", "\U0001FFFE", "\U0010FFFF", "before\uFFFEafter",
    ];

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "inv-export-namer-" + Guid.NewGuid().ToString("N"));

    public ExportFileNamerPropertyTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Every_name_in_every_batch_is_legal_on_every_desktop_and_fits_255_bytes()
    {
        foreach (var (batch, index) in RandomBatches().Select((b, i) => (b, i)))
        {
            var namer = new ExportFileNamer();
            foreach (var (name, id) in batch)
            {
                var file = namer.NextCsvName(name, id);
                var why = $"batch {index}, input {Escape(name)} (id {id}) -> {Escape(file)}";

                Assert.EndsWith(".csv", file, StringComparison.Ordinal);
                Assert.True(file.Length > ".csv".Length, $"empty base name: {why}");
                Assert.True(file.IndexOfAny(InvalidOnAnyDesktop) < 0, $"invalid character: {why}");
                Assert.False(IsWindowsDeviceName(file), $"Windows device name: {why}");
                Assert.False(file.EnumerateRunes().Any(IsNoncharacter), $"noncharacter, which macOS refuses: {why}");
                Assert.True(Encoding.UTF8.GetByteCount(file) <= MaxFileNameBytes, $"{Encoding.UTF8.GetByteCount(file)} UTF-8 bytes: {why}");
                // HFS+ stores the decomposed form and counts UTF-16 code units of it.
                var decomposed = WellFormed(file).Normalize(NormalizationForm.FormD);
                Assert.True(Encoding.UTF8.GetByteCount(decomposed) <= MaxFileNameBytes, $"{Encoding.UTF8.GetByteCount(decomposed)} decomposed UTF-8 bytes: {why}");
                Assert.True(decomposed.Length <= MaxFileNameBytes, $"{decomposed.Length} decomposed UTF-16 units: {why}");
            }
        }
    }

    /// <summary>
    /// No two names in one export are one file on a case-insensitive, normalization-insensitive
    /// volume. The key here is an independent, weaker spelling of that rule (NFC, then case folded
    /// one code point at a time); the full case folding the namer must also respect is pinned
    /// against <see cref="SameFileGroups"/> by the next test, which needs no APFS volume.
    /// </summary>
    [Fact]
    public void No_two_names_in_a_batch_are_one_file_under_NFC_and_case_folding()
    {
        foreach (var (batch, index) in RandomBatches().Select((b, i) => (b, i)))
        {
            var namer = new ExportFileNamer();
            var seen = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, id) in batch)
            {
                var file = namer.NextCsvName(name, id);
                var key = FoldedKey(file);
                Assert.False(seen.TryGetValue(key, out var earlier),
                    $"batch {index}: {Escape(file)} and {Escape(earlier ?? "")} are one file");
                seen.Add(key, file);
            }
        }
    }

    /// <summary>
    /// Every name in a group is one file on the default (case-insensitive) APFS volume, so one
    /// export of the whole group must hand out as many distinct files as the group has names.
    /// Checked by the pair's own spelling, not by writing files, so it holds on CI's Linux runner.
    /// </summary>
    [Fact]
    public void Names_that_are_one_file_on_macOS_get_distinct_files()
    {
        foreach (var group in SameFileGroups)
        {
            var namer = new ExportFileNamer();
            var files = group.Select((name, i) => namer.NextCsvName(name, i + 1)).ToList();

            for (var i = 1; i < files.Count; i++)
            {
                // A suffix proves the namer saw the collision: the later names must not come back
                // as the caller's own spelling.
                Assert.True(files[i] != group[i] + ".csv",
                    $"{Escape(group[i])} is the same file as {Escape(group[0])} on APFS but was named {Escape(files[i])} unchanged");
            }
        }
    }

    /// <summary>
    /// The file system this test runs on is the final judge: each name of a batch is written with
    /// its own index, and every file must still hold its own index afterwards. A collision means
    /// one write truncated another, which is the data loss the namer exists to prevent. On macOS
    /// and Windows this catches case and normalization collisions; on Linux it still catches the
    /// unpaired-surrogate ones.
    /// </summary>
    [Fact]
    public void Writing_every_name_of_a_batch_loses_no_file()
    {
        foreach (var (batch, index) in RandomBatches().Take(60).Select((b, i) => (b, i)))
        {
            var directory = Path.Combine(_directory, index.ToString());
            Directory.CreateDirectory(directory);
            var namer = new ExportFileNamer();
            var paths = batch.Select(entry => namer.NextCsvPath(directory, entry.Name, entry.Id)).ToList();

            for (var i = 0; i < paths.Count; i++) { File.WriteAllText(paths[i], i.ToString()); }

            for (var i = 0; i < paths.Count; i++)
            {
                Assert.True(File.ReadAllText(paths[i]) == i.ToString(),
                    $"batch {index}: {Escape(Path.GetFileName(paths[i]))} was overwritten by {Escape(Path.GetFileName(paths[int.Parse(File.ReadAllText(paths[i]))]))}");
            }
        }
    }

    [Fact]
    public void The_same_batch_always_gets_the_same_names()
    {
        foreach (var batch in RandomBatches().Take(50))
        {
            var first = new ExportFileNamer();
            var second = new ExportFileNamer();

            Assert.Equal(
                batch.Select(entry => first.NextCsvName(entry.Name, entry.Id)),
                batch.Select(entry => second.NextCsvName(entry.Name, entry.Id)));
        }
    }

    /// <summary>
    /// The batches every property runs over: some whole <see cref="SameFileGroups"/>, so that
    /// equivalent names meet in one export, plus random compositions of <see cref="Fragments"/>
    /// and group members. Session ids are drawn from a small range, so the fallback name
    /// <c>Session_n</c> collides too.
    /// </summary>
    private static IEnumerable<List<(string? Name, int Id)>> RandomBatches()
    {
        var random = new Random(Seed);
        for (var b = 0; b < Batches; b++)
        {
            var batch = new List<(string? Name, int Id)>();
            for (var g = random.Next(1, 4); g > 0; g--)
            {
                batch.AddRange(SameFileGroups[random.Next(SameFileGroups.Length)].Select(name => ((string?)name, random.Next(1, 10))));
            }

            for (var n = random.Next(5, 25); n > 0; n--)
            {
                batch.Add((RandomName(random), random.Next(1, 10)));
            }

            // Shuffle, so the group members are not always first and in order.
            batch = [.. batch.OrderBy(_ => random.Next())];
            yield return batch;
        }
    }

    private static string? RandomName(Random random)
    {
        if (random.Next(20) == 0) { return null; }

        var name = new StringBuilder();
        for (var parts = random.Next(1, 4); parts > 0; parts--)
        {
            name.Append(random.Next(3) == 0
                ? SameFileGroups[random.Next(SameFileGroups.Length)][0]
                : Fragments[random.Next(Fragments.Length)]);
        }

        return name.ToString();
    }

    /// <summary>U+FDD0..U+FDEF, and the last two code points of each of the 17 planes.</summary>
    private static bool IsNoncharacter(Rune rune) =>
        rune.Value is >= 0xFDD0 and <= 0xFDEF || rune.Value % 0x10000 >= 0xFFFE;

    /// <summary>The part before the first dot, less trailing spaces, is a device name.</summary>
    private static bool IsWindowsDeviceName(string file)
    {
        var dot = file.IndexOf('.');
        var stem = (dot < 0 ? file : file[..dot]).TrimEnd(' ');
        return WindowsDeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>NFC, then each code point upper- and lower-cased, after turning unpaired
    /// surrogates into U+FFFD as a UTF-8 file system does.</summary>
    private static string FoldedKey(string file)
    {
        var folded = new StringBuilder();
        foreach (var rune in WellFormed(file).Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            folded.Append(Rune.ToLowerInvariant(Rune.ToUpperInvariant(rune)).ToString());
        }

        return folded.ToString();
    }

    private static string WellFormed(string text) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));

    /// <summary>A name with everything outside printable ASCII spelled as an escape, so a
    /// failure message shows which of two look-alike names it means.</summary>
    private static string Escape(string? text) =>
        text is null ? "null" : "\"" + string.Concat(text.Select(c => c is >= ' ' and <= '~' ? c.ToString() : $"\\u{(int)c:X4}")) + "\"";
}
