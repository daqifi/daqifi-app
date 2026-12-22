using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Sentry;
using Sentry.Extensibility;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The shell sends a power-on before each start and goes on when it fails. The log must say that it
/// failed.
/// </summary>
/// <remarks>
/// <c>AppLogger</c> has no log file under the test runner, so the Sentry breadcrumb that every
/// Warning writes is read, as in <c>RemoveAllChannelsWhileStreamingTests</c>.
/// </remarks>
[Collection(SentryHubCollection.Name)]
public sealed class MobileShellPowerOnWarningTests : IDisposable
{
    private readonly List<string> _breadcrumbs = [];
    private readonly IDisposable _sentry;
    private readonly CapturingTransport _transport = new();
    private readonly TestCoreDevice _core;
    private readonly ShellTestDevice _device = new("Power-on test device") { Connection = ConnectionType.Usb };   // an SD log needs USB
    private readonly MobileShellViewModel _shell = new()
    {
        StreamingFrequencyMemory = TestSettings.Private(),
        ChannelSets = new(),
        PostToUiThread = action => action(),
        RunDeviceStart = _ => Task.FromResult<Exception?>(null),
    };

    public MobileShellPowerOnWarningTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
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
        });

        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 2, AnalogInRes = 65535 });
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);
        _device.MarshalChannelNotification = notify => notify();
        _device.AdoptInto(_shell);
    }

    public void Dispose()
    {
        _device.SendFailure = null;
        _shell.Dispose();
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
        _sentry.Dispose();
    }

    [Theory]
    [InlineData(DeviceMode.StreamToApp, "Mobile: the power-on before the stream start failed")]
    [InlineData(DeviceMode.LogToDevice, "Mobile: the power-on before the log start failed")]
    public void A_failed_power_on_is_in_the_log(DeviceMode mode, string warning)
    {
        if (mode != DeviceMode.StreamToApp) { _device.SwitchMode(mode); }
        _device.SendFailure = new InvalidOperationException("link gone");

        _shell.StreamToggleCommand.Execute(null);

        lock (_breadcrumbs)
        {
            Assert.Contains(_breadcrumbs, message => message.StartsWith(warning, StringComparison.Ordinal));
        }
        Assert.DoesNotContain("link gone", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>Accepts envelopes and sends none, so the SDK never builds an HTTP transport.</summary>
    private sealed class DiscardingWorker : IBackgroundWorker
    {
        public int QueuedItems => 0;

        public bool EnqueueEnvelope(Sentry.Protocol.Envelopes.Envelope envelope) => true;

        public Task FlushAsync(TimeSpan timeout) => Task.CompletedTask;
    }
}
