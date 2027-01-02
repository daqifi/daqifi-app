using System.Text;
using Daqifi.Avalonia.Tests.Device;
using DesktopApp = Daqifi.Desktop.App;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device.WiFiDevice;
using Sentry;
using Sentry.Extensibility;
using Sentry.Protocol.Envelopes;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Release health: a session that the app does not end is sent on the next start with the status
/// <c>abnormal</c>. Sentry 7.1.0 does not end the session when it is disposed or when the process
/// exits, so the app must end it: <c>exited</c> on a normal close (<see cref="DesktopApp.OnExit"/>, which
/// the updater hand-off also runs), and <c>crashed</c> on an exception that terminates the process
/// (<see cref="DesktopApp.OnUnhandledException"/>).
/// </summary>
/// <remarks>
/// <para>
/// These tests use a real hub with the options that the app ships
/// (<see cref="AppLogger.ConfigureSentryOptions"/>), and read the result where Sentry keeps it:
/// the <c>.session</c> file in the cache folder, which the next start sends as <c>abnormal</c>, and
/// the session envelopes. The cache folder is a temporary one, and <see cref="RecordingWorker"/>
/// keeps the envelopes in memory, so nothing is sent. The hub is global, hence the non-parallel
/// collection.
/// </para>
/// <para>
/// The tests go through the app's own handlers, which call <see cref="AppLogger.Instance"/>. In a
/// test run that logger starts no Sentry of its own, so its shutdown ends the session of the hub
/// that the test started and disposes nothing. The test disposes its hub itself.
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

    private IDisposable StartSentry() => SentrySdk.Init(Configure);

    private void Configure(SentryOptions options)
    {
        AppLogger.ConfigureSentryOptions(options, "https://0123456789abcdef0123456789abcdef@o0.ingest.us.sentry.invalid/1", "9.9.9-test");
        options.CacheDirectoryPath = _cache;
        options.BackgroundWorker = _worker;
        options.DisableAppDomainUnhandledExceptionCapture();
        options.DisableUnobservedTaskExceptionCapture();
        options.DisableAppDomainProcessExitFlush();
    }

    /// <summary>The open session that the next start sends as <c>abnormal</c>.</summary>
    private string[] OpenSessionFiles() =>
        Directory.Exists(_cache) ? Directory.GetFiles(_cache, ".session", SearchOption.AllDirectories) : [];

    /// <summary>The session updates that ended a session with <paramref name="status"/>.</summary>
    private string[] SessionsEndedAs(string status) =>
        _worker.Envelopes.Where(e => e.Contains("\"type\":\"session\"", StringComparison.Ordinal)
                                     && e.Contains($"\"status\":\"{status}\"", StringComparison.Ordinal)).ToArray();

    /// <summary>
    /// The positive control, and the code before this fix: <see cref="AppLogger.Shutdown()"/> only
    /// flushed and disposed. The session stays open on disk, so the harness can see the defect.
    /// </summary>
    [Fact]
    public async Task A_hub_disposed_without_ending_the_session_leaves_it_open()
    {
        using (StartSentry())
        {
            Assert.True(SentrySdk.IsSessionActive);
            Assert.Single(OpenSessionFiles());

            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(2));
        }

        Assert.Single(OpenSessionFiles());
        Assert.Empty(SessionsEndedAs("exited"));
    }

    [Fact]
    public void A_normal_close_sends_the_session_as_exited_and_leaves_nothing_for_the_next_start()
    {
        using (StartSentry())
        {
            Assert.Single(OpenSessionFiles());

            DesktopApp.OnExit();
        }

        Assert.Empty(OpenSessionFiles());
        var ended = Assert.Single(SessionsEndedAs("exited"));
        Assert.Contains("\"release\":\"9.9.9-test\"", ended, StringComparison.Ordinal);
    }

    /// <summary>
    /// The app's handler runs before Sentry's, and its shutdown disposes the hub, so Sentry cannot
    /// mark the crash itself. A crash must never look like a normal close.
    /// </summary>
    [Fact]
    public void A_terminating_exception_sends_the_session_as_crashed()
    {
        using (StartSentry())
        {
            DesktopApp.OnUnhandledException(this, new UnhandledExceptionEventArgs(new InvalidOperationException("boom"), isTerminating: true));
        }

        Assert.Empty(OpenSessionFiles());
        Assert.Single(SessionsEndedAs("crashed"));
        Assert.Empty(SessionsEndedAs("exited"));
        Assert.Contains(_worker.Envelopes, e => e.Contains("\"handled\":false", StringComparison.Ordinal)); // or it is in no list of crashes
    }

    /// <summary>The mark "unhandled" is written into the exception, which can refuse it. The report must go all the same.</summary>
    [Fact]
    public void An_exception_that_takes_no_mark_is_reported_and_ends_the_session()
    {
        using (StartSentry())
        {
            DesktopApp.OnUnhandledException(this, new UnhandledExceptionEventArgs(new ReadOnlyException(), isTerminating: true));
        }

        Assert.Contains(_worker.Envelopes, e => e.Contains("takes no mark", StringComparison.Ordinal));
        Assert.Single(SessionsEndedAs("crashed"));
        Assert.Empty(OpenSessionFiles());
    }

    private sealed class ReadOnlyException() : Exception("takes no mark")
    {
        public override System.Collections.IDictionary Data { get; } =
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, object>(new Dictionary<string, object>());
    }

    /// <summary>
    /// The messages that the app itself writes while a board comes and goes. Core's network search puts the friendly
    /// name into <c>Name</c> too, and a name can have one character.
    /// </summary>
    [Fact]
    public void The_name_of_a_board_that_comes_and_goes_is_in_no_report()
    {
        var board = new DaqifiStreamingDevice(new DeviceInfo
        {
            Name = "Ω", FriendlyName = "Ω", SerialNumber = "7E2815916200E8A1", IpAddress = System.Net.IPAddress.Parse("192.0.2.31"), Port = 9760,
            Type = Daqifi.Core.Device.DeviceType.Nyquist1, ConnectionType = Daqifi.Core.Device.Discovery.ConnectionType.Wifi,
        });
        using (StartSentry())
        {
            DesktopApp.InitializeMobile();
            ConnectionManager.Instance.RegisterConnectedDevice(board);
            ConnectionManager.Instance.UnregisterConnectedDevice(board);
            ConnectionManager.Instance.Disconnect(board);
            DesktopApp.OnUnhandledException(this, new UnhandledExceptionEventArgs(new InvalidOperationException("boom"), isTerminating: false));
        }

        var report = Assert.Single(_worker.Envelopes, e => e.Contains("boom", StringComparison.Ordinal));
        Assert.Contains("Device connected: \\u003Cdevice\\u003E", report, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Device unregistered: \\u003Cdevice\\u003E", report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Ω", report, StringComparison.Ordinal);
        Assert.DoesNotContain("u03a9", report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("7E2815916200E8A1", report, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A program without a folder for waiting reports still reports: that start mostly fails a moment later.</summary>
    [Fact]
    public void An_unusable_folder_costs_no_report()
    {
        File.WriteAllText(_cache, "a file where the folder must be");
        try
        {
            var told = new List<Exception>();
            using (AppLogger.InitializeSentry(options =>
            {
                Configure(options);
                // The real worker and its folder, which the recording worker replaces. Only the last step is not real.
                options.BackgroundWorker = null;
                options.Transport = _worker;
            }, told.Add))
            {
                DesktopApp.OnUnhandledException(this, new UnhandledExceptionEventArgs(new InvalidOperationException("boom"), isTerminating: true));
            }

            Assert.Single(told);
            Assert.Contains(_worker.Envelopes, e => e.Contains("boom", StringComparison.Ordinal));
        }
        finally { File.Delete(_cache); }
    }

    /// <summary>An exception that does not terminate the process is reported, and the session continues.</summary>
    [Fact]
    public void A_non_terminating_exception_leaves_the_session_open()
    {
        using (StartSentry())
        {
            DesktopApp.OnUnhandledException(this, new UnhandledExceptionEventArgs(new InvalidOperationException("boom"), isTerminating: false));

            Assert.True(SentrySdk.IsSessionActive);
            Assert.Single(OpenSessionFiles());
        }

        Assert.Empty(SessionsEndedAs("crashed"));
        Assert.Empty(SessionsEndedAs("exited"));
    }

    /// <summary>A start with no DSN never starts Sentry; the end of the session must then do nothing.</summary>
    [Fact]
    public void Ending_the_session_with_Sentry_off_does_nothing()
    {
        AppLogger.EndSentrySession(SessionEndStatus.Exited, TimeSpan.FromMilliseconds(50));

        Assert.False(SentrySdk.IsEnabled);
        Assert.Empty(_worker.Envelopes);
    }

    private sealed class RecordingWorker : IBackgroundWorker, ITransport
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

        public Task SendEnvelopeAsync(Envelope envelope, CancellationToken cancellationToken = default)
        {
            EnqueueEnvelope(envelope);
            return Task.CompletedTask;
        }
    }
}
