using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// Pins when the export's progress count comes from the session's persisted
/// <see cref="LoggingSession.SampleCount"/> and when it falls back to counting the rows.
///
/// <para>
/// Counting the rows scans the session's whole index range, which is the cost the persisted count
/// removes for a finished session. The persisted count is only trusted when it is certain: every
/// other state counts. Each test seeds two rows and a persisted count that DIFFERS from two, so the
/// answer shows which of the two sources was used.
/// </para>
/// </summary>
public sealed class ExportSampleCountTests : IDisposable
{
    private const int SessionId = 1;
    private const int RowsInDatabase = 2;

    private readonly string _root;
    private readonly IDbContextFactory<LoggingContext> _contexts;

    public ExportSampleCountTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "daqifi-export-count-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _contexts = TestDatabase.Contexts(Path.Combine(_root, "DAQiFiDatabase.db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort — a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    /// <summary>A finished session: the persisted count is used and the rows are not counted.</summary>
    [Fact]
    public async Task A_finished_session_reports_its_persisted_count()
    {
        Seed(sampleCount: 5, SessionStatus.Complete);

        Assert.Equal(5, await CountAsync());
    }

    /// <summary>
    /// No persisted count: a recording that is still running, or one whose count has not been
    /// written yet. Also zero, which cannot be right for a session that has rows to export, and an
    /// import that is still writing or that stopped part way.
    /// </summary>
    [Theory]
    [InlineData(null, SessionStatus.Complete)]
    [InlineData(0L, SessionStatus.Complete)]
    [InlineData(5L, SessionStatus.Importing)]
    [InlineData(5L, SessionStatus.ImportFailed)]
    public async Task Any_less_certain_session_counts_its_rows(long? sampleCount, SessionStatus status)
    {
        Seed(sampleCount, status);

        Assert.Equal(RowsInDatabase, await CountAsync());
    }

    /// <summary>The token still stops the count before it reads anything.</summary>
    [Fact]
    public async Task A_cancelled_count_throws()
    {
        Seed(sampleCount: 5, SessionStatus.Complete);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await new LoggingSessionSampleSource(new LoggingSession { ID = SessionId }, _contexts)
                .GetSampleCountAsync(cts.Token));
    }

    /// <summary>The detached row the export dialog hands over carries only the ID, so the count
    /// must come from the database, not from the object.</summary>
    private async Task<long?> CountAsync() =>
        await new LoggingSessionSampleSource(new LoggingSession { ID = SessionId }, _contexts).GetSampleCountAsync();

    private void Seed(long? sampleCount, SessionStatus status)
    {
        using var context = _contexts.CreateDbContext();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        context.Sessions.Add(new LoggingSession
        {
            ID = SessionId, Name = "Count", SessionStart = start, SampleCount = sampleCount, Status = status,
        });
        for (var i = 0; i < RowsInDatabase; i++)
        {
            context.Samples.Add(new DataSample
            {
                LoggingSessionID = SessionId,
                DeviceName = "Nyquist",
                DeviceSerialNo = "SERIAL-1",
                ChannelName = "AI0",
                Color = "#FFD32F2F",
                Type = ChannelType.Analog,
                TimestampTicks = start.AddSeconds(i).Ticks,
                Value = i,
            });
        }

        context.SaveChanges();
    }
}
