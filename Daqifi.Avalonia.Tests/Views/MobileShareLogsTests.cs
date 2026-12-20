using System.IO.Compression;
using Avalonia;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #1176: Settings > ABOUT > Share app logs on the phone. The share packs the current log and the
/// newest archive (only the app's own <c>DAQifiAppLog*.log</c> files) into one zip in the share
/// folder, and gives the sheet the zip and the tap.
/// </summary>
/// <remarks>
/// Real files in a temporary log folder; only the platform sheet is a fake, because the test host
/// is no phone.
/// </remarks>
public sealed class MobileShareLogsTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "mobile-share-logs-" + Guid.NewGuid().ToString("N"));

    private readonly string _logs;
    private readonly FakeSharer _sharer;

    public MobileShareLogsTests()
    {
        _logs = Path.Combine(_root, "Logs");
        Directory.CreateDirectory(_logs);
        _sharer = new FakeSharer(Path.Combine(_root, "share"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public async Task Share_ZipsTheCurrentAndThePreviousLogAndOpensTheSheetWithTheTap()
    {
        WriteLog("DAQifiAppLog.0.log", "older archive\n", minutesAgo: 120);
        WriteLog("DAQifiAppLog.1.log", "previous log\n", minutesAgo: 60);
        WriteLog("DAQifiAppLog.log", "today's entries\n", minutesAgo: 0);
        // Not the app's log: it must not go to support.
        WriteLog("other.log", "not ours\n", minutesAgo: 0);
        File.WriteAllText(Path.Combine(_logs, "DAQiFiDatabase.db"), "not a log");
        var about = NewAbout();

        await about.ShareLogsAsync(new Rect(10, 600, 300, 44));

        var shared = Assert.Single(_sharer.Shares);
        Assert.Equal("application/zip", shared.MimeType);
        Assert.Equal(new Rect(10, 600, 300, 44), shared.Anchor);
        Assert.Equal(_sharer.ShareDirectory, Path.GetDirectoryName(Path.GetDirectoryName(shared.Path)));
        Assert.Matches(@"^DAQiFi-app-log-\d{8}-\d{6}\.zip$", Path.GetFileName(shared.Path));
        Assert.Equal(
            [("DAQifiAppLog.1.log", "previous log\n"), ("DAQifiAppLog.log", "today's entries\n")],
            ReadZip(shared.Path));
        Assert.Equal(string.Empty, about.ShareLogsMessage);
        Assert.False(about.IsSharingLogs);
    }

    [Fact]
    public void ALogWithNoArchive_IsSharedAlone()
    {
        WriteLog("DAQifiAppLog.log", "first run\n", minutesAgo: 0);

        var path = AppLogShare.WriteShareFile(_logs, _sharer.ShareDirectory, DateTime.Now);

        Assert.Equal([("DAQifiAppLog.log", "first run\n")], ReadZip(path!));
    }

    /// <summary>
    /// NLog opens the log for each line (KeepFileOpen is false), so a share can read while a line
    /// goes in. The share must not fail, and it gets the lines that are there.
    /// </summary>
    [Fact]
    public void TheLoggerWritesDuringTheShare_TheShareStillWorks()
    {
        var current = Path.Combine(_logs, "DAQifiAppLog.log");
        using var writer = new FileStream(current, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var line = "2026-12-17 10:00:00 LEVEL=INFO: a line\n"u8.ToArray();
        writer.Write(line);
        writer.Flush();

        var path = AppLogShare.WriteShareFile(_logs, _sharer.ShareDirectory, DateTime.Now);
        writer.Write(line);
        writer.Flush();

        var (name, text) = Assert.Single(ReadZip(path!));
        Assert.Equal("DAQifiAppLog.log", name);
        Assert.Equal("2026-12-17 10:00:00 LEVEL=INFO: a line\n", text);
    }

    [Fact]
    public async Task NoLogYet_SaysSoAndOpensNoSheet()
    {
        var about = NewAbout();

        await about.ShareLogsAsync(anchor: null);

        Assert.Empty(_sharer.Shares);
        Assert.Equal("There is no app log to share yet.", about.ShareLogsMessage);
        // Nothing to share, so no empty folder waits for the expiry.
        Assert.False(Directory.Exists(_sharer.ShareDirectory) && Directory.EnumerateFileSystemEntries(_sharer.ShareDirectory).Any());
    }

    [Fact]
    public async Task TheSheetFails_TheMessageSaysSoAndNothingThrows()
    {
        WriteLog("DAQifiAppLog.log", "entries\n", minutesAgo: 0);
        _sharer.Failure = new InvalidOperationException("no window");
        var about = NewAbout();

        await about.ShareLogsAsync(anchor: null);

        Assert.Equal("Couldn't open the share sheet. Try again.", about.ShareLogsMessage);
        Assert.False(about.IsSharingLogs);
    }

    [Fact]
    public async Task ASecondTapWhileTheFirstShareRuns_SharesOnce()
    {
        WriteLog("DAQifiAppLog.log", "entries\n", minutesAgo: 0);
        var release = new TaskCompletionSource();
        _sharer.Gate = release.Task;
        var about = NewAbout();

        var first = about.ShareLogsAsync(anchor: null);
        await WaitUntil(() => _sharer.Shares.Count == 1);
        await about.ShareLogsAsync(anchor: null);
        release.SetResult();
        await first;

        Assert.Single(_sharer.Shares);
    }

    [Fact]
    public async Task ASuccessfulShare_ClearsTheLastFailureMessage()
    {
        WriteLog("DAQifiAppLog.log", "entries\n", minutesAgo: 0);
        _sharer.Failure = new InvalidOperationException("no window");
        var about = NewAbout();
        await about.ShareLogsAsync(anchor: null);

        _sharer.Failure = null;
        await about.ShareLogsAsync(anchor: null);

        Assert.Single(_sharer.Shares);
        Assert.Equal(string.Empty, about.ShareLogsMessage);
    }

    [Fact]
    public void AHeadWithNoShareSheet_HidesTheItem()
    {
        Assert.False(new MobileAboutViewModel { Sharer = null }.CanShareLogs);
        Assert.True(NewAbout().CanShareLogs);
    }

    /// <summary>A share also deletes the shares that have expired, as the session share does.</summary>
    [Fact]
    public void AShare_DeletesTheExpiredShares()
    {
        WriteLog("DAQifiAppLog.log", "entries\n", minutesAgo: 0);
        var expired = Path.Combine(_sharer.ShareDirectory, "old");
        Directory.CreateDirectory(expired);
        File.WriteAllText(Path.Combine(expired, "old.zip"), "x");
        Directory.SetLastWriteTimeUtc(expired, DateTime.UtcNow - FileSharer.ShareLifetime - TimeSpan.FromMinutes(1));

        var path = AppLogShare.WriteShareFile(_logs, _sharer.ShareDirectory, DateTime.Now);

        Assert.False(Directory.Exists(expired));
        Assert.True(File.Exists(path));
    }

    private MobileAboutViewModel NewAbout() => new() { Sharer = _sharer, LogDirectory = _logs };

    private void WriteLog(string name, string text, int minutesAgo)
    {
        var path = Path.Combine(_logs, name);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromMinutes(minutesAgo));
    }

    private static List<(string Name, string Text)> ReadZip(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return zip.Entries.Select(entry =>
        {
            using var reader = new StreamReader(entry.Open());
            return (entry.FullName, reader.ReadToEnd());
        }).ToList();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(10);
        }
    }

    private sealed class FakeSharer(string directory) : IFileSharer
    {
        public string ShareDirectory { get; } = directory;

        public List<(string Path, string MimeType, Rect? Anchor)> Shares { get; } = [];

        public Exception? Failure { get; set; }

        public Task Gate { get; set; } = Task.CompletedTask;

        public Task ShareAsync(string path, string mimeType, Rect? anchor)
        {
            if (Failure is not null) { throw Failure; }
            Shares.Add((path, mimeType, anchor));
            return Gate;
        }
    }
}
