using Daqifi.Avalonia.Tests.Views;
using Daqifi.Core.Communication.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Sentry;
using Sentry.Extensibility;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// #898: Core throws when every channel is disabled while the device streams, and the app logged
/// that as an Error, which also went to Sentry as an event. It is an expected condition, so it is
/// now refused with a Warning, as a single channel change is.
/// </summary>
/// <remarks>
/// The device logs through <c>AppLogger.Instance</c>, which has no NLog target under the test
/// runner, so the Sentry breadcrumb every Warning writes is what is read (see
/// <c>CurrentRateCapEnforcementTests.TheNoFreshDocumentWarning</c>).
/// </remarks>
[Collection(SentryHubCollection.Name)]
public sealed class RemoveAllChannelsWhileStreamingTests : IDisposable
{
    private readonly List<string> _breadcrumbs = [];
    private readonly List<SentryEvent> _events = [];
    private readonly IDisposable _sentry;
    private readonly CapturingTransport _transport = new();
    private readonly TestCoreDevice _core;
    private readonly ShellTestDevice _device = new("Remove all test device");

    public RemoveAllChannelsWhileStreamingTests()
    {
        _sentry = SentrySdk.Init(options =>
        {
            options.Dsn = "https://0123456789abcdef0123456789abcdef@o0.ingest.us.sentry.invalid/1";
            options.BackgroundWorker = new DiscardingWorker();
            options.AutoSessionTracking = false;
            options.DisableAppDomainUnhandledExceptionCapture();
            options.DisableUnobservedTaskExceptionCapture();
            options.SetBeforeBreadcrumb(breadcrumb =>
            {
                lock (_breadcrumbs) { _breadcrumbs.Add(breadcrumb.Message ?? string.Empty); }
                return null;
            });
            options.SetBeforeSend(sentryEvent =>
            {
                lock (_events) { _events.Add(sentryEvent); }
                return null;
            });
        });

        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 2, AnalogInRes = 65535 });
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);
    }

    public void Dispose()
    {
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
        _sentry.Dispose();
    }

    [Fact]
    public void Is_refused_with_a_warning_and_sends_no_error_event()
    {
        _device.AddChannels(_device.DataChannels);
        _core.StartStreaming();
        Assert.True(_core.IsStreaming, "Arrangement: Core is not streaming.");

        _device.RemoveAllChannels();

        lock (_breadcrumbs)
        {
            Assert.Contains(_breadcrumbs, message => message.Contains("Ignored disabling every channel", StringComparison.Ordinal));
        }
        lock (_events)
        {
            Assert.Empty(_events);
        }
        Assert.All(_device.DataChannels, channel => Assert.True(channel.IsActive));
    }

    /// <summary>Accepts envelopes and sends none, so the SDK never builds an HTTP transport.</summary>
    private sealed class DiscardingWorker : IBackgroundWorker
    {
        public int QueuedItems => 0;

        public bool EnqueueEnvelope(Sentry.Protocol.Envelopes.Envelope envelope) => true;

        public Task FlushAsync(TimeSpan timeout) => Task.CompletedTask;
    }
}
