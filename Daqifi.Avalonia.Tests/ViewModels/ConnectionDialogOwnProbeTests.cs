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
/// <remarks>
/// The order of events drives the tests, not the clock: the probe closes the port only after it
/// refused an open. The device's real <c>Connect</c> runs, over a scripted board.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ConnectionDialogOwnProbeTests
{
    private const string PortName = "COM-TEST-1331";

    [Theory]
    [InlineData(SerialPortConnectFailure.InUse)]
    [InlineData(SerialPortConnectFailure.AccessDenied)] // Linux
    public async Task Connect_waits_for_the_probe_of_its_own_scan_and_shows_no_error(SerialPortConnectFailure reason)
    {
        var port = new Port(reason);
        var (viewModel, closed) = await ScanningDialog(port);
        var device = port.Device(TimeSpan.FromSeconds(30));
        try
        {
            await viewModel.ConnectSerialCommand.ExecuteAsync(new[] { device });

            Assert.Null(viewModel.SerialConnectError);
            Assert.True(device.IsConnected, device.LastConnectError?.ToString());
            Assert.Equal(1, port.RefusedOpens);
            Assert.True(closed.Task.IsCompleted, "A connect that succeeds closes the dialog.");
        }
        finally
        {
            device.Disconnect();
            viewModel.Close();
        }
    }

    /// <summary>
    /// A port that another program holds still gets the message, with the same reason. Until then
    /// the dialog says that it connects.
    /// </summary>
    [Fact]
    public async Task A_port_that_stays_in_use_still_shows_the_error()
    {
        var port = new Port(SerialPortConnectFailure.InUse) { NeverCloses = true };
        var (viewModel, closed) = await ScanningDialog(port);
        var device = port.Device(TimeSpan.FromMilliseconds(250));
        var textAtEachOpen = new List<string?>();
        port.OpenRefused = () => textAtEachOpen.Add(viewModel.ConnectingText);
        try
        {
            await viewModel.ConnectSerialCommand.ExecuteAsync(new[] { device });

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

    /// <summary>Only a held port can become free: any other failure shows at once.</summary>
    [Theory]
    [InlineData(SerialPortConnectFailure.NotFound)]
    [InlineData(SerialPortConnectFailure.Unknown)]
    public void Another_open_failure_is_not_tried_again(SerialPortConnectFailure reason)
    {
        var port = new Port(reason) { NeverCloses = true };

        Assert.False(port.Device(TimeSpan.FromSeconds(30)).Connect());

        Assert.Equal(1, port.RefusedOpens);
    }

    /// <summary>
    /// Longer than Core's slowest known probe teardown (1.8 s), and short enough that the message for
    /// a port that is really held shows in about 3 s (#1331).
    /// </summary>
    [Fact]
    public void The_app_tries_for_two_and_a_half_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(2.5), new SerialStreamingDevice(PortName).PortInUseRetryLimit);
    }

    #region Harness
    /// <summary>A dialog whose USB scan has a probe in progress on <paramref name="port"/>.</summary>
    private static async Task<(ConnectionDialogViewModel ViewModel, TaskCompletionSource Closed)> ScanningDialog(Port port)
    {
        var viewModel = new ConnectionDialogViewModel(null!, null);
        SetPrivateField(viewModel, "_marshalToUiThread", (Action<Action>)(action => action()));
        SetPrivateField(viewModel, "_createSerialFinder", (Func<SerialDeviceFinder>)(() => new AbandoningFinder(port)));
        SetPrivateField(
            viewModel,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(async device => new ConnectionAttemptResult(
                device,
                await Task.Run(device.Connect) ? DAQiFiConnectionStatus.Connected : DAQiFiConnectionStatus.Error)));

        var closed = new TaskCompletionSource();
        viewModel.CloseRequested += (_, _) => closed.TrySetResult();

        var start = typeof(ConnectionDialogViewModel).GetMethod(
            "StartSerialDiscovery", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(start);
        start.Invoke(viewModel, null);
        await port.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return (viewModel, closed);
    }

    private static void SetPrivateField(ConnectionDialogViewModel viewModel, string fieldName, object? value)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(
            fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }

    /// <summary>A port that a probe has open until it has refused one open.</summary>
    private sealed class Port(SerialPortConnectFailure reason)
    {
        public bool NeverCloses { get; init; }

        public int RefusedOpens { get; private set; }

        public Action? OpenRefused { get; set; }

        public TaskCompletionSource ProbeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SerialStreamingDevice Device(TimeSpan retryLimit) => new(PortName)
        {
            FindOtherPortHolders = _ => [],
            CreateTransport = _ => new PortTransport(this),
            PortInUseRetryLimit = retryLimit,
        };

        public void Open()
        {
            if (RefusedOpens > 0 && !NeverCloses) { return; }

            RefusedOpens++;
            OpenRefused?.Invoke();
            throw new SerialPortConnectException(
                PortName, reason, $"Serial port '{PortName}' could not be opened.", new UnauthorizedAccessException());
        }
    }

    /// <summary>
    /// Ends its pass at once on a cancel, as Core's finder does, and leaves the port open: the
    /// <see cref="Port"/> closes later.
    /// </summary>
    private sealed class AbandoningFinder(Port port) : SerialDeviceFinder
    {
        protected override async Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken passToken)
        {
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
