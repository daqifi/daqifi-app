using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Research;
using Daqifi.Desktop.Exporter.Workbook;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #1019: the phone Logged Data pane shares a session through the system share sheet. The share
/// writes the CSV with the same exporter and options as Export into the platform's share folder,
/// deletes the files that earlier shares left there, and gives the sheet the file and the tap.
/// </summary>
/// <remarks>
/// The real view model and exporter over a real SQLite file; only the platform sheet is a fake,
/// because the test host is no phone. The list is given no rows: a share takes its session from
/// the command, as the row button gives it.
/// </remarks>
public sealed class MobileShareSessionTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "mobile-share-" + Guid.NewGuid().ToString("N"));

    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly FakeSharer _sharer;

    public MobileShareSessionTests()
    {
        Directory.CreateDirectory(_root);
        _contexts = TestDatabase.Contexts(Path.Combine(_root, "DAQiFiDatabase.db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
        _sharer = new FakeSharer(Path.Combine(_root, "share"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public async Task Share_WritesTheExportCsvAndOpensTheSheetWithItAndTheTap()
    {
        var session = Seed(1, "Bench run: 16ch", timestamps: 25);
        var appLogs = await OpenAsync();
        appLogs.ShareAnchorResolver = () => new Rect(120, 640, 1, 1);

        await appLogs.ShareSessionCommand.ExecuteAsync(session);

        var shared = Assert.Single(_sharer.Shares);
        Assert.Equal("Bench run_ 16ch.csv", Path.GetFileName(shared.Path));
        Assert.Equal(_sharer.ShareDirectory, Path.GetDirectoryName(Path.GetDirectoryName(shared.Path)));
        Assert.Equal("text/csv", shared.MimeType);
        Assert.Equal(new Rect(120, 640, 1, 1), shared.Anchor);

        // The same bytes Export writes: the same exporter, the same options.
        var exported = Path.Combine(_root, "exported.csv");
        Assert.True(NewExporter().TryExportLoggingSession(session, exported, exportRelativeTime: false,
            new Progress<int>(), CancellationToken.None, 0, 1));
        Assert.Equal(File.ReadAllText(exported), File.ReadAllText(shared.Path));
        Assert.Equal(1 + 25, File.ReadAllLines(shared.Path).Length);

        Assert.False(appLogs.IsBusy);
        Assert.Equal(string.Empty, appLogs.StatusMessage);
    }

    [Fact]
    public async Task Share_AsksForTheTypeOfFile_AndSharesThat()
    {
        var session = Seed(1, "Bench run", timestamps: 25);
        var appLogs = await OpenAsync();
        appLogs.FileTypeResolver = appLogs.FileTypeChoice.ShowAsync;

        var share = appLogs.ShareSessionCommand.ExecuteAsync(session);
        Assert.Equal((true, "SHARE AS", false), (appLogs.FileTypeChoice.IsOpen, appLogs.FileTypeChoice.Title, appLogs.IsBusy));
        appLogs.FileTypeChoice.PickCommand.Execute(ExportFileType.Parquet);
        await share;

        var shared = Assert.Single(_sharer.Shares);
        Assert.Equal(("Bench run.parquet", "application/octet-stream"), (Path.GetFileName(shared.Path), shared.MimeType));
        Assert.Equal("PAR1"u8.ToArray(), File.ReadAllBytes(shared.Path)[^4..]);
        Assert.Equal((false, false, ""), (appLogs.FileTypeChoice.IsOpen, appLogs.IsBusy, appLogs.StatusMessage));
    }

    [Fact]
    public async Task Share_IsCancelledByTheBackButtonAtTheQuestion()
    {
        var session = Seed(1, "Bench run", timestamps: 25);
        var appLogs = await OpenAsync();
        appLogs.FileTypeResolver = appLogs.FileTypeChoice.ShowAsync;

        var share = appLogs.ShareSessionCommand.ExecuteAsync(session);
        Assert.True(MobileBackNavigation.Close(appLogs));
        await share;

        Assert.False(appLogs.FileTypeChoice.IsOpen);
        Assert.Empty(_sharer.Shares);
        Assert.False(Directory.Exists(_sharer.ShareDirectory));
    }

    [Fact]
    public async Task OpenInSpreadsheet_WritesAWorkbookAndAsksWhatToDoWithIt()
    {
        var session = Seed(1, "Bench run: 16ch", timestamps: 25);
        var appLogs = await OpenAsync();

        await appLogs.OpenInSpreadsheetCommand.ExecuteAsync(session);

        Assert.Empty(_sharer.Shares);
        Assert.Empty(_sharer.Opened);
        var choice = appLogs.SpreadsheetChoice;
        Assert.True(choice.IsOpen);
        Assert.False(choice.HasNote);

        choice.OpenCommand.Execute(null);

        // The app that took the file can be one that shows no workbook, so Save and Share stay.
        Assert.True(choice.IsOpen);
        Assert.Equal(SpreadsheetChoiceViewModel.OpenedText, choice.Message);
        var opened = Assert.Single(_sharer.Opened);
        Assert.Equal("Bench run_ 16ch.xlsx", Path.GetFileName(opened.Path));
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", opened.MimeType);
        Assert.Equal(1 + 25, Exporter.WorkbookExporterTests.Read(opened.Path)["Data"].Count);
        Assert.Equal(string.Empty, appLogs.StatusMessage);

        await choice.ShareCommand.ExecuteAsync(null);

        Assert.False(choice.IsOpen);
        Assert.Equal((opened.Path, opened.MimeType), (Assert.Single(_sharer.Shares).Path, _sharer.Shares[0].MimeType));
    }

    [Fact]
    public async Task OpenInSpreadsheet_WithNoAppForIt_SaysSoAndKeepsTheOtherChoices()
    {
        var appLogs = await OpenAsync();
        _sharer.HasApp = false;
        await appLogs.OpenInSpreadsheetCommand.ExecuteAsync(Seed(1, "Bench", timestamps: 5));

        appLogs.SpreadsheetChoice.OpenCommand.Execute(null);

        Assert.True(appLogs.SpreadsheetChoice.IsOpen);
        Assert.Equal(SpreadsheetChoiceViewModel.NoAppText, appLogs.SpreadsheetChoice.Message);
    }

    [Fact]
    public async Task OpenInSpreadsheet_WhenTheSaveIsCancelled_ShowsTheChoiceAgain_AndBackClosesIt()
    {
        var appLogs = await OpenAsync();
        string? suggested = null;
        appLogs.SaveTypeResolver = (name, _) => { suggested = name; return Task.FromResult<global::Avalonia.Platform.Storage.IStorageFile?>(null); };
        await appLogs.OpenInSpreadsheetCommand.ExecuteAsync(Seed(1, "Bench", timestamps: 5));

        await appLogs.SpreadsheetChoice.SaveCommand.ExecuteAsync(null);

        Assert.Equal("Bench", suggested);
        Assert.False(appLogs.IsBusy);
        Assert.True(appLogs.SpreadsheetChoice.IsOpen);
        Assert.Single(Directory.GetFileSystemEntries(_sharer.ShareDirectory));
        Assert.True(MobileBackNavigation.Close(appLogs));
        Assert.False(appLogs.SpreadsheetChoice.IsOpen);
        Assert.Empty(Directory.GetFileSystemEntries(_sharer.ShareDirectory)); // no other app has it
    }

    /// <summary>The other app can read the file long after the user came back.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenInSpreadsheet_KeepsAFileThatAnotherAppGot(bool isShared)
    {
        var appLogs = await OpenAsync();
        await appLogs.OpenInSpreadsheetCommand.ExecuteAsync(Seed(1, "Bench", timestamps: 5));

        if (isShared) { await appLogs.SpreadsheetChoice.ShareCommand.ExecuteAsync(null); }
        else { appLogs.SpreadsheetChoice.OpenCommand.Execute(null); }
        appLogs.SpreadsheetChoice.Close();

        Assert.Single(Directory.GetFileSystemEntries(_sharer.ShareDirectory));
    }

    /// <summary>iOS: the share sheet opens and saves the file itself.</summary>
    [Fact]
    public async Task OpenInSpreadsheet_WhereOnlyTheShareSheetOpensFiles_GoesThereDirectly()
    {
        var appLogs = await OpenAsync();
        _sharer.CanOpen = false;

        await appLogs.OpenInSpreadsheetCommand.ExecuteAsync(Seed(1, "Bench", timestamps: 5));

        Assert.False(appLogs.SpreadsheetChoice.IsOpen);
        Assert.Equal("Bench.xlsx", Path.GetFileName(Assert.Single(_sharer.Shares).Path));
    }

    /// <summary>The phone has no choice of an average, so it takes the one that fits, and says so.</summary>
    [Fact]
    public async Task OpenInSpreadsheet_OfALongRecording_AveragesItAndSaysSo()
    {
        var session = Seed(1, "Long", timestamps: 100);
        var appLogs = await OpenAsync();
        appLogs.NewWorkbookExporter = () => new WorkbookExporter(_contexts) { MaxCells = 90 };

        await appLogs.OpenInSpreadsheetCommand.ExecuteAsync(session);

        var rows = Exporter.WorkbookExporterTests.Read(Assert.Single(Directory.GetFiles(_sharer.ShareDirectory, "*.xlsx", SearchOption.AllDirectories)))["Data"];
        Assert.InRange(rows.Count, 2, 1 + 30);
        Assert.Contains("the average of", appLogs.SpreadsheetChoice.Note);
    }

    /// <summary>
    /// Review of PR #1031: the sheet returns before the receiver reads the file. "Bench:1" and
    /// "Bench_1" have the same safe name, and the second share replaced the first file, so a late
    /// reader of the first share got the second session.
    /// </summary>
    [Fact]
    public async Task TwoSharesWithTheSameFileName_KeepEachFileForItsOwnReader()
    {
        var first = Seed(1, "Bench:1", timestamps: 3);
        var second = Seed(2, "Bench_1", timestamps: 9);
        var appLogs = await OpenAsync();

        await appLogs.ShareSessionCommand.ExecuteAsync(first);
        await appLogs.ShareSessionCommand.ExecuteAsync(second);

        Assert.Equal(2, _sharer.Shares.Count);
        Assert.All(_sharer.Shares, share => Assert.Equal("Bench_1.csv", Path.GetFileName(share.Path)));
        Assert.NotEqual(_sharer.Shares[0].Path, _sharer.Shares[1].Path);
        Assert.Equal(1 + 3, File.ReadAllLines(_sharer.Shares[0].Path).Length);
        Assert.Equal(1 + 9, File.ReadAllLines(_sharer.Shares[1].Path).Length);
    }

    [Fact]
    public async Task Share_DeletesOnlyTheSharesThatHaveExpired()
    {
        var expired = MakeEarlierShare("expired", FileSharer.ShareLifetime + TimeSpan.FromMinutes(1));
        var recent = MakeEarlierShare("recent", FileSharer.ShareLifetime - TimeSpan.FromMinutes(5));
        var session = Seed(1, "Session_1", timestamps: 3);
        var appLogs = await OpenAsync();

        await appLogs.ShareSessionCommand.ExecuteAsync(session);

        Assert.False(Directory.Exists(expired));
        Assert.True(Directory.Exists(recent));
        Assert.True(File.Exists(Assert.Single(_sharer.Shares).Path));
    }

    [Fact]
    public async Task Share_OfASessionWithNoSamples_SaysSoAndOpensNoSheet()
    {
        var session = Seed(1, "Empty", timestamps: 0);
        var appLogs = await OpenAsync();

        await appLogs.ShareSessionCommand.ExecuteAsync(session);

        Assert.Empty(_sharer.Shares);
        Assert.Empty(Directory.GetFileSystemEntries(_sharer.ShareDirectory));
        Assert.Equal("Couldn't prepare the session to share. Nothing was shared. Try again, or use Export.", appLogs.StatusMessage);
        Assert.False(appLogs.IsBusy);
    }

    [Fact]
    public async Task Share_WhenTheSheetFails_SaysSoAndIsNoLongerBusy()
    {
        var session = Seed(1, "Session_1", timestamps: 3);
        _sharer.Failure = new InvalidOperationException("no window to show the share sheet in");
        var appLogs = await OpenAsync();

        await appLogs.ShareSessionCommand.ExecuteAsync(session);

        Assert.Equal("Couldn't open the share sheet. Try again, or use Export.", appLogs.StatusMessage);
        Assert.False(appLogs.IsBusy);
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("xlsx")]
    [InlineData("h5")]
    public async Task Share_WhenTheStorageIsFull_SaysSoAndDoesNotSendTheUserToExport(string extension)
    {
        var session = Seed(1, "Session_1", timestamps: 3);
        var full = new FullStorage();
        var appLogs = await OpenAsync();
        appLogs.NewExporter = () => new OptimizedLoggingSessionExporter(full);
        appLogs.NewWorkbookExporter = () => new WorkbookExporter(full);
        appLogs.NewResearchExporter = () => new ResearchExporter(full);
        appLogs.FileTypeResolver = _ => Task.FromResult<ExportFileType?>(ExportFileType.All.Single(type => type.Extension == extension));

        await (extension == "xlsx" ? appLogs.OpenInSpreadsheetCommand : appLogs.ShareSessionCommand).ExecuteAsync(session);

        Assert.Empty(_sharer.Shares);
        Assert.Empty(Directory.GetFileSystemEntries(_sharer.ShareDirectory));
        Assert.Equal("There isn't enough free storage for this file, so nothing was shared. Free some storage, and try again.", appLogs.StatusMessage);
        Assert.False(appLogs.IsBusy);
    }

    /// <summary>With little storage left, Android empties the app's cache, also while the app writes there.</summary>
    [Theory]
    [InlineData("csv")]
    [InlineData("xlsx")]
    [InlineData("h5")]
    public async Task Share_WhenTheSystemTakesTheFolderAway_NamesTheStorage(string extension)
    {
        var session = Seed(1, "Session_1", timestamps: 3);
        var emptied = new EmptiedCache(_contexts, _sharer.ShareDirectory);
        var appLogs = await OpenAsync();
        appLogs.NewExporter = () => new OptimizedLoggingSessionExporter(emptied);
        appLogs.NewWorkbookExporter = () => new WorkbookExporter(emptied);
        appLogs.NewResearchExporter = () => new ResearchExporter(emptied);
        appLogs.FileTypeResolver = _ => Task.FromResult<ExportFileType?>(ExportFileType.All.Single(type => type.Extension == extension));

        await (extension == "xlsx" ? appLogs.OpenInSpreadsheetCommand : appLogs.ShareSessionCommand).ExecuteAsync(session);

        Assert.Empty(_sharer.Shares);
        Assert.StartsWith("There isn't enough free storage for this file", appLogs.StatusMessage);
    }

    /// <summary>The folder is gone when the exporter begins to read.</summary>
    private sealed class EmptiedCache(IDbContextFactory<LoggingContext> database, string shareDirectory) : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext()
        {
            if (Directory.Exists(shareDirectory)) { Directory.Delete(shareDirectory, recursive: true); }
            return database.CreateDbContext();
        }
    }

    /// <summary>Fails as a write to a full storage does, in the middle of the work of an exporter.</summary>
    private sealed class FullStorage : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext() =>
            throw new IOException("No space left on device", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);
    }

    [Theory]
    [InlineData(false, "Couldn't prepare the session to share. Nothing was shared. Try again, or use Export.")]
    [InlineData(true, "Couldn't make the spreadsheet. Try again, or use Export.")]
    public async Task Share_WhenThePlatformGivesNoFolder_SaysSoAndIsNoLongerBusy(bool asWorkbook, string message)
    {
        var session = Seed(1, "Session_1", timestamps: 3);
        _sharer.DirectoryFailure = new IOException("no cache folder");
        var appLogs = await OpenAsync();

        await (asWorkbook ? appLogs.OpenInSpreadsheetCommand : appLogs.ShareSessionCommand).ExecuteAsync(session);

        Assert.Equal(message, appLogs.StatusMessage);
        Assert.False(appLogs.IsBusy);
        Assert.False(appLogs.SpreadsheetChoice.IsOpen);
        Assert.Empty(_sharer.Shares);
        Assert.Empty(_sharer.Opened);
    }

    [Fact]
    public async Task Share_WithNoShareSheetOnThisHead_IsHiddenAndDoesNothing()
    {
        var session = Seed(1, "Session_1", timestamps: 3);
        var appLogs = await OpenAsync(withSharer: false);

        await appLogs.ShareSessionCommand.ExecuteAsync(session);

        Assert.False(appLogs.CanShare);
        Assert.False(Directory.Exists(_sharer.ShareDirectory));
        Assert.Equal(string.Empty, appLogs.StatusMessage);
    }

    [Fact]
    public async Task ShareFromTheViewer_SharesTheViewedSession()
    {
        Seed(1, "Session_1", timestamps: 3);
        Seed(2, "Session_2", timestamps: 4);
        var appLogs = await OpenAsync(listed: [new LoggingSession { ID = 1, Name = "Session_1" }, new LoggingSession { ID = 2, Name = "Session_2" }]);
        typeof(LoggedSessionsMobileViewModel)
            .GetField("_viewedSessionId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(appLogs, 2);

        await appLogs.ShareViewedSessionCommand.ExecuteAsync(null);

        var shared = Assert.Single(_sharer.Shares);
        Assert.Equal("Session_2.csv", Path.GetFileName(shared.Path));
        Assert.Equal(1 + 4, File.ReadAllLines(shared.Path).Length);
    }

    /// <summary>Review of PR #1031: the viewer covers the list, so a share from it must show its
    /// progress above the viewer, and say there when it fails.</summary>
    [Fact]
    public async Task ShareFromTheViewer_ShowsItsProgressAndItsFailureInTheViewer()
    {
        Seed(1, "Session_1", timestamps: 3);
        _sharer.Failure = new InvalidOperationException("no window to show the share sheet in");
        var appLogs = await OpenAsync(listed: [new LoggingSession { ID = 1, Name = "Session_1" }]);
        OpenTheViewerOn(appLogs, 1);
        // A list load goes on on a pool thread here, and can raise an event after it reads as idle (#1315).
        var overlay = new ConcurrentQueue<bool>();
        appLogs.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(appLogs.ShowBusyOverlay)) { overlay.Enqueue(appLogs.ShowBusyOverlay); }
        };

        await appLogs.ShareViewedSessionCommand.ExecuteAsync(null);

        Assert.Contains(true, overlay);
        Assert.False(appLogs.ShowBusyOverlay);
        Assert.Equal("Couldn't open the share sheet. Try again, or use Export.", appLogs.ViewerNotice);
        Assert.True(appLogs.ViewerHasNotice);
    }

    [Fact]
    public async Task AReloadWhileTheViewerIsOpen_DoesNotCoverTheViewer()
    {
        var appLogs = await OpenAsync(listed: [new LoggingSession { ID = 1, Name = "Session_1" }]);
        OpenTheViewerOn(appLogs, 1);
        // A list load goes on on a pool thread here, and can raise an event after it reads as idle (#1315).
        var overlay = new ConcurrentQueue<bool>();
        var sawBusy = false;
        appLogs.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(appLogs.IsBusy) && appLogs.IsBusy) { sawBusy = true; }
            if (e.PropertyName == nameof(appLogs.ShowBusyOverlay)) { overlay.Enqueue(appLogs.ShowBusyOverlay); }
        };

        appLogs.RefreshSessions();
        await Eventually.True(() => appLogs.Loaded && !appLogs.IsBusy);

        Assert.True(sawBusy, "Arrangement: the reload never ran.");
        Assert.DoesNotContain(true, overlay);
    }

    [Fact]
    public void A_file_that_waited_for_the_choice_has_its_hour_from_the_hand_over()
    {
        var share = Directory.CreateDirectory(Path.Combine(_root, "waited")).FullName;
        var path = Path.Combine(share, "recording.xlsx");
        File.WriteAllText(path, "rows");
        Directory.SetLastWriteTimeUtc(share, DateTime.UtcNow.AddMinutes(-59));

        FileSharer.BeginLifetime(path);

        FileSharer.DeleteExpiredShares(_root, DateTime.UtcNow.AddMinutes(30));
        Assert.True(File.Exists(path));
        FileSharer.DeleteExpiredShares(_root, DateTime.UtcNow.AddMinutes(61));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void DeleteExpiredShares_OfAFolderThatIsNotThere_Succeeds() =>
        Assert.True(FileSharer.DeleteExpiredShares(Path.Combine(_root, "never-made"), DateTime.UtcNow));

    private string MakeEarlierShare(string name, TimeSpan age)
    {
        var folder = Path.Combine(_sharer.ShareDirectory, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Earlier.csv"), "time,AI0\n");
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow - age);
        return folder;
    }

    private static void OpenTheViewerOn(LoggedSessionsMobileViewModel appLogs, int sessionId)
    {
        typeof(LoggedSessionsMobileViewModel)
            .GetField("_viewedSessionId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(appLogs, sessionId);
        appLogs.IsViewerOpen = true;
    }

    private OptimizedLoggingSessionExporter NewExporter() => new(_contexts) { LocalZone = TimeZoneInfo.Utc };

    private async Task<LoggedSessionsMobileViewModel> OpenAsync(IReadOnlyList<LoggingSession>? listed = null, bool withSharer = true)
    {
        var appLogs = new LoggedSessionsMobileViewModel(() => listed ?? [], action => { action(); return Task.CompletedTask; })
        {
            Sharer = withSharer ? _sharer : null,
            NewExporter = NewExporter,
            NewWorkbookExporter = () => new WorkbookExporter(_contexts),
            NewResearchExporter = () => new ResearchExporter(_contexts),
        };
        // The constructor starts the first load; a share while it holds IsBusy is dropped.
        await Eventually.True(() => appLogs.Loaded && !appLogs.IsBusy);
        return appLogs;
    }

    /// <summary>Stores a session with one analog channel and <paramref name="timestamps"/> samples,
    /// and returns the detached row the list would hand the command.</summary>
    private LoggingSession Seed(int id, string name, int timestamps)
    {
        using var context = _contexts.CreateDbContext();
        var start = new DateTime(2026, 12, 11, 9, 0, 0, DateTimeKind.Utc);
        var session = new LoggingSession { ID = id, Name = name, SessionStart = start };
        context.Sessions.Add(session);
        for (var i = 0; i < timestamps; i++)
        {
            context.Samples.Add(new DataSample
            {
                LoggingSession = session,
                LoggingSessionID = id,
                DeviceName = "Nyquist",
                DeviceSerialNo = "SERIAL-1",
                ChannelName = "AI0",
                Color = "#FFD32F2F",
                Type = ChannelType.Analog,
                TimestampTicks = start.AddMilliseconds(10 * i).Ticks,
                Value = i * 0.5,
            });
        }

        context.SaveChanges();
        return new LoggingSession { ID = id, Name = name };
    }

    private sealed class FakeSharer(string directory) : IFileSharer
    {
        public string ShareDirectory => DirectoryFailure is null ? directory : throw DirectoryFailure;

        public Exception? DirectoryFailure { get; set; }

        public List<(string Path, string MimeType, Rect? Anchor)> Shares { get; } = [];

        public Exception? Failure { get; set; }

        public Task ShareAsync(string path, string mimeType, Rect? anchor)
        {
            if (Failure is not null) { throw Failure; }
            Shares.Add((path, mimeType, anchor));
            return Task.CompletedTask;
        }

        public List<(string Path, string MimeType)> Opened { get; } = [];

        public bool CanOpen { get; set; } = true;

        public bool HasApp { get; set; } = true;

        public bool Open(string path, string mimeType)
        {
            if (HasApp) { Opened.Add((path, mimeType)); }
            return HasApp;
        }
    }
}
