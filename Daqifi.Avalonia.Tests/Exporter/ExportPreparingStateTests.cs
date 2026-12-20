using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// Pins what the export dialog shows before the first row is written (#1248). It showed "0%" while
/// the export read the session, which looked like a hang on a long recording. It now shows
/// "Preparing…" until the exporter's first report, which the exporter sends when the session is
/// read and the rows are about to be written. Core sends its own first report only after thousands
/// of rows, or at the end for a short session.
/// </summary>
public sealed class ExportPreparingStateTests : IDisposable
{
    private const int SessionId = 1;

    private readonly string _root;
    private readonly IDbContextFactory<LoggingContext> _contexts;

    public ExportPreparingStateTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "daqifi-export-preparing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _contexts = TestDatabase.Contexts(Path.Combine(_root, "DAQiFiDatabase.db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
        context.Sessions.Add(new LoggingSession
        {
            ID = SessionId, Name = "Session", SessionStart = DateTime.UtcNow,
            Status = SessionStatus.Complete, SampleCount = 3,
        });
        for (var i = 0; i < 3; i++)
        {
            context.Samples.Add(new DataSample
            {
                LoggingSessionID = SessionId, DeviceName = "Nyquist", DeviceSerialNo = "SN-1", ChannelName = "AI0",
                Color = "#FF0288D1", Type = ChannelType.Analog, TimestampTicks = DateTime.UtcNow.Ticks + i, Value = i,
            });
        }

        context.SaveChanges();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort — a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    /// <summary>
    /// The exporter reports this session's start of the overall percentage before Core reports
    /// anything. For a session of three rows Core reports only 100, at the end.
    /// </summary>
    [Theory]
    [InlineData(0, 1, 0)]
    [InlineData(1, 2, 50)]
    public void The_exporter_reports_once_before_the_rows_are_written(int sessionIndex, int totalSessions, int expected)
    {
        var reports = new List<int>();
        var progress = new SynchronousProgress(reports);

        Assert.True(new OptimizedLoggingSessionExporter(_contexts).ExportLoggingSession(
            new LoggingSession { ID = SessionId }, Path.Combine(_root, "out.csv"), false, progress,
            CancellationToken.None, sessionIndex, totalSessions));

        // Core's reports go through a Progress<int>, which posts them; the exporter's own is sent
        // on this thread, before the export starts, so it is recorded first.
        Assert.Equal(expected, reports[0]);
    }

    /// <summary>
    /// The dialog says it prepares from the click until the first report, and not after it.
    /// </summary>
    [Fact]
    public async Task The_dialog_prepares_until_the_first_report()
    {
        var viewModel = new ExportDialogViewModel(_contexts, SessionId)
        {
            ExportFilePath = Path.Combine(_root, "readings.csv"),
        };
        var preparing = new List<bool>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ExportDialogViewModel.IsPreparingExport))
            {
                lock (preparing) { preparing.Add(viewModel.IsPreparingExport); }
            }
        };

        Assert.False(viewModel.IsPreparingExport);
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);

        // The reports are posted to the thread pool (the test has no UI thread), so the last one
        // can arrive just after the command ends.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (viewModel.IsPreparingExport && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        lock (preparing)
        {
            Assert.True(preparing.Count >= 2, $"IsPreparingExport changed {preparing.Count} time(s)");
            Assert.True(preparing[0], "the export must start in the preparing state");
            Assert.False(preparing[^1], "the first report must end the preparing state");
        }
    }

    private sealed class SynchronousProgress(List<int> reports) : IProgress<int>
    {
        public void Report(int value)
        {
            lock (reports) { reports.Add(value); }
        }
    }
}
