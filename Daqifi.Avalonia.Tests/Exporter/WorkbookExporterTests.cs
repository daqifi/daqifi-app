using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Workbook;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>The export of a stored session as an Excel workbook, from the database to the file and to its program.</summary>
public sealed class WorkbookExporterTests : IDisposable
{
    private const string SERIAL = "9090539562006014104";
    private static readonly DateTime Start = new(2026, 6, 1, 9, 0, 0);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "daqifi-workbook-" + Guid.NewGuid().ToString("N"));
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private int _nextSessionId;

    public WorkbookExporterTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "db"));
        _contexts = TestDatabase.Contexts(Path.Combine(_root, "db", "DAQiFiDatabase.db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private string[] Files => Directory.GetFiles(_root).Select(f => Path.GetFileName(f)!).Order().ToArray();

    /// <summary>The workbook must not be a second opinion: each cell is the cell of the CSV export.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    public async Task The_data_is_the_data_of_the_csv_export(int window)
    {
        var session = Seed("Pump test", times: 100);
        var csv = Path.Combine(_root, "a.csv");
        Assert.True(new OptimizedLoggingSessionExporter(_contexts).ExportAverageSamples(session, csv, window, true, null!, CancellationToken.None, 0, 1));

        var book = await ExportAsync(session, window == 1 ? null : window);

        var expected = File.ReadAllLines(csv).Select(l => l.Split(DaqifiSettingsDelimiter())).ToList();
        var actual = book["Data"];
        Assert.Equal(["Time", "Seconds", .. expected[0].Skip(1)], actual[0]);
        Assert.Equal(expected.Count, actual.Count);
        for (var row = 1; row < expected.Count; row++)
        {
            // The first column is the date, which the CSV with relative times does not have.
            var seconds = double.Parse(expected[row][0], CultureInfo.InvariantCulture);
            Assert.Equal(seconds, Number(actual[row][1]));
            Assert.Equal(Start.AddSeconds(seconds), new DateTime(1899, 12, 30).AddDays(Number(actual[row][0])), TimeSpan.FromMilliseconds(0.1));
            for (var column = 1; column < expected[row].Length; column++)
            {
                var text = actual[row].ElementAtOrDefault(column + 1) ?? "";
                if (expected[row][column].Length == 0) { Assert.Equal("", text); }
                else { Assert.Equal(double.Parse(expected[row][column], CultureInfo.InvariantCulture), Number(text)); }
            }
        }
    }

    [Fact]
    public async Task The_last_sheet_says_what_was_recorded()
    {
        var session = Seed("=HYPERLINK(\"x\") <&> \u0001", times: 10, utcOffsetMinutes: -210);
        session.GapCount = 2;
        session.PartialSourceLogPath = "log.csv";

        var sheet = (await ExportAsync(session, window: 4))["Recording"];

        Assert.Equal(["Name", "=HYPERLINK(\"x\") <&> \uFFFD"], sheet[0]);
        Assert.Contains(sheet, row => row is ["Time zone", "UTC-03:30"]);
        Assert.Contains(sheet, row => row is ["Samples", "15"]);
        Assert.Contains(sheet, row => row[0].Contains("average of 4 rows", StringComparison.Ordinal));
        Assert.Contains(sheet, row => row[0].Contains("2 gaps", StringComparison.Ordinal));
        Assert.Contains(sheet, row => row[0].StartsWith("Some data of the original file", StringComparison.Ordinal));
        // From all samples, not from the averages. AI0 is 0 to 9, and DIO3 is there at each second time.
        Assert.Equal(["AI0 (V)", "10", "0", "9", "4.5"], sheet[^2]);
        Assert.Equal(["DIO3 (0/1)", "5", "0", "1", "0.4"], sheet[^1]);
    }

    [Fact]
    public async Task A_recording_that_is_longer_than_a_sheet_goes_on_in_the_next_one()
    {
        var path = Path.Combine(_root, "a.xlsx");
        Assert.True(await new WorkbookExporter(_contexts) { MaxRows = 41 }.ExportAsync(Seed("Long", times: 100), path, null, false));

        var book = Read(path);

        Assert.Equal(["Data", "Data 2", "Data 3", "Recording"], book.Keys);
        Assert.Equal([41, 41, 21], book.Values.Take(3).Select(s => s.Count));
        Assert.All(book.Values.Take(3), s => Assert.Equal("Seconds", s[0][1]));
        Assert.Equal(Enumerable.Range(0, 100).Select(i => i / 100.0), book.Values.Take(3).SelectMany(s => s.Skip(1)).Select(r => Number(r[1])));
        Assert.Contains(book["Recording"], r => r[0].Contains("“Data 3”", StringComparison.Ordinal));
    }

    /// <summary>The numbers and dates in the file are for programs, so a decimal comma or another calendar must not get into them.</summary>
    [Theory]
    [InlineData("de-DE")]
    [InlineData("sv-SE")]
    [InlineData("th-TH")]
    [InlineData("ar-SA")]
    public async Task The_language_of_the_computer_does_not_change_the_workbook(string culture)
    {
        var session = Seed("Pump test", times: 40, utcOffsetMinutes: -210);
        var expected = await ExportAsync(session, window: 3);

        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal(expected, await ExportAsync(session, window: 3));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    /// <summary>The average that the failure names must fit, and it leaves what was at the path.</summary>
    [Fact]
    public async Task A_recording_that_is_too_long_leaves_no_file_and_names_an_average_that_fits()
    {
        var session = Seed("Long", times: 100);
        var exporter = new WorkbookExporter(_contexts) { MaxCells = 120 };
        var path = Path.Combine(_root, "a.xlsx");

        var tooLong = await Assert.ThrowsAsync<WorkbookTooLongException>(() => exporter.ExportAsync(session, path, null, false));
        Assert.Empty(Files);

        Assert.True(tooLong.AverageWindow > 1);
        Assert.True(await exporter.ExportAsync(session, path, tooLong.AverageWindow, false));
        Assert.True(Read(path)["Data"].Skip(1).Count() * 4 <= 120);
    }

    /// <summary>
    /// A read of a day of samples takes 45 s, so the average comes from the counts in the chunks. The samples of this
    /// recording cannot be read, and the message must come all the same.
    /// </summary>
    [Fact]
    public async Task A_recording_in_chunks_that_is_too_long_is_not_read()
    {
        using var context = _contexts.CreateDbContext();
        var session = new LoggingSession { ID = ++_nextSessionId, Name = "Long", SessionStart = Start };
        context.Sessions.Add(session);
        context.SaveChanges();
        context.Database.OpenConnection();
        var connection = (Microsoft.Data.Sqlite.SqliteConnection)context.Database.GetDbConnection();
        for (var part = 0; part < 3; part++)
        {
            // Two boards, and 100 times of each in each part.
            var samples = Enumerable.Range(part * 100, 100).SelectMany(i => new[] { ("A", 0), ("B", 3) }.Select(board => new DataSample
            {
                LoggingSessionID = session.ID, DeviceName = board.Item1, DeviceSerialNo = board.Item1, ChannelName = "AI0", Color = "#FFD32F2F",
                Type = ChannelType.Analog, TimestampTicks = Start.AddMilliseconds(i * 10 + board.Item2).Ticks, Value = i,
            })).ToList();
            using var transaction = connection.BeginTransaction();
            SampleChunkStore.Append(connection, session.ID, samples);
            transaction.Commit();
        }

        context.Database.ExecuteSqlRaw("UPDATE SampleChunks SET Data = CAST(substr(Data, 1, length(Data) - 1) || x'00' AS BLOB)");

        var tooLong = await Assert.ThrowsAsync<WorkbookTooLongException>(() => new WorkbookExporter(_contexts) { MaxCells = 400 }
            .ExportAsync(new LoggingSession { ID = session.ID, Name = "Long" }, Path.Combine(_root, "a.xlsx"), null, false));

        // 600 times of 2 channels and 2 columns for the time.
        Assert.Equal(6, tooLong.AverageWindow);
        Assert.Empty(Files);
    }

    [Fact]
    public async Task A_board_that_did_not_know_the_time_gives_text_and_not_a_wrong_date()
    {
        var data = (await ExportAsync(Seed("No clock", times: 3, start: new DateTime(1, 1, 1, 0, 0, 5))))["Data"];

        Assert.Equal("0001-01-01 00:00:05.000", data[1][0]);
        Assert.Equal(0.02, Number(data[3][1]));
    }

    [Fact]
    public async Task No_samples_a_cancel_and_a_file_that_is_there_leave_everything_as_it_was()
    {
        var path = Path.Combine(_root, "a.xlsx");
        Assert.False(await new WorkbookExporter(_contexts).ExportAsync(Seed("Empty", times: 0), path, null, false));
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new WorkbookExporter(_contexts)
            .ExportAsync(Seed("Pump test"), path, null, false, cancellationToken: cancel.Token));
        Assert.Empty(Files);

        await File.WriteAllTextAsync(path, "keep me");
        await Assert.ThrowsAnyAsync<IOException>(() => new WorkbookExporter(_contexts).ExportAsync(Seed("Pump test"), path, null, false));
        Assert.Equal(["a.xlsx"], Files);
        Assert.Equal("keep me", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task One_click_writes_the_workbook_opens_it_and_closes_the_dialog()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "Pump test.xlsx"), "keep me");
        var choices = new ExportChoicesStore(Path.Combine(_root, "db", "choices.xml"));
        choices.Save(new ExportChoices(null, RelativeTime: true, Average: true, AverageWindow: 5));
        var opened = new List<string>();
        using var dialog = ToOpen(Seed("Pump test"), choices, path => { opened.Add(path); return Task.FromResult(true); });
        var closed = 0;
        dialog.WorkbookOpened += () => closed++;

        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.Equal([Path.Combine(_root, "Pump test (2).xlsx")], opened);
        Assert.Equal(1, closed);
        Assert.Equal(opened[0], dialog.OpenedWorkbook);
        // All samples, whatever the last export did, and that choice stays for the next export.
        Assert.Equal(1 + 100, Read(opened[0])["Data"].Count);
        Assert.True(choices.Load() is { Average: true, AverageWindow: 5 });
    }

    [Fact]
    public async Task With_no_program_for_a_workbook_the_dialog_stays_and_says_so()
    {
        using var dialog = ToOpen(Seed("Pump test"), new ExportChoicesStore(Path.Combine(_root, "db", "choices.xml")), _ => Task.FromResult(false));
        dialog.WorkbookOpened += () => Assert.Fail("The dialog must stay.");

        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(dialog.ExportSucceeded);
        Assert.Contains("Google Sheets", dialog.ExportResultMessage);
        Assert.Null(dialog.OpenedWorkbook);
        Assert.Equal(["Pump test.xlsx"], Files);
    }

    [Fact]
    public async Task Try_again_after_a_recording_that_is_too_long_offers_the_average_that_fits()
    {
        var opened = 0;
        using var dialog = ToOpen(Seed("Long"), new ExportChoicesStore(Path.Combine(_root, "db", "choices.xml")),
            _ => { opened++; return Task.FromResult(true); }, maxCells: 120);

        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.False(dialog.ExportSucceeded);
        Assert.Contains("too long for a spreadsheet", dialog.ExportResultMessage);
        Assert.Equal(0, opened);

        dialog.RetryExportCommand.Execute(null);
        Assert.True(dialog.ExportAverageSelected);
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.True(dialog.ExportSucceeded, dialog.ExportResultMessage);
        Assert.Equal(1, opened);
        // Not all samples, so a second click must not get this file.
        Assert.Null(dialog.OpenedWorkbook);
    }

    /// <summary>
    /// Export All: a workbook for each session, with no name used twice and none too long for a file system. One
    /// recording that is too long does not stop the others.
    /// </summary>
    [Fact]
    public async Task Export_all_writes_a_workbook_for_each_session()
    {
        var longName = new string('n', 300);
        LoggingSession[] sessions = [Seed("Pump", times: 5), Seed("Pump", times: 6), Seed("Long", times: 100), Seed(longName, times: 7)];
        var folder = Directory.CreateDirectory(Path.Combine(_root, "all.csv")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "Pump.xlsx"), "keep me");
        var dialog = new ExportDialogViewModel(_contexts, sessions) { MaxWorkbookCells = 200, ExportFilePath = folder };
        Assert.True(dialog.ExportAsCsv);

        dialog.ExportAsWorkbook = true;
        Assert.Equal(folder, dialog.ExportFilePath);
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);

        var names = Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["Pump (2).xlsx", "Pump (3).xlsx", "Pump.xlsx", new string('n', 250) + ".xlsx"], names);
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(folder, "Pump.xlsx")));
        Assert.Equal(1 + 6, Read(Path.Combine(folder, "Pump (3).xlsx"))["Data"].Count);
        Assert.False(dialog.ExportSucceeded);
        Assert.StartsWith("Exported 3 of 4 sessions. 'Long.xlsx' was not written", dialog.ExportResultMessage);

        // Try again does not put the average that Long needs on all of them.
        dialog.RetryExportCommand.Execute(null);
        Assert.False(dialog.ExportAverageSelected);
    }

    [Fact]
    public void The_file_type_moves_the_path_through_all_three_types()
    {
        using var dialog = new ExportDialogViewModel(_contexts, Seed("Pump test").ID, _ => "Pump test") { ExportFilePath = Path.Combine(_root, "a.csv") };
        Assert.True(dialog.ExportAsCsv);

        // As two radio buttons do it: the new one is set before the old one is cleared, or after.
        dialog.ExportAsWorkbook = true;
        Assert.Equal(Path.Combine(_root, "a.xlsx"), dialog.ExportFilePath);
        dialog.ExportAsPage = true;
        dialog.ExportAsWorkbook = false;
        Assert.Equal(Path.Combine(_root, "a.html"), dialog.ExportFilePath);
        dialog.ExportAsPage = false;
        dialog.ExportAsWorkbook = true;
        Assert.Equal(Path.Combine(_root, "a.xlsx"), dialog.ExportFilePath);
        Assert.Equal("a.xlsx", dialog.ExportFilePickerOptions(dialog.ExportFilePath).SuggestedFileName);
        Assert.False(dialog.ExportAsCsv);
    }

    [Fact]
    public void A_second_click_gets_the_same_file_until_it_or_the_session_changes()
    {
        var path = Path.Combine(_root, "a.xlsx");
        File.WriteAllText(path, "book");
        var session = new LoggingSession { ID = 1, Name = "Pump test", RecordingId = Guid.NewGuid(), SampleCount = 5 };
        var books = new OpenedWorkbooks();
        Assert.Null(books.Find(session));

        books.Remember(session, path);
        Assert.Equal(path, books.Find(session));

        session.SampleCount = 6;
        Assert.Null(books.Find(session));
        session.SampleCount = 5;
        File.WriteAllText(path, "edited by the user");
        Assert.Null(books.Find(session));
        File.Delete(path);
        Assert.Null(books.Find(session));
    }

    [Theory]
    [InlineData(0, "A")]
    [InlineData(25, "Z")]
    [InlineData(26, "AA")]
    [InlineData(701, "ZZ")]
    [InlineData(702, "AAA")]
    public void Columns_have_the_names_of_a_spreadsheet(int column, string name) => Assert.Equal(name, WorkbookFile.ColumnName(column));

    private ExportDialogViewModel ToOpen(LoggingSession session, ExportChoicesStore choices, Func<string, Task<bool>> openFile,
        long maxCells = WorkbookExporter.DEFAULT_MAX_CELLS)
    {
        var dialog = new ExportDialogViewModel(_contexts, session.ID, _ => session.Name) { OpenFile = openFile, MaxWorkbookCells = maxCells };
        dialog.ApplyRememberedChoices(choices, _root);
        dialog.PrepareToOpen();
        return dialog;
    }

    private static char DaqifiSettingsDelimiter() => Daqifi.Desktop.Models.DaqifiSettings.Instance.CsvDelimiter[0];

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    private async Task<Dictionary<string, List<string[]>>> ExportAsync(LoggingSession session, int? window = null)
    {
        var path = Path.Combine(_root, "a.xlsx");
        Assert.True(await new WorkbookExporter(_contexts).ExportAsync(session, path, window, replaceExisting: true));
        return Read(path);
    }

    /// <summary>Each sheet by its name, in order, as rows of texts. An empty cell is an empty text, and an empty row is left out.</summary>
    internal static Dictionary<string, List<string[]>> Read(string path)
    {
        XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        using var zip = ZipFile.OpenRead(path);
        XDocument Part(string name)
        {
            using var stream = zip.GetEntry(name)!.Open();
            return XDocument.Load(stream);
        }

        return Part("xl/workbook.xml").Descendants(main + "sheet").Select((sheet, i) => (
                Name: sheet.Attribute("name")!.Value,
                Rows: Part($"xl/worksheets/sheet{i + 1}.xml").Descendants(main + "row").Where(r => r.HasElements).Select(row =>
                {
                    var cells = row.Elements(main + "c").ToDictionary(c => c.Attribute("r")!.Value.TrimEnd("0123456789".ToCharArray()), c => c.Value);
                    var last = Enumerable.Range(0, 30).Last(c => cells.ContainsKey(WorkbookFile.ColumnName(c)));
                    return Enumerable.Range(0, last + 1).Select(c => cells.GetValueOrDefault(WorkbookFile.ColumnName(c), "")).ToArray();
                }).ToList()))
            .ToDictionary(s => s.Name, s => s.Rows);
    }

    /// <summary>AI0 at each time and DIO3 at each second one, 100 times a second.</summary>
    private LoggingSession Seed(string name, int times = 100, int? utcOffsetMinutes = null, DateTime? start = null)
    {
        var first = start ?? Start;
        var samples = times + (times + 1) / 2;
        using var context = _contexts.CreateDbContext();
        var session = new LoggingSession { ID = ++_nextSessionId, Name = name, SessionStart = first, SampleCount = samples, UtcOffsetMinutes = utcOffsetMinutes };
        context.Sessions.Add(session);
        context.SaveChanges();
        for (var i = 0; i < times; i++)
        {
            Add("AI0", ChannelType.Analog, i);
            if (i % 2 == 0) { Add("DIO3", ChannelType.Digital, i / 2 % 2); }

            void Add(string channel, ChannelType type, double value) => context.Samples.Add(new DataSample
            {
                LoggingSessionID = session.ID, DeviceName = "NYQUIST-7E31", DeviceSerialNo = SERIAL, ChannelName = channel, Color = "#FFD32F2F",
                Type = type, TimestampTicks = first.AddMilliseconds(i * 10).Ticks, Value = value,
            });
        }

        context.SaveChanges();
        return new LoggingSession { ID = session.ID, Name = name };
    }
}
