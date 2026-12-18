using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Desktop.Device;
using Xunit;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;
using WifiStreamingDevice = Daqifi.Desktop.Device.WiFiDevice.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// An idle WiFi console and the silent reconnect (issue #843). The board closes a TCP console that
/// sends nothing for 300 s. Daqifi.Core 2.1.0 keeps the console open (daqifi-core#1105); the app
/// keeps the policy that hides one reconnect attempt after a drop while the device is quiet.
/// </summary>
/// <remarks>
/// Each row runs the wrapper's real <c>Connect()</c> over a real Core streaming device and a
/// scripted board (<see cref="ScriptedReplyTransport"/>), except the first, which connects over a
/// loopback TCP socket as the app does.
/// </remarks>
public class WifiSilentReconnectTests
{
    private static readonly string StatusQuery = ScpiMessageProducer.GetDeviceInfo.Data.Trim();

    /// <summary>The board's console idle timeout (firmware #663).</summary>
    private static readonly TimeSpan BoardIdleTimeout = TimeSpan.FromSeconds(300);

    /// <summary>
    /// A ceiling for a wait that the test expects to end. It is not a timing assertion: it only
    /// stops a broken build from hanging the run.
    /// </summary>
    private static readonly TimeSpan HangCeiling = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_wifi_connect_leaves_cores_console_keep_alive_on_inside_the_board_idle_timeout()
    {
        // The app connects through DaqifiDeviceFactory.ConnectTcpAsync, which gives a TCP device a
        // keep-alive unless the connection options turn it off. If the app ever does, an idle WiFi
        // connection drops after five minutes again.
        using var board = new LoopbackBoard(BoardStatus());
        var device = new TcpWifiDevice(board.Port);
        try
        {
            Assert.True(await Task.Run(device.Connect), device.LastConnectError?.ToString());

            var interval = device.Core.ConsoleKeepAliveInterval;
            Assert.True(interval > TimeSpan.Zero, "Core's console keep-alive must stay on for WiFi.");
            Assert.True(interval < BoardIdleTimeout / 2, $"A {interval} keep-alive does not keep the console open.");
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public void A_wifi_connect_arms_one_core_reconnect_attempt_that_does_not_resume_a_stream()
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());

            var options = device.Core.ReconnectOptions;
            Assert.True(options.Enabled);
            Assert.Equal(1, options.MaximumAttempts);
            Assert.True(options.RequireSameIdentity);
            Assert.False(options.ResumeStreaming);
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Theory]
    [InlineData(456)]
    [InlineData(0)]
    public async Task A_quiet_reconnect_that_cannot_confirm_the_board_only_queries_and_reports_the_loss(int serial)
    {
        var status = BoardStatus();
        var transport = ScriptedReplyTransport.Board(status);
        var device = new ScriptedWifiDevice(transport);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.ConnectionLost += (_, _) => lost.TrySetResult();
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var initialCommands = transport.Commands.Count;
            // The transport serializes this status afresh on each query. The next
            // connection to this endpoint will reach a different or unidentified board.
            status.DeviceSn = (ulong)serial;
            transport.Disconnect();
            await lost.Task.WaitAsync(HangCeiling);
            var replacementCommands = transport.Commands.Skip(initialCommands).ToArray();
            Assert.NotEmpty(replacementCommands);
            Assert.All(replacementCommands, command => Assert.Equal(StatusQuery, command));
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public void A_drop_while_idle_is_hidden_until_the_reconnect_fails()
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport);
        var lost = 0;
        device.ConnectionLost += (_, _) => lost++;
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());

            // Core's attempt: the drop, then the states between attempts. The user sees none.
            device.ReplayCoreState(DeviceState.Ready, DeviceState.Lost);
            device.ReplayCoreState(DeviceState.Lost, DeviceState.Retrying);
            device.ReplayCoreState(DeviceState.Retrying, DeviceState.Connecting);
            Assert.Equal(0, lost);
            Assert.True(device.Core.ReconnectOptions.Enabled);

            // The one attempt failed. Now the user is told.
            device.ReplayCoreState(DeviceState.Connecting, DeviceState.Failed);
            Assert.Equal(1, lost);
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public void A_drop_while_idle_that_reconnects_is_never_reported()
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport);
        var lost = 0;
        device.ConnectionLost += (_, _) => lost++;
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());

            device.ReplayCoreState(DeviceState.Ready, DeviceState.Lost);
            device.ReplayCoreState(DeviceState.Lost, DeviceState.Retrying);
            device.ReplayCoreState(DeviceState.Retrying, DeviceState.Connecting);
            device.ReplayCoreState(DeviceState.Connecting, DeviceState.Connected);
            device.ReplayCoreState(DeviceState.Connected, DeviceState.Initializing);
            device.ReplayCoreState(DeviceState.Initializing, DeviceState.Ready);
            Assert.Equal(0, lost);

            // One attempt per drop: the next drop while idle gets its own silent attempt, and a
            // failed one is reported.
            device.ReplayCoreState(DeviceState.Ready, DeviceState.Lost);
            Assert.Equal(0, lost);
            device.ReplayCoreState(DeviceState.Lost, DeviceState.Failed);
            Assert.Equal(1, lost);
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public async Task The_board_closing_an_idle_console_is_reconnected_by_core_without_a_report()
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport);
        var lost = 0;
        device.ConnectionLost += (_, _) => lost++;
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var statusRequests = StatusRequests(transport);

            // The board closes the socket. Core sees the drop and runs its one attempt, which asks
            // for the status again as a new connect does.
            transport.Disconnect();

            // Await between checks; do not sleep (#1179). Core's reconnect can wait in this pool
            // thread's own queue, and on a busy pool a sleeping thread kept it from running: the
            // device read Lost after the 60 s ceiling.
            var deadline = DateTime.UtcNow + HangCeiling;
            while (device.Core.State != DeviceState.Ready && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.Equal(DeviceState.Ready, device.Core.State);
            Assert.True(StatusRequests(transport) > statusRequests);
            Assert.Equal(0, lost);
            Assert.True(device.IsConnected);
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public void A_drop_while_streaming_is_reported_at_once_and_core_does_not_reconnect()
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport);
        var lost = 0;
        device.ConnectionLost += (_, _) => lost++;
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            device.IsStreaming = true;

            device.ReplayCoreState(DeviceState.Ready, DeviceState.Lost);

            // The user must know that the stream stopped, and Core must not bring back a
            // connection that the app now tears down.
            Assert.Equal(1, lost);
            Assert.False(device.Core.ReconnectOptions.Enabled);
        }
        finally
        {
            device.Disconnect();
        }
    }

    private static int StatusRequests(ScriptedReplyTransport transport) =>
        transport.Commands.Count(command => command == StatusQuery);

    /// <summary>
    /// The bench Nq1's status reduced to what Core's connect reads. The firmware version is below
    /// v3.5.0, so Core does not ask for a capability document this board would not answer.
    /// </summary>
    private static DaqifiOutMessage BoardStatus() => new()
    {
        DevicePn = "Nq1",
        DeviceSn = 123,
        DeviceFwRev = "3.4.0",
        AnalogInPortNum = 16,
        AnalogInRes = 4095,
        DigitalPortNum = 16
    };

    /// <summary>
    /// The WiFi wrapper over a scripted board instead of a socket. Everything but the transport is
    /// the real WiFi device.
    /// </summary>
    private sealed class ScriptedWifiDevice(IStreamTransport transport)
        : WifiStreamingDevice(IPAddress.Loopback, DaqifiDeviceFactory.DefaultTcpDataPort, "DAQiFi Nq1")
    {
        public CoreStreamingDevice Core => CoreDevice ?? throw new InvalidOperationException("Not connected.");

        protected override CoreStreamingDevice CreateCoreDevice()
        {
            CoreDevice = new CoreStreamingDevice(Name, transport);
            CoreDevice.Connect();
            return CoreDevice;
        }

        /// <summary>
        /// Drops the frame's device message. The base sends it to the global
        /// <c>LoggingManager.Instance</c>, which needs the application host (issue #901).
        /// </summary>
        protected override void DispatchDeviceMessage(DeviceMessage deviceMessage)
        {
        }

        /// <summary>Replays a Core state change, as Core raises it during its reconnect.</summary>
        public void ReplayCoreState(DeviceState previous, DeviceState current) =>
            OnCoreStatusChanged(Core, new DeviceStateChangedEventArgs(previous, current));
    }

    /// <summary>The real WiFi wrapper and its real connect, to a board on a loopback port.</summary>
    private sealed class TcpWifiDevice(int port)
        : WifiStreamingDevice(IPAddress.Loopback, port, "DAQiFi Nq1")
    {
        public CoreStreamingDevice Core => CoreDevice ?? throw new InvalidOperationException("Not connected.");

        /// <inheritdoc cref="ScriptedWifiDevice.DispatchDeviceMessage"/>
        protected override void DispatchDeviceMessage(DeviceMessage deviceMessage)
        {
        }
    }

    /// <summary>
    /// A board on a loopback TCP port. It answers each command line as
    /// <see cref="ScriptedReplyTransport.Board"/> does, for one client.
    /// </summary>
    private sealed class LoopbackBoard : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serve;

        public LoopbackBoard(DaqifiOutMessage status)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            var script = ScriptedReplyTransport.Board(status);
            _serve = Task.Run(() => ServeAsync(script, _stop.Token));
        }

        public int Port { get; }

        private async Task ServeAsync(ScriptedReplyTransport script, CancellationToken cancellationToken)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(cancellationToken);
                var stream = client.GetStream();
                var line = new StringBuilder();
                var buffer = new byte[1024];
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                    {
                        return;
                    }

                    for (var i = 0; i < read; i++)
                    {
                        var b = buffer[i];
                        if (b != (byte)'\n')
                        {
                            line.Append((char)b);
                            continue;
                        }

                        var command = line.ToString().Trim();
                        line.Clear();
                        if (script.ReplyFor(command) is { } reply)
                        {
                            await stream.WriteAsync(reply, cancellationToken);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                // The test ended or the client closed the socket.
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _serve.Wait(HangCeiling);
            _stop.Dispose();
        }
    }
}
