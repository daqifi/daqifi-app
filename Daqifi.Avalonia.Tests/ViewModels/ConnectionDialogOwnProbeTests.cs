using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins issue #1331: on Windows, CONNECT failed at once with "in use by another application" when
/// it met a probe of the app's own USB scan. Core's stop abandons the probe that is in progress, so
/// the port can still be open when the connect opens it.
/// </summary>
/// <remarks>The device's real <c>Connect</c> runs, over a scripted board.</remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ConnectionDialogOwnProbeTests
{
    private const string PortName = "COM-TEST-1331";

    /// <summary>
    /// The probe closes the port after it refused one open, or after 1.2 s: a board that did not
    /// answer yet keeps Core's probe for that long, and the first limit of 1 s was too short for it.
    /// </summary>
    [Theory]
    [InlineData(SerialPortConnectFailure.InUse, 0)]
    [InlineData(SerialPortConnectFailure.InUse, 1200)]
    [InlineData(SerialPortConnectFailure.AccessDenied, 0)] // Linux
    public async Task Connect_waits_for_the_probe_of_its_own_scan_and_shows_no_error(
        SerialPortConnectFailure reason, int probeKeepsPortMs)
    {
        var port = new Port(reason) { ClosesAfter = TimeSpan.FromMilliseconds(probeKeepsPortMs) };
        var (viewModel, closed) = await ScanningDialog(port);
        var device = port.Device();
        try
        {
            await viewModel.ConnectSerialCommand.ExecuteAsync(new[] { device });

            Assert.Null(viewModel.SerialConnectError);
            Assert.True(device.IsConnected, device.LastConnectError?.ToString());
            Assert.True(port.RefusedOpens > 0);
            Assert.True(closed.Task.IsCompleted, "A connect that succeeds closes the dialog.");
        }
        finally
        {
            device.Disconnect();
            viewModel.Close();
        }
    }

    /// <summary>
    /// A port that the scan did not report can be held by another program. The dialog says after about
    /// 1 s that the port is in use, says "Connecting" again when the port opens, and shows no text
    /// after the attempt. An access denial is not "in use": it can be a missing permission on Linux.
    /// </summary>
    [Theory]
    [InlineData(SerialPortConnectFailure.InUse, true)]
    [InlineData(SerialPortConnectFailure.InUse, false)]
    [InlineData(SerialPortConnectFailure.AccessDenied, false)]
    public async Task A_long_wait_says_that_the_port_is_in_use(SerialPortConnectFailure reason, bool opensAfterTheText)
    {
        const string connecting = $"Connecting to {PortName}…";
        const string inUse = $"{PortName} is in use. Retrying…";
        var port = new Port(reason) { ClosesAfter = Timeout.InfiniteTimeSpan };
        var (viewModel, _) = await ScanningDialog(port);
        var device = port.Device();
        var texts = new List<string?>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ConnectionDialogViewModel.ConnectingText)) { return; }

            texts.Add(viewModel.ConnectingText);
            if (opensAfterTheText && viewModel.ConnectingText == inUse) { port.ClosesAfter = TimeSpan.Zero; }
        };
        try
        {
            await viewModel.ConnectSerialCommand.ExecuteAsync(new[] { device });

            string?[] expected = opensAfterTheText ? [connecting, inUse, connecting, null]
                : reason == SerialPortConnectFailure.InUse ? [connecting, inUse, null]
                : [connecting, null];
            Assert.Equal(expected, texts);
            Assert.Null(device.PortStillInUseChanged);
        }
        finally
        {
            device.Disconnect();
            viewModel.Close();
        }
    }

    /// <summary>
    /// A port that the scan found open in another program gets the message after the short limit, also
    /// while the scan runs. Until then the dialog says that it connects.
    /// </summary>
    [Fact]
    public async Task A_port_that_another_program_holds_shows_the_error_after_the_short_limit()
    {
        var port = new Port(SerialPortConnectFailure.InUse) { ClosesAfter = Timeout.InfiniteTimeSpan };
        var (viewModel, closed) = await ScanningDialog(port, reportedBusy: true);
        var device = port.Device();
        var textAtEachOpen = new List<string?>();
        port.OpenRefused = () => textAtEachOpen.Add(viewModel.ConnectingText);
        try
        {
            await viewModel.ConnectSerialCommand.ExecuteAsync(new[] { device });

            Assert.Equal(SerialStreamingDevice.DefaultPortInUseRetryLimit, device.PortInUseRetryLimit);
            Assert.Equal(
                $"Could not connect to '{PortName}'. The device may be in use by another application or not responding.",
                viewModel.SerialConnectError);
            var error = Assert.IsType<SerialPortConnectException>(device.LastConnectError);
            Assert.Equal(SerialPortConnectFailure.InUse, error.Reason);
            Assert.False(closed.Task.IsCompleted);
            Assert.NotEmpty(textAtEachOpen);
            Assert.All(textAtEachOpen, text => Assert.Equal($"Connecting to {PortName}…", text));
            Assert.Null(viewModel.ConnectingText);
        }
        finally
        {
            viewModel.Close();
        }
    }

    /// <summary>
    /// With no scan, no probe of this app can have the port. The device keeps the long limit of an
    /// earlier connect until the dialog sets it again.
    /// </summary>
    [Fact]
    public async Task A_connect_with_no_scan_uses_the_short_limit()
    {
        var port = new Port(SerialPortConnectFailure.NotFound) { ClosesAfter = Timeout.InfiniteTimeSpan };
        var viewModel = Dialog(port, reportedBusy: false);
        var device = port.Device();
        device.PortInUseRetryLimit = SerialStreamingDevice.OwnScanPortInUseRetryLimit;
        try
        {
            await viewModel.ConnectSerialCommand.ExecuteAsync(new[] { device });

            Assert.Equal(SerialStreamingDevice.DefaultPortInUseRetryLimit, device.PortInUseRetryLimit);
        }
        finally
        {
            viewModel.Close();
        }
    }

    /// <summary>Manual USB meets the same probe.</summary>
    [Fact]
    public async Task A_manual_connect_during_a_scan_uses_the_long_limit()
    {
        var port = new Port(SerialPortConnectFailure.InUse);
        var (viewModel, _) = await ScanningDialog(port);
        SerialStreamingDevice? connected = null;
        SetPrivateField(viewModel, "_isPortAvailable", (Func<string, bool>)(_ => true));
        SetPrivateField(
            viewModel,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(device =>
            {
                connected = (SerialStreamingDevice)device;
                return Task.FromResult(new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Error));
            }));
        viewModel.ManualPortName = PortName;
        try
        {
            await viewModel.ConnectManualSerialCommand.ExecuteAsync(null);

            Assert.Equal(SerialStreamingDevice.OwnScanPortInUseRetryLimit, connected?.PortInUseRetryLimit);
        }
        finally
        {
            viewModel.Close();
        }
    }

    /// <summary>Only a held port can become free: any other failure shows at once.</summary>
    [Theory]
    [InlineData(SerialPortConnectFailure.NotFound)]
    [InlineData(SerialPortConnectFailure.Unknown)]
    public void Another_open_failure_is_not_tried_again(SerialPortConnectFailure reason)
    {
        var port = new Port(reason) { ClosesAfter = Timeout.InfiniteTimeSpan };

        Assert.False(port.Device().Connect());

        Assert.Equal(1, port.RefusedOpens);
    }

    #region Harness
    /// <summary>A dialog whose USB scan has a probe in progress on <paramref name="port"/>.</summary>
    private static async Task<(ConnectionDialogViewModel ViewModel, TaskCompletionSource Closed)> ScanningDialog(
        Port port, bool reportedBusy = false)
    {
        var viewModel = Dialog(port, reportedBusy);
        var closed = new TaskCompletionSource();
        viewModel.CloseRequested += (_, _) => closed.TrySetResult();

        var start = typeof(ConnectionDialogViewModel).GetMethod(
            "StartSerialDiscovery", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(start);
        start.Invoke(viewModel, null);
        await port.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return (viewModel, closed);
    }

    private static ConnectionDialogViewModel Dialog(Port port, bool reportedBusy)
    {
        var viewModel = new ConnectionDialogViewModel(null!, null);
        SetPrivateField(viewModel, "_serialScanInterval", TimeSpan.FromMilliseconds(1));
        SetPrivateField(viewModel, "_isAnotherWindowOpen", (Func<bool>)(() => false));
        SetPrivateField(
            viewModel,
            "_busyPortsOf",
            (Func<DiscoveryPassReport, IReadOnlyList<BusySerialPort>>)(_ =>
                reportedBusy ? [new BusySerialPort { PortName = PortName.ToLowerInvariant(), Holders = [] }] : []));
        SetPrivateField(viewModel, "_marshalToUiThread", (Action<Action>)(action => action()));
        SetPrivateField(viewModel, "_createSerialFinder", (Func<SerialDeviceFinder>)(() => new AbandoningFinder(port)));
        SetPrivateField(
            viewModel,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(async device => new ConnectionAttemptResult(
                device,
                await Task.Run(device.Connect) ? DAQiFiConnectionStatus.Connected : DAQiFiConnectionStatus.Error)));
        return viewModel;
    }

    private static void SetPrivateField(ConnectionDialogViewModel viewModel, string fieldName, object? value)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(
            fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }

    /// <summary>A port that a probe or another program has open. It always refuses the first open.</summary>
    private sealed class Port(SerialPortConnectFailure reason)
    {
        private readonly System.Diagnostics.Stopwatch _sinceFirstRefusal = new();

        /// <summary>How long after its first refused open the port is free, or infinite for never.</summary>
        public TimeSpan ClosesAfter { get; set; }

        public int RefusedOpens { get; private set; }

        public Action? OpenRefused { get; set; }

        public TaskCompletionSource ProbeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SerialStreamingDevice Device() => new(PortName)
        {
            FindOtherPortHolders = _ => [],
            CreateTransport = _ => new PortTransport(this),
        };

        public void Open()
        {
            if (RefusedOpens > 0 && ClosesAfter != Timeout.InfiniteTimeSpan && _sinceFirstRefusal.Elapsed >= ClosesAfter)
            {
                return;
            }

            _sinceFirstRefusal.Start();

            RefusedOpens++;
            OpenRefused?.Invoke();
            throw new SerialPortConnectException(
                PortName, reason, $"Serial port '{PortName}' could not be opened.", new UnauthorizedAccessException());
        }
    }

    /// <summary>
    /// Completes one pass. The next one ends at once on a cancel, as in Core's finder, and leaves the
    /// port open: the <see cref="Port"/> closes later.
    /// </summary>
    private sealed class AbandoningFinder(Port port) : SerialDeviceFinder
    {
        private int _passes;

        protected override async Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken passToken)
        {
            if (_passes++ == 0) { return []; }

            port.ProbeStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, passToken);
            return [];
        }
    }

    /// <summary>A scripted board behind <paramref name="port"/>.</summary>
    private sealed class PortTransport(Port port) : IStreamTransport
    {
        private readonly ScriptedReplyTransport _board = ScriptedReplyTransport.Board(new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            DeviceSn = 123,
            DeviceFwRev = "3.4.0",
            AnalogInPortNum = 16,
            AnalogInRes = 4095,
            DigitalPortNum = 16,
        });

        public Stream Stream => _board.Stream;
        public bool IsConnected => _board.IsConnected;
        public string ConnectionInfo => _board.ConnectionInfo;
        public bool IsUsbConnection => true;

        public event EventHandler<TransportStatusEventArgs>? StatusChanged
        {
            add => _board.StatusChanged += value;
            remove => _board.StatusChanged -= value;
        }

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            port.Open();
            return _board.ConnectAsync(retryOptions, cancellationToken);
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default) =>
            _board.DisconnectAsync(cancellationToken);

        public void Dispose() => _board.Dispose();
    }
    #endregion
}
