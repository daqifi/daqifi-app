using Avalonia;
using Avalonia.Platform.Storage;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// An export of a stopped session whose last samples are not in the database yet. It read the rows
/// that were there and said "Export complete" for a part of the session.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class ExportWhileSavingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "daqifi-export-saving-" + Guid.NewGuid().ToString("N"));
    private readonly BlockableContexts _writerContexts;
    private readonly DatabaseLogger _logger;
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public ExportWhileSavingTests()
    {
        Directory.CreateDirectory(_root);
        Daqifi.Desktop.App.InitializeMobile();
        using (var context = Contexts().CreateDbContext())
        {
            context.Database.EnsureCreated();
            context.Sessions.Add(new LoggingSession { ID = 1, Name = "Run", SessionStart = Start });
            context.SaveChanges();
        }

        _writerContexts = new BlockableContexts(Contexts());
        _logger = new DatabaseLogger(_writerContexts);
        // The app's own signals (IsSavingSession, HasUnsavedSamples) read this list.
        LoggingManager.Instance.AddLogger(_logger);
    }

    public void Dispose()
    {
        LoggingManager.Instance.Loggers.Remove(_logger);
        _writerContexts.Blocked = false;
        _logger.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public async Task An_export_during_the_save_does_not_say_complete_for_a_part_of_the_session()
    {
        await SaveAPartOfTheSession();

        var during = await Export("during.csv");

        _writerContexts.Blocked = false;
        await Eventually.True(() => !_logger.HasUnsavedSamples, "the backlog was not saved");
        Assert.Equal((5, "Export complete"), await Export("after.csv")); // control: the session has 5 rows

        Assert.Equal((0, "'during.csv' was not written, because its session is still being saved. Wait for the save to finish, then export it again."), during);
    }

    [Fact]
    public async Task An_export_of_every_session_writes_the_saved_ones_and_names_the_one_that_is_not()
    {
        AddSavedSession(2);
        await SaveAPartOfTheSession();
        var folder = Directory.CreateDirectory(Path.Combine(_root, "all")).FullName;

        var dialog = new ExportDialogViewModel(Contexts(),
            [new LoggingSession { ID = 1, Name = "Run 1" }, new LoggingSession { ID = 2, Name = "Run 2" }]) { ExportFilePath = folder };
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);

        // Session 2 has its stored count, so the samples that wait cannot be its own.
        Assert.Equal("Run 2.csv", Path.GetFileName(Assert.Single(Directory.GetFiles(folder))));
        Assert.False(dialog.ExportSucceeded);
        Assert.StartsWith("Exported 1 of 2 sessions. 'Run 1.csv' was not written, because its session is still being saved.", dialog.ExportResultMessage);
    }

    /// <summary>
    /// The writer is in another window, so this process does not see what it holds (review of PR #1525).
    /// </summary>
    [Fact]
    public async Task An_export_while_another_window_saves_the_session_does_not_say_complete()
    {
        AddSavedSession(2);
        await SaveAPartOfTheSession();
        LoggingManager.Instance.Loggers.Remove(_logger);
        using var otherWindow = TestDatabase.RegisterAsAnotherWindow(DatabasePath);
        Assert.False(LoggingManager.Instance.HasUnsavedSamples);

        var during = await Export("during.csv");
        var saved = await Export("saved.csv", sessionId: 2);

        // The other window ends its save: the last samples, and then the count.
        _writerContexts.Blocked = false;
        await Eventually.True(() => !_logger.HasUnsavedSamples, "the backlog was not saved");
        using (var context = Contexts().CreateDbContext())
        {
            context.Sessions.Where(s => s.ID == 1).ExecuteUpdate(set => set.SetProperty(s => s.SampleCount, 5L));
        }

        Assert.Equal((5, "Export complete"), await Export("after.csv"));
        Assert.Equal((1, "Export complete"), saved);
        Assert.Equal((0, "'during.csv' was not written, because another DAQiFi window can still save samples of its session. Stop the recording there, or close that window, then export it again."), during);
    }

    /// <summary>A window that stopped before it stored the count must not keep the session from an export.</summary>
    [Fact]
    public async Task A_session_with_no_count_can_be_exported_after_the_other_window_closed()
    {
        for (var i = 0; i < 2; i++) { _logger.Log(Sample(i)); }
        await Eventually.True(() => !_logger.HasUnsavedSamples, "the samples were not saved");
        using (TestDatabase.RegisterAsAnotherWindow(DatabasePath))
        {
            Assert.Equal(0, (await Export("open.csv")).Rows);
        }

        Assert.Equal((2, "Export complete"), await Export("closed.csv"));
    }

    [Fact]
    public async Task The_phone_neither_exports_nor_shares_the_session_during_the_save()
    {
        AddSavedSession(2);
        await SaveAPartOfTheSession();
        LoggingSession saving = new() { ID = 1, Name = "Run" }, saved = new() { ID = 2, Name = "Run 2", SampleCount = 1 };
        var sharer = new FakeSharer(Path.Combine(_root, "share"));
        var pickers = 0;
        var phone = new LoggedSessionsMobileViewModel(() => [saving, saved], action => { action(); return Task.CompletedTask; })
        {
            Sharer = sharer,
            NewExporter = () => new OptimizedLoggingSessionExporter(Contexts()),
            SaveFileResolver = _ => { pickers++; return Task.FromResult<IStorageFile?>(null); },
            SaveFolderResolver = () => { pickers++; return Task.FromResult<IStorageFolder?>(null); },
        };
        await Eventually.True(() => phone.Loaded && !phone.IsBusy);

        await phone.ExportSessionCommand.ExecuteAsync(saving);
        Assert.Equal("Wait for this session to finish saving before exporting it.", phone.StatusMessage);
        await phone.ExportAllCommand.ExecuteAsync(null);
        Assert.Equal("Wait for the stopped session to finish saving before exporting all sessions.", phone.StatusMessage);
        await phone.ShareSessionCommand.ExecuteAsync(saving);
        Assert.Equal("Wait for this session to finish saving before sharing it.", phone.StatusMessage);
        Assert.Equal(0, pickers);
        Assert.Empty(sharer.Shares);

        await phone.ExportSessionCommand.ExecuteAsync(saved);
        Assert.Equal(1, pickers);
        await phone.ShareSessionCommand.ExecuteAsync(saved);
        Assert.Single(sharer.Shares);
    }

    /// <summary>Two of the five samples of session 1 are in the database, and the writer cannot save the rest.</summary>
    private async Task SaveAPartOfTheSession()
    {
        for (var i = 0; i < 2; i++) { _logger.Log(Sample(i)); }
        await Eventually.True(() => !_logger.HasUnsavedSamples, "the first samples were not saved");
        _writerContexts.Blocked = true;
        for (var i = 2; i < 5; i++) { _logger.Log(Sample(i)); }
        Assert.True(LoggingManager.Instance.IsSavingSession);
    }

    private void AddSavedSession(int id)
    {
        using var context = Contexts().CreateDbContext();
        context.Sessions.Add(new LoggingSession { ID = id, Name = $"Run {id}", SessionStart = Start, SampleCount = 1 });
        var sample = Sample(0);
        sample.LoggingSessionID = id;
        context.Samples.Add(sample);
        context.SaveChanges();
    }

    private async Task<(int Rows, string? Message)> Export(string name, int sessionId = 1)
    {
        var path = Path.Combine(_root, name);
        var dialog = new ExportDialogViewModel(Contexts(), sessionId) { ExportFilePath = path };
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
        return (File.Exists(path) ? File.ReadAllLines(path).Length - 1 : 0, dialog.ExportResultMessage);
    }

    private string DatabasePath => Path.Combine(_root, "DAQiFiDatabase.db");

    private IDbContextFactory<LoggingContext> Contexts() => TestDatabase.Contexts(DatabasePath);

    private static DataSample Sample(int i) => new()
    {
        LoggingSessionID = 1,
        DeviceName = "Nyquist",
        DeviceSerialNo = "SN-1",
        ChannelName = "AI0",
        Color = "#FFD32F2F",
        Type = ChannelType.Analog,
        TimestampTicks = Start.AddSeconds(i).Ticks,
        Value = i,
    };

    private sealed class FakeSharer(string directory) : IFileSharer
    {
        public string ShareDirectory { get; } = directory;
        public List<string> Shares { get; } = [];

        public Task ShareAsync(string path, string mimeType, Rect? anchor)
        {
            Shares.Add(path);
            return Task.CompletedTask;
        }
    }

    private sealed class BlockableContexts(IDbContextFactory<LoggingContext> contexts) : IDbContextFactory<LoggingContext>
    {
        private volatile bool _blocked;
        internal bool Blocked { get => _blocked; set => _blocked = value; }

        public LoggingContext CreateDbContext() => _blocked
            ? throw new IOException("The process cannot access the file because it is being used by another process.")
            : contexts.CreateDbContext();
    }
}
