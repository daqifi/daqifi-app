using System.Reflection;
using Avalonia;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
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
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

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
        Assert.Equal(Path.Combine(_sharer.ShareDirectory, "Bench run_ 16ch.csv"), shared.Path);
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
    public async Task Share_DeletesTheFilesEarlierSharesLeft()
    {
        Directory.CreateDirectory(_sharer.ShareDirectory);
        var earlier = Path.Combine(_sharer.ShareDirectory, "Earlier session.csv");
        File.WriteAllText(earlier, "time,AI0\n");
        var session = Seed(1, "Session_1", timestamps: 3);
        var appLogs = await OpenAsync();

        await appLogs.ShareSessionCommand.ExecuteAsync(session);

        Assert.Equal(["Session_1.csv"], Directory.GetFiles(_sharer.ShareDirectory).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Share_OfASessionWithNoSamples_SaysSoAndOpensNoSheet()
    {
        var session = Seed(1, "Empty", timestamps: 0);
        var appLogs = await OpenAsync();

        await appLogs.ShareSessionCommand.ExecuteAsync(session);

        Assert.Empty(_sharer.Shares);
        Assert.Empty(Directory.GetFiles(_sharer.ShareDirectory));
        Assert.Equal("Couldn't prepare the session to share. Nothing was shared — see logs.", appLogs.StatusMessage);
        Assert.False(appLogs.IsBusy);
    }

    [Fact]
    public async Task Share_WhenTheSheetFails_SaysSoAndIsNoLongerBusy()
    {
        var session = Seed(1, "Session_1", timestamps: 3);
        _sharer.Failure = new InvalidOperationException("no window to show the share sheet in");
        var appLogs = await OpenAsync();

        await appLogs.ShareSessionCommand.ExecuteAsync(session);

        Assert.Equal("Couldn't open the share sheet — see logs.", appLogs.StatusMessage);
        Assert.False(appLogs.IsBusy);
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

    [Fact]
    public void DeleteEarlierFiles_OfAFolderThatIsNotThere_Succeeds() =>
        Assert.True(FileSharer.DeleteEarlierFiles(Path.Combine(_root, "never-made")));

    private OptimizedLoggingSessionExporter NewExporter() => new(_contexts) { LocalZone = TimeZoneInfo.Utc };

    private async Task<LoggedSessionsMobileViewModel> OpenAsync(IReadOnlyList<LoggingSession>? listed = null, bool withSharer = true)
    {
        var appLogs = new LoggedSessionsMobileViewModel(() => listed ?? [], action => { action(); return Task.CompletedTask; })
        {
            Sharer = withSharer ? _sharer : null,
            NewExporter = NewExporter,
        };
        // The constructor starts the first load; a share while it holds IsBusy is dropped.
        var deadline = DateTime.UtcNow + Timeout;
        while (!appLogs.Loaded || appLogs.IsBusy)
        {
            Assert.True(DateTime.UtcNow < deadline, "the first APP LOGS load never finished");
            await Task.Delay(10);
        }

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
        public string ShareDirectory { get; } = directory;

        public List<(string Path, string MimeType, Rect? Anchor)> Shares { get; } = [];

        public Exception? Failure { get; set; }

        public Task ShareAsync(string path, string mimeType, Rect? anchor)
        {
            if (Failure is not null) { throw Failure; }
            Shares.Add((path, mimeType, anchor));
            return Task.CompletedTask;
        }
    }
}
