using System.Text;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Common.Loggers;
using Sentry;
using Sentry.Extensibility;
using Sentry.Protocol.Envelopes;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Release health: a session that the app does not end is sent on the next start with the status
/// <c>abnormal</c>. Sentry 7.1.0 does not end the session when it is disposed or when the process
/// exits, so <see cref="AppLogger.Shutdown"/> must end it, through
/// <see cref="AppLogger.EndSentrySession"/>.
/// </summary>
/// <remarks>
/// <para>
/// These tests use a real hub with the options that the app ships
/// (<see cref="AppLogger.ConfigureSentryOptions"/>), and read the result where Sentry keeps it:
/// the <c>.session</c> file in the cache folder, which the next start sends as <c>abnormal</c>, and
/// the session envelope. The cache folder is a temporary one, and <see cref="RecordingWorker"/>
/// keeps the envelopes in memory, so nothing is sent. The hub is global, hence the non-parallel
/// collection.
/// </para>
/// <para>
/// <see cref="AppLogger.Instance"/> itself cannot be made here: its constructor reads the app's
/// configuration and starts NLog and Sentry for the real app. So the tests call the method that
/// <see cref="AppLogger.Shutdown"/> calls, and dispose the hub as <see cref="AppLogger.Shutdown"/> does.
/// </para>
/// </remarks>
[Collection(SentryHubCollection.Name)]
public sealed class SentrySessionEndTests : IDisposable
{
    private readonly string _cache = Path.Combine(Path.GetTempPath(), $"daqifi-sentry-session-{Guid.NewGuid():N}");
    private readonly RecordingWorker _worker = new();

    public void Dispose()
    {
        try { Directory.Delete(_cache, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private IDisposable StartSentry() => SentrySdk.Init(options =>
    {
        AppLogger.ConfigureSentryOptions(options, "https://0123456789abcdef0123456789abcdef@o0.ingest.us.sentry.invalid/1", "9.9.9-test");
        options.CacheDirectoryPath = _cache;
        options.BackgroundWorker = _worker;
        options.DisableAppDomainUnhandledExceptionCapture();
        options.DisableUnobservedTaskExceptionCapture();
        options.DisableAppDomainProcessExitFlush();
    });

    /// <summary>The open session that the next start sends as <c>abnormal</c>.</summary>
    private string[] OpenSessionFiles() =>
        Directory.Exists(_cache) ? Directory.GetFiles(_cache, ".session", SearchOption.AllDirectories) : [];

    /// <summary>
    /// The positive control, and the code before this fix: <see cref="AppLogger.Shutdown"/> only
    /// flushed and disposed. The session stays open on disk, so the harness can see the defect.
    /// </summary>
    [Fact]
    public async Task A_hub_disposed_without_ending_the_session_leaves_it_open()
    {
        var sentry = StartSentry();
        Assert.True(SentrySdk.IsSessionActive);
        Assert.Single(OpenSessionFiles());

        await SentrySdk.FlushAsync(TimeSpan.FromSeconds(2));
        sentry.Dispose();

        Assert.Single(OpenSessionFiles());
        Assert.DoesNotContain(_worker.Envelopes, e => e.Contains("\"status\":\"exited\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Ending_the_session_sends_it_as_exited_and_leaves_nothing_for_the_next_start()
    {
        var sentry = StartSentry();
        Assert.Single(OpenSessionFiles());

        AppLogger.EndSentrySession(TimeSpan.FromSeconds(2));
        sentry.Dispose();

        Assert.Empty(OpenSessionFiles());
        var ended = Assert.Single(_worker.Envelopes, e => e.Contains("\"type\":\"session\"", StringComparison.Ordinal)
                                                          && e.Contains("\"status\":\"exited\"", StringComparison.Ordinal));
        Assert.Contains("\"release\":\"9.9.9-test\"", ended, StringComparison.Ordinal);
    }

    /// <summary>A start with no DSN never starts Sentry; the end of the session must then do nothing.</summary>
    [Fact]
    public void Ending_the_session_with_Sentry_off_does_nothing()
    {
        AppLogger.EndSentrySession(TimeSpan.FromMilliseconds(50));

        Assert.False(SentrySdk.IsEnabled);
        Assert.Empty(_worker.Envelopes);
    }

    private sealed class RecordingWorker : IBackgroundWorker
    {
        private readonly List<string> _envelopes = [];

        public IReadOnlyList<string> Envelopes
        {
            get { lock (_envelopes) { return [.. _envelopes]; } }
        }

        public int QueuedItems => 0;

        public bool EnqueueEnvelope(Envelope envelope)
        {
            using var buffer = new MemoryStream();
            envelope.Serialize(buffer, null);
            lock (_envelopes) { _envelopes.Add(Encoding.UTF8.GetString(buffer.ToArray())); }
            return true;
        }

        public Task FlushAsync(TimeSpan timeout) => Task.CompletedTask;
    }
}
