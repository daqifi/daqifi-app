using System.Reflection;
using Avalonia;
using Avalonia.Platform.Storage;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Research;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #1327: Cancel stops an export or a share on the phone Logged Data pane, leaves no file and shows
/// no error, and the overlay's bar shows the percentage.
/// </summary>
/// <remarks>
/// The real view model, writer and exporter over a real SQLite file. Reports come back at once, on
/// the thread that sends them (<see cref="InlineContext"/>), so a test can push Cancel at an exact
/// point. The picked file and folder are Avalonia's own path-based storage items.
/// </remarks>
public sealed class MobileCancelExportTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "mobile-cancel-" + Guid.NewGuid().ToString("N"));

    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly FakeSharer _sharer;
    private int _readsAfterCancel;

    public MobileCancelExportTests()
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
    public async Task Cancel_during_a_share_leaves_no_file_and_the_next_share_works()
    {
        var session = Seed(1, "Run");
        var appLogs = Open();
        appLogs.IsViewerOpen = true;
        var stop = CancelWhen(appLogs, () => true);

        await Inline(() => appLogs.ShareSessionCommand.ExecuteAsync(session));

        Assert.Equal(LoggedSessionsMobileViewModel.ShareCancelled, appLogs.StatusMessage);
        Assert.False(appLogs.ViewerHasNotice);
        Assert.Empty(_sharer.Shares);
        Assert.Empty(Directory.GetFileSystemEntries(_sharer.ShareDirectory));
        AssertTheReadStopped();
        AssertIdle(appLogs);

        stop.Dispose();
        await Inline(() => appLogs.ShareSessionCommand.ExecuteAsync(session));

        Assert.True(File.Exists(Assert.Single(_sharer.Shares)));
        Assert.Equal(string.Empty, appLogs.StatusMessage);
    }

    /// <summary>The file is complete, and the exporter does not look at the token again. The sheet must
    /// still not open. Cancel comes just before the share continues from its write.</summary>
    [Fact]
    public async Task Cancel_at_the_end_of_a_share_opens_no_sheet_and_leaves_no_file()
    {
        var session = Seed(1, "Run");
        var appLogs = Open();
        // The write waits until the command awaits it, so the command always continues with a post.
        using var awaited = new ManualResetEventSlim();
        appLogs.NewExporter = () => NewExporter(new ActOnContext(_contexts, () => awaited.Wait(TimeSpan.FromSeconds(10))));
        var completeBeforeCancel = false;

        var share = Inline(() => appLogs.ShareSessionCommand.ExecuteAsync(session), beforePost: () =>
        {
            if (completeBeforeCancel || Directory.GetFiles(_sharer.ShareDirectory, "Run.csv", SearchOption.AllDirectories).Length == 0) { return; }
            completeBeforeCancel = true;
            appLogs.CancelBusyCommand.Execute(null);
        });
        awaited.Set();
        await share;

        Assert.True(completeBeforeCancel);
        Assert.Equal(LoggedSessionsMobileViewModel.ShareCancelled, appLogs.StatusMessage);
        Assert.Empty(_sharer.Shares);
        Assert.Empty(Directory.GetFileSystemEntries(_sharer.ShareDirectory));
    }

    /// <summary>The sheet has its own way to close, and a Cancel there would stop nothing.</summary>
    [Fact]
    public async Task Cancel_is_gone_when_the_share_sheet_opens()
    {
        var session = Seed(1, "Run");
        var appLogs = Open();
        bool? shown = null;
        _sharer.OnShare = () => shown = appLogs.CanCancelBusy;

        await Inline(() => appLogs.ShareSessionCommand.ExecuteAsync(session));

        Assert.False(shown);
    }

    /// <summary>A picker that fails is no cancel: the user must read why nothing was exported.</summary>
    [Theory]
    [InlineData(false, "Couldn't open the file picker. Nothing was exported. Try again.")]
    [InlineData(true, "Couldn't open the folder picker. Nothing was exported. Try again.")]
    public async Task A_picker_that_fails_is_reported_and_the_pane_stays_usable(bool all, string message)
    {
        var session = Seed(1, "Run");
        var appLogs = Open();
        appLogs.Sessions.Add(session);
        appLogs.SaveFileResolver = _ => throw new InvalidOperationException("no picker");
        appLogs.SaveFolderResolver = () => Task.FromException<IStorageFolder?>(new InvalidOperationException("no picker"));

        await Inline(() => all
            ? appLogs.ExportAllCommand.ExecuteAsync(null)
            : appLogs.ExportSessionCommand.ExecuteAsync(session));

        Assert.Equal(message, appLogs.StatusMessage);
        AssertIdle(appLogs);
    }

    [Theory]
    [InlineData("an earlier export")]
    [InlineData("")]
    public async Task Cancel_during_an_export_keeps_the_earlier_file_and_removes_an_empty_one(string earlier)
    {
        var session = Seed(1, "Run");
        var picked = Path.Combine(_root, "Run.csv");
        File.WriteAllText(picked, earlier);
        var appLogs = Open();
        appLogs.SaveFileResolver = _ => Task.FromResult<IStorageFile?>(PickedFile(picked));
        var stop = CancelWhen(appLogs, () => true);

        await Inline(() => appLogs.ExportSessionCommand.ExecuteAsync(session));

        Assert.Equal(LoggedSessionsMobileViewModel.ExportCancelled, appLogs.StatusMessage);
        Assert.Equal(earlier.Length > 0, File.Exists(picked));
        if (earlier.Length > 0) { Assert.Equal(earlier, File.ReadAllText(picked)); }
        AssertIdle(appLogs);

        stop.Dispose();
        if (earlier.Length == 0) { File.WriteAllText(picked, ""); } // the next pick makes it again
        await Inline(() => appLogs.ExportSessionCommand.ExecuteAsync(session));

        Assert.Equal("Exported 1 session to Run.csv.", appLogs.StatusMessage);
        Assert.Contains("AI0", File.ReadAllText(picked), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("h5", false)]
    [InlineData("mat", true)]
    [InlineData("parquet", true)]
    [InlineData("tdms", false)]
    public async Task An_export_writes_the_type_of_file_that_the_user_picked(string extension, bool all)
    {
        var type = ExportFileType.All.Single(t => t.Extension == extension);
        var folder = Directory.CreateDirectory(Path.Combine(_root, "picked")).FullName;
        var appLogs = Open();
        appLogs.NewResearchExporter = () => new ResearchExporter(_contexts);
        foreach (var id in new[] { 1, 2 }) { appLogs.Sessions.Add(Seed(id, "Run")); }
        appLogs.FileTypeResolver = _ => Task.FromResult<ExportFileType?>(type);
        appLogs.SaveFolderResolver = () => Task.FromResult<IStorageFolder?>(PickedFolder(folder));
        appLogs.SaveFileResolver = _ => throw new InvalidOperationException("the CSV picker");
        appLogs.SaveTypeResolver = (name, picked) => Task.FromResult<IStorageFile?>(PickedFile(Path.Combine(folder, $"{name}.{picked.Extension}")));
        if (!all) { File.WriteAllText(Path.Combine(folder, "Run." + extension), ""); } // the picker makes it

        await Inline(() => all
            ? appLogs.ExportAllCommand.ExecuteAsync(null)
            : appLogs.ExportSessionCommand.ExecuteAsync(appLogs.Sessions[0]));

        string[] expected = all ? [$"Run (2).{extension}", $"Run.{extension}"] : [$"Run.{extension}"];
        Assert.Equal(expected, Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
        Assert.All(Directory.GetFiles(folder), f => Assert.True(new FileInfo(f).Length > 100));
        AssertIdle(appLogs);
    }

    /// <summary>The files before the Cancel stay, as on the desktop, and the text says how many.</summary>
    [Fact]
    public async Task Cancel_during_export_all_keeps_the_complete_files_and_starts_no_other()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "picked")).FullName;
        var appLogs = Open();
        foreach (var id in new[] { 1, 2, 3 }) { appLogs.Sessions.Add(Seed(id, $"Run {id}")); }
        appLogs.SaveFolderResolver = () => Task.FromResult<IStorageFolder?>(PickedFolder(folder));
        using var stop = CancelWhen(appLogs, () => File.Exists(Path.Combine(folder, "Run 1.csv")));

        await Inline(() => appLogs.ExportAllCommand.ExecuteAsync(null));

        Assert.Equal(["Run 1.csv"], Directory.GetFiles(folder).Select(Path.GetFileName));
        Assert.Equal("Export cancelled. 1 of 3 sessions are in the folder picked as Run 1.csv.", appLogs.StatusMessage);
        AssertTheReadStopped();
        AssertIdle(appLogs);
    }

    /// <summary>
    /// An export or a share holds the phone awake while it writes, and not while a picker or the share
    /// sheet waits for the user. A cancel and a database that cannot be read end it too.
    /// </summary>
    [Theory]
    [InlineData("export", "complete")]
    [InlineData("export", "cancel")]
    [InlineData("export", "failure")]
    [InlineData("export all", "complete")]
    [InlineData("export all", "cancel")]
    [InlineData("export all", "failure")]
    [InlineData("share", "complete")]
    [InlineData("share", "cancel")]
    [InlineData("share", "failure")]
    public async Task An_export_keeps_the_phone_awake_only_while_it_writes(string operation, string end)
    {
        var session = Seed(1, "Run");
        var folder = Directory.CreateDirectory(Path.Combine(_root, "picked")).FullName;
        var appLogs = Open();
        appLogs.Sessions.Add(session);
        var keepAwake = new RecordingKeepAwake();
        appLogs.KeepAwake = keepAwake;
        var writing = new List<int>();
        var waiting = new List<int>();
        appLogs.NewExporter = () => NewExporter(new ActOnContext(_contexts, () =>
        {
            writing.Add(keepAwake.Held);
            if (end == "cancel") { appLogs.CancelBusyCommand.Execute(null); }
            if (end == "failure") { throw new InvalidOperationException("the database cannot be read"); }
        }));
        _sharer.OnShare = () => waiting.Add(keepAwake.Held);
        appLogs.SaveFileResolver = _ =>
        {
            waiting.Add(keepAwake.Held);
            return Task.FromResult<IStorageFile?>(PickedFile(Path.Combine(folder, "Run.csv")));
        };
        appLogs.SaveFolderResolver = () =>
        {
            waiting.Add(keepAwake.Held);
            return Task.FromResult<IStorageFolder?>(PickedFolder(folder));
        };

        await Inline(() => operation switch
        {
            "export" => appLogs.ExportSessionCommand.ExecuteAsync(session),
            "export all" => appLogs.ExportAllCommand.ExecuteAsync(null),
            _ => appLogs.ShareSessionCommand.ExecuteAsync(session),
        });

        Assert.NotEmpty(writing);
        Assert.All(writing, held => Assert.Equal(1, held));
        Assert.All(waiting, held => Assert.Equal(0, held));
        Assert.Equal(0, keepAwake.Held);
    }

    [Fact]
    public void A_cancelled_export_all_says_what_is_in_the_folder()
    {
        Assert.Equal("Export cancelled.",
            LoggedSessionsMobileViewModel.ExportAllStatus([], 3, "Documents", cancelled: true));
        Assert.Equal("Export cancelled. 2 of 3 sessions are in the folder Documents.",
            LoggedSessionsMobileViewModel.ExportAllStatus(["a.csv", "b.csv"], 3, "Documents", cancelled: true));
        // Cancel came after the last file: nothing was stopped.
        Assert.Equal("Exported 2 sessions to the folder Documents.",
            LoggedSessionsMobileViewModel.ExportAllStatus(["a.csv", "b.csv"], 2, "Documents", cancelled: true));
    }

    // ---- The overlay ----

    [Fact]
    public void The_bar_moves_until_the_first_percentage_and_then_shows_it()
    {
        var appLogs = Open();
        appLogs.IsBusy = true;
        var progress = Inline(() => appLogs.BusyProgress("Exporting…", appLogs.AllowCancel()));
        Assert.True(appLogs.IsBusyBarMoving);

        progress.Report(72);

        Assert.False(appLogs.IsBusyBarMoving);
        Assert.Equal(72, appLogs.BusyPercent);
        Assert.Equal("Exporting… 72%", appLogs.BusyMessage);
    }

    /// <summary>A delete and a reload are busy too, and have no percentage and no Cancel.</summary>
    [Fact]
    public void A_busy_operation_that_does_not_allow_cancel_shows_none()
    {
        var appLogs = Open();

        appLogs.IsBusy = true;

        Assert.False(appLogs.CanCancelBusy);
        Assert.False(appLogs.CancelBusyCommand.CanExecute(null));
        Assert.True(appLogs.IsBusyBarMoving);
        Assert.False(MobileBackNavigation.Close(appLogs));

        appLogs.IsBusy = false;
        Assert.False(appLogs.IsBusyBarMoving);
    }

    [Fact]
    public void A_late_report_changes_nothing_after_cancel_or_in_the_next_operation()
    {
        var appLogs = Open();
        appLogs.IsBusy = true;
        var cancelled = Inline(() => appLogs.BusyProgress("Exporting…", appLogs.AllowCancel()));
        cancelled.Report(40);
        appLogs.CancelBusyCommand.Execute(null);

        cancelled.Report(50);

        Assert.Equal("Cancelling…", appLogs.BusyMessage);
        Assert.Equal(40, appLogs.BusyPercent);
        Assert.False(appLogs.CanCancelBusy);

        appLogs.IsBusy = false;
        cancelled.Report(60);
        Assert.False(appLogs.ShowBusyOverlay);

        // An operation that ended with no Cancel, and then a list reload.
        appLogs.IsBusy = true;
        var ended = Inline(() => appLogs.BusyProgress("Exporting…", appLogs.AllowCancel()));
        appLogs.IsBusy = false;
        appLogs.IsBusy = true;
        ended.Report(99);
        Assert.Equal(string.Empty, appLogs.BusyMessage);
        Assert.True(appLogs.IsBusyBarMoving);
    }

    /// <summary>Android Back stops the share, and the viewer below the overlay stays open.</summary>
    [Fact]
    public void Back_does_the_same_as_cancel()
    {
        var appLogs = Open();
        appLogs.IsViewerOpen = true;
        appLogs.IsBusy = true;
        var token = appLogs.AllowCancel();

        Assert.True(MobileBackNavigation.Close(appLogs));

        Assert.True(token.IsCancellationRequested);
        Assert.Equal("Cancelling…", appLogs.BusyMessage);
        Assert.True(appLogs.IsViewerOpen);
    }

    // ---- Helpers ----

    /// <summary>The exporter checks the token after it opens a read, so one more read can start. An
    /// export that does not stop starts four.</summary>
    private void AssertTheReadStopped() => Assert.InRange(_readsAfterCancel, 0, 1);

    private static void AssertIdle(LoggedSessionsMobileViewModel appLogs)
    {
        Assert.False(appLogs.IsBusy);
        Assert.False(appLogs.IsBusyBarMoving);
        Assert.False(appLogs.CanCancelBusy);
        Assert.Equal(string.Empty, appLogs.BusyMessage);
    }

    /// <summary>
    /// Pushes Cancel when the exporter reads the database and <paramref name="when"/> is true, and
    /// counts the reads that the exporter starts after that.
    /// </summary>
    private IDisposable CancelWhen(LoggedSessionsMobileViewModel appLogs, Func<bool> when)
    {
        appLogs.NewExporter = () => NewExporter(new ActOnContext(_contexts, () =>
        {
            if (!appLogs.CanCancelBusy) { _readsAfterCancel++; }
            else if (when()) { appLogs.CancelBusyCommand.Execute(null); }
        }));
        return new Undo(() => appLogs.NewExporter = () => NewExporter(_contexts));
    }

    private static OptimizedLoggingSessionExporter NewExporter(IDbContextFactory<LoggingContext> contexts) =>
        new(contexts) { LocalZone = TimeZoneInfo.Utc };

    private LoggedSessionsMobileViewModel Open()
    {
        var appLogs = new LoggedSessionsMobileViewModel(() => [], action => { action(); return Task.CompletedTask; })
        {
            Sharer = _sharer,
            NewExporter = () => NewExporter(_contexts),
        };
        Assert.True(SpinWait.SpinUntil(() => appLogs.Loaded && !appLogs.IsBusy, TimeSpan.FromSeconds(10)));
        return appLogs;
    }

    /// <summary>Avalonia does not let user code implement <see cref="IStorageFile"/>, and its own
    /// path-based item is internal.</summary>
    private static IStorageFile PickedFile(string path) => (IStorageFile)StorageItem("BclStorageFile", new FileInfo(path));

    private static IStorageFolder PickedFolder(string path) => (IStorageFolder)StorageItem("BclStorageFolder", new DirectoryInfo(path));

    private static object StorageItem(string type, FileSystemInfo info) => Activator.CreateInstance(
        typeof(IStorageFile).Assembly.GetType("Avalonia.Platform.Storage.FileIO." + type, throwOnError: true)!,
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [info], null)!;

    private LoggingSession Seed(int id, string name)
    {
        using var context = _contexts.CreateDbContext();
        var start = new DateTime(2026, 12, 11, 9, 0, 0, DateTimeKind.Utc);
        var session = new LoggingSession { ID = id, Name = name, SessionStart = start };
        context.Sessions.Add(session);
        for (var i = 0; i < 20; i++)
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
                Value = i,
            });
        }

        context.SaveChanges();
        return new LoggingSession { ID = id, Name = name };
    }

    /// <summary>Starts <paramref name="action"/> with <see cref="InlineContext"/>, which its
    /// <see cref="Progress{T}"/> then keeps. <paramref name="beforePost"/> runs before each callback,
    /// one at a time.</summary>
    private static T Inline<T>(Func<T> action, Action? beforePost = null)
    {
        var outer = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new InlineContext(beforePost));
        try { return action(); }
        finally { SynchronizationContext.SetSynchronizationContext(outer); }
    }

    /// <summary>Runs each posted callback at once, on the thread that posts it.</summary>
    private sealed class InlineContext(Action? beforePost) : SynchronizationContext
    {
        private readonly Lock _gate = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_gate) { beforePost?.Invoke(); }
            d(state);
        }
    }

    private sealed class ActOnContext(IDbContextFactory<LoggingContext> inner, Action action) : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext()
        {
            action();
            return inner.CreateDbContext();
        }
    }

    private sealed class Undo(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private sealed class FakeSharer(string directory) : IFileSharer
    {
        public string ShareDirectory { get; } = directory;

        public List<string> Shares { get; } = [];

        public Action? OnShare { get; set; }

        public Task ShareAsync(string path, string mimeType, Rect? anchor)
        {
            OnShare?.Invoke();
            Shares.Add(path);
            return Task.CompletedTask;
        }
    }
}
