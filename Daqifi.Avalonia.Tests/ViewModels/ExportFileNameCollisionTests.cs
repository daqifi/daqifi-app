using System.Globalization;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins the export dialog's promise that selecting N sessions produces N files.
///
/// <para>
/// The regression: <c>ResolveExportTargets</c> named each destination
/// <c>{sanitized session name}.csv</c> with no check that the name was already taken, and
/// <c>OptimizedLoggingSessionExporter.RunExport</c> opens its <c>StreamWriter</c> with
/// <c>append: false</c>. Two selected sessions sharing a name therefore resolved to ONE path, the
/// second truncating the first — and because both writes succeeded, the dialog reported "Export
/// complete". The user was told the export worked, one CSV was missing, and the survivor held only
/// the later session's rows. Nothing threw, nothing was logged, and nothing about the result was
/// recoverable from.
/// </para>
///
/// <para>
/// End-to-end on purpose. Everything below the substituted session-name source is the production
/// path: the dialog's own export command, the real target resolution and pre-flight, the real
/// <see cref="Daqifi.Desktop.Exporter.OptimizedLoggingSessionExporter"/>, and a real SQLite
/// database — so the assertions are about files that actually exist on disk with the rows they
/// should hold, not about a naming helper in isolation. Only the name source is substituted, and
/// only because <c>LoggingManager.Instance</c> is a lazy singleton that resolves
/// <c>App.ServiceProvider</c> and so cannot be touched without an app host.
/// </para>
/// </summary>
public sealed class ExportFileNameCollisionTests : IDisposable
{
    /// <summary>Throwaway root for this test's database and exported CSVs. Never the real DAQiFi
    /// data directory (see <see cref="TestDataDirectory"/>).</summary>
    private readonly string _root;
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private int _nextSessionId;

    public ExportFileNameCollisionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "daqifi-export-collision-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _contexts = TestDatabase.Contexts(Path.Combine(_root, "DAQiFiDatabase.db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        // Nothing to unpool first: TestDatabase's connections are not pooled, so each one has
        // already released its handle on the file by the time it is disposed.
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort — a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    /// <summary>
    /// The three ways two selected sessions end up wanting the same file, all named by issue #186:
    /// the user renamed both rows to the same thing; the same SD card log was imported twice so both
    /// rows carry the importer's generated name; and — the case a set keyed on the RAW name would
    /// miss — two genuinely different names that collide only after sanitization, because <c>/</c>
    /// is not a legal file-name character and becomes <c>_</c>.
    /// </summary>
    [Theory]
    [InlineData("Test", "Test", "Test.csv", "Test (2).csv")]
    [InlineData("SD Import - LOG_001", "SD Import - LOG_001", "SD Import - LOG_001.csv", "SD Import - LOG_001 (2).csv")]
    [InlineData("a/b", "a_b", "a_b.csv", "a_b (2).csv")]
    public async Task Two_sessions_with_colliding_names_each_get_their_own_csv(
        string firstName, string secondName, string firstFile, string secondFile)
    {
        // Distinct channel names as well as distinct values, so a file can be attributed to exactly
        // one session by its header alone — independent of how the CSV formats a double.
        var first = SeedSession(firstName, "AI0", 1.25);
        var second = SeedSession(secondName, "AI1", 2.5);
        var destination = Path.Combine(_root, "export");

        var viewModel = new ExportDialogViewModel(_contexts, new[] { first, second });
        await viewModel.ExportToDirectoryAsync(destination);

        // The dialog reported success before this fix too — that is what made the loss silent, and
        // it must still be the truth afterwards.
        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);

        var firstPath = Path.Combine(destination, firstFile);
        var secondPath = Path.Combine(destination, secondFile);
        Assert.True(File.Exists(firstPath), $"'{firstName}' was not exported: {firstFile} is missing. Present: {Present(destination)}");
        Assert.True(File.Exists(secondPath), $"'{secondName}' was not exported: {secondFile} is missing. Present: {Present(destination)}");

        var firstCsv = await File.ReadAllTextAsync(firstPath);
        var secondCsv = await File.ReadAllTextAsync(secondPath);

        // Each file holds ITS session's channel and value, and not the other's. Asserting the
        // absence matters as much as the presence: the truncating write left one file that existed,
        // was non-empty, and contained the WRONG session's rows.
        Assert.Contains("AI0", firstCsv, StringComparison.Ordinal);
        Assert.DoesNotContain("AI1", firstCsv, StringComparison.Ordinal);
        Assert.Contains(1.25.ToString(CultureInfo.InvariantCulture), firstCsv, StringComparison.Ordinal);

        Assert.Contains("AI1", secondCsv, StringComparison.Ordinal);
        Assert.DoesNotContain("AI0", secondCsv, StringComparison.Ordinal);
        Assert.Contains(2.5.ToString(CultureInfo.InvariantCulture), secondCsv, StringComparison.Ordinal);
    }

    /// <summary>
    /// A session name holding a Unicode noncharacter made <c>string.Normalize</c> throw (U+FFFE),
    /// and Export All resolves every target before its try block, so the whole export faulted. And
    /// macOS refuses a file name holding any noncharacter. The noncharacter becomes <c>_</c>, and
    /// the session exports next to an ordinary one.
    /// </summary>
    [Theory]
    [InlineData("before\uFFFEafter", "before_after.csv")]
    [InlineData("x\uFDD0", "x_.csv")]
    [InlineData("y\U0010FFFF", "y_.csv")]
    public async Task A_session_name_with_a_noncharacter_exports_next_to_an_ordinary_one(string name, string file)
    {
        var odd = SeedSession(name, "AI0", 1.25);
        var ordinary = SeedSession("Morning run", "AI1", 2.5);
        var destination = Path.Combine(_root, "export");

        var viewModel = new ExportDialogViewModel(_contexts, new[] { odd, ordinary });
        await viewModel.ExportToDirectoryAsync(destination);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Equal(
            new[] { file, "Morning run.csv" }.Order(StringComparer.Ordinal).ToArray(),
            Directory.GetFiles(destination).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// The mobile writer hands <see cref="ExportFileNamer.WithSuffix"/> a stem that did not come
    /// through the namer's sanitizer, so counting and folding must not throw on a noncharacter.
    /// </summary>
    [Fact]
    public void A_noncharacter_in_a_raw_stem_does_not_throw()
    {
        Assert.Equal(5, ExportFileNamer.FileNameBytes("a\uFFFEb"));
        Assert.Equal("a\uFFFEb (2)", ExportFileNamer.WithSuffix("a\uFFFEb", 2, ".csv", "x"));
    }

    /// <summary>
    /// Two sessions with blank stored names must still get a file each, and neither may be called
    /// <c>.csv</c>. This one passed before the fix as well — <see cref="LoggingSession.Name"/>
    /// substitutes <c>"Session {ID}"</c> for a blank name, so the two were already distinct by the
    /// time the exporter saw them. It is here so that fallback cannot be "simplified" away without
    /// something failing, since nothing downstream would notice two blanks collapsing into one.
    /// </summary>
    [Fact]
    public async Task Sessions_with_blank_names_still_get_a_file_each()
    {
        var first = SeedSession("   ", "AI0", 1.25);
        var second = SeedSession(string.Empty, "AI1", 2.5);
        var destination = Path.Combine(_root, "export");

        var viewModel = new ExportDialogViewModel(_contexts, new[] { first, second });
        await viewModel.ExportToDirectoryAsync(destination);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Equal(2, Directory.GetFiles(destination).Length);
        Assert.True(File.Exists(Path.Combine(destination, $"Session {first.ID}.csv")), Present(destination));
        Assert.True(File.Exists(Path.Combine(destination, $"Session {second.ID}.csv")), Present(destination));
    }

    /// <summary>
    /// The ordinary case, so the fix cannot be "disambiguate everything": distinct names keep the
    /// exact file names they always had, with no " (2)" suffix anywhere.
    /// </summary>
    [Fact]
    public async Task Distinctly_named_sessions_keep_their_own_names()
    {
        var first = SeedSession("Morning run", "AI0", 1.25);
        var second = SeedSession("Afternoon run", "AI1", 2.5);
        var destination = Path.Combine(_root, "export");

        var viewModel = new ExportDialogViewModel(_contexts, new[] { first, second });
        await viewModel.ExportToDirectoryAsync(destination);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Equal(
            new[] { "Afternoon run.csv", "Morning run.csv" },
            Directory.GetFiles(destination).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// Two spellings of the same word — <c>Café</c> composed (U+00E9) and decomposed (e + U+0301) —
    /// are one file on macOS, whose volumes resolve canonically equivalent names to the same entry,
    /// but two distinct UTF-16 strings to an ordinal comparer. Left unhandled that is this whole
    /// bug again, one encoding removed.
    ///
    /// <para>
    /// Asserted against <see cref="ExportFileNamer"/> directly rather than by exporting and looking
    /// for the files: the file-existence form of this check only fails on a normalization-insensitive
    /// volume, so it would pass on CI's Linux runner with the fix reverted and pin nothing.
    /// </para>
    /// </summary>
    [Fact]
    public void Canonically_equivalent_names_are_treated_as_a_collision()
    {
        // Spelled with escapes, not literal characters: the two forms are indistinguishable in an
        // editor, and a tool that normalized this file would quietly gut the test.
        const string composedName = "Caf\u00E9";     // é as a single code point
        const string decomposedName = "Cafe\u0301";  // e followed by a combining acute
        var namer = new ExportFileNamer();

        var composed = namer.NextName(composedName, 1);
        var decomposed = namer.NextName(decomposedName, 2);

        Assert.Equal(composedName, composed);
        Assert.NotEqual(composed, decomposed);
        // The written name keeps the caller's own spelling — only the collision key is normalized.
        Assert.Equal(decomposedName + " (2)", decomposed);
    }

    /// <summary>
    /// A default (case-insensitive) APFS volume folds case as Unicode does in full, so <c>\uFB01le</c>
    /// and <c>file</c>, and <c>Stra\u00DFe</c> and <c>STRASSE</c>, are each ONE file there (checked
    /// on a real APFS volume). This test used to assert the opposite for the ligature, on the belief
    /// that no file system merges it; macOS does, and the second export truncated the first.
    /// Asserted on the names, like the test above, so it bites on CI's Linux runner.
    /// </summary>
    [Fact]
    public void Names_that_differ_only_by_full_case_folding_are_treated_as_a_collision()
    {
        var namer = new ExportFileNamer();

        Assert.Equal("\uFB01le", namer.NextName("\uFB01le", 1));
        Assert.Equal("file (2)", namer.NextName("file", 2));
        Assert.Equal("Stra\u00DFe", namer.NextName("Stra\u00DFe", 3));
        Assert.Equal("STRASSE (2)", namer.NextName("STRASSE", 4));
    }

    /// <summary>
    /// Linux and macOS store a name as UTF-8, where an unpaired surrogate becomes U+FFFD. So two
    /// session names that differ only in which lone surrogate they carry open one file there.
    /// The rest of such a name is still normalized: <c>Caf\u00E9</c> composed and decomposed are one
    /// file on macOS whether or not a lone surrogate follows.
    /// </summary>
    [Fact]
    public void Names_that_differ_only_by_an_unpaired_surrogate_are_treated_as_a_collision()
    {
        var namer = new ExportFileNamer();

        Assert.Equal("Caf\u00E9\uD800", namer.NextName("Caf\u00E9\uD800", 1));
        Assert.Equal("Cafe\u0301\uDC00 (2)", namer.NextName("Cafe\u0301\uDC00", 2));
        Assert.Equal("Caf\u00E9\uFFFD (3)", namer.NextName("Caf\u00E9\uFFFD", 3));
    }

    /// <summary>
    /// On Windows 10 <c>NUL.csv</c> is the NUL device and <c>CON.csv</c> the console: the export
    /// says it succeeded and no file exists. The part before the first dot decides.
    /// </summary>
    [Theory]
    [InlineData("NUL", "_NUL")]
    [InlineData("con", "_con")]
    [InlineData("aux.txt", "_aux.txt")]
    [InlineData("COM1", "_COM1")]
    [InlineData("LPT\u00B9", "_LPT\u00B9")]
    [InlineData("CON .x", "_CON .x")]
    [InlineData("CONSOLE", "CONSOLE")]
    [InlineData("COM10", "COM10")]
    public void A_Windows_device_name_gets_a_leading_underscore(string sessionName, string expected)
    {
        Assert.Equal(expected, ExportFileNamer.SafeName(sessionName, 1));
    }

    /// <summary>
    /// The characters Windows refuses are replaced on every OS, not only on Windows: the file is
    /// often copied to a Windows PC or a FAT/exFAT stick, and one session gets one name everywhere.
    /// </summary>
    [Fact]
    public void Characters_Windows_refuses_are_replaced_on_every_OS()
    {
        Assert.Equal("a_b_c_d_e_f_g_h_i_j", ExportFileNamer.SafeName("a\\b:c*d?e\"f<g>h|i\u0001j", 1));
    }

    /// <summary>Writes one session with a single sample into the temp database and returns the
    /// detached row the Logged Data list would hand the dialog (id + name).</summary>
    private LoggingSession SeedSession(string name, string channelName, double value)
    {
        // Session ids are assigned by the app, not by SQLite (Sessions.ID has no autoincrement
        // annotation), so the seeder has to supply its own.
        var id = ++_nextSessionId;
        using var context = _contexts.CreateDbContext();
        var session = new LoggingSession { ID = id, Name = name, SessionStart = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        context.Sessions.Add(session);
        context.SaveChanges();

        context.Samples.Add(new DataSample
        {
            LoggingSession = session,
            LoggingSessionID = session.ID,
            DeviceName = "Nyquist",
            DeviceSerialNo = "SERIAL-1",
            ChannelName = channelName,
            Color = "#FFD32F2F",
            Type = ChannelType.Analog,
            TimestampTicks = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks,
            Value = value,
        });
        context.SaveChanges();

        return new LoggingSession { ID = session.ID, Name = name };
    }

    /// <summary>What actually landed in the destination, for an assertion message that says why.</summary>
    private static string Present(string directory) =>
        Directory.Exists(directory)
            ? "[" + string.Join(", ", Directory.GetFiles(directory).Select(Path.GetFileName)) + "]"
            : "(destination directory does not exist)";
}
