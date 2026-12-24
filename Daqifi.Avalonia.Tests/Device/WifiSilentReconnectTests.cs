using System.Net;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Google.Protobuf;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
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
    private static readonly string IdentityQuery = ScpiMessageProducer.GetDeviceIdentity.Data.Trim();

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
            // Core also asks *IDN? when the status does not come (daqifi-core#1233). Both only read.
            Assert.All(replacementCommands, command => Assert.Contains(command, new[] { StatusQuery, IdentityQuery }));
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

            await Eventually.True(() => device.Core.State == DeviceState.Ready, saw: () => device.Core.State);
            Assert.True(StatusRequests(transport) > statusRequests);
            Assert.Equal(0, lost);
            Assert.True(device.IsConnected);
        }
        finally
        {
            device.Disconnect();
        }
    }

    #region The outputs after a hidden reconnect

    /// <summary>
    /// The board keeps a PWM output on when it loses its console, and Core records it as off. The app
    /// showed it as off after the reconnect, and its OFF then sent nothing, while the pin was driven.
    /// </summary>
    [Fact]
    public async Task A_pwm_output_still_shows_on_after_a_hidden_reconnect_and_can_be_switched_off()
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var pin = Pin(device, 0);
            pin.IsPwmEnabled = true;
            pin.PwmDutyCyclePercent = 30;

            var after = await DropAndReconnect(device, transport);

            Assert.True(pin.IsPwmEnabled);
            Assert.Equal(30, pin.PwmDutyCyclePercent);
            Assert.Equal(ChannelDirection.Output, pin.Direction);
            Assert.True(pin.IsOutput);

            pin.IsPwmEnabled = false;

            await Sent(after, "PWM:CHannel:ENable 0,0");
            // A board that restarted has PWM off. The app must not start the output again on its own.
            Assert.DoesNotContain("PWM:CHannel:ENable 0,1", after());
            Assert.False(pin.IsPwmEnabled);
            Assert.False(pin.IsOutput);
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>An OFF during the attempt is not sent, so it must not show as done.</summary>
    [Fact]
    public async Task A_pwm_off_during_the_hidden_attempt_stays_on_until_it_can_be_sent()
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var pin = Pin(device, 0);
            pin.IsPwmEnabled = true;

            var after = await DropAndReconnect(device, transport, () =>
            {
                pin.IsPwmEnabled = false;
                Assert.True(pin.IsPwmEnabled);
                device.PwmFrequencyHz = 2000;
            });

            Assert.True(pin.IsPwmEnabled);
            await Sent(after, "PWM:CHannel:FREQuency 0,2000");
            Assert.DoesNotContain("PWM:CHannel:ENable 0,0", after());
            pin.IsPwmEnabled = false;
            await Sent(after, "PWM:CHannel:ENable 0,0");
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// An output level that the user sets during the attempt is not sent. The tile kept the new level,
    /// and the pin the old one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_output_level_set_during_the_hidden_attempt_reaches_the_board(bool level)
    {
        var status = BoardStatus();
        var transport = ScriptedReplyTransport.Board(status);
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var pin = Pin(device, 1);
            pin.IsOutput = true;
            pin.IsDigitalOn = true;
            pin.IsDigitalOn = !level;
            status.DigitalPortDir = Outputs(1);

            var after = await DropAndReconnect(device, transport, () => pin.IsDigitalOn = level);

            Assert.Equal(level, pin.IsDigitalOn);
            Assert.True(pin.IsOutput);
            await Sent(after, $"DIO:PORt:STATe 1,{(level ? 1 : 0)}");
            Assert.Single(after(), command => command.StartsWith("DIO:PORt:STATe", StringComparison.Ordinal));
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// A command that was written just before the drop can be lost. The board still has the pin as an
    /// input, and the drawer kept OUTPUT while the tile moved to the inputs.
    /// </summary>
    [Fact]
    public async Task A_direction_that_the_board_does_not_have_does_not_show_after_a_hidden_reconnect()
    {
        var status = BoardStatus();
        status.DigitalPortDir = Outputs();
        var transport = ScriptedReplyTransport.Board(status);
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var pin = Pin(device, 1);
            pin.IsOutput = true;

            var after = await DropAndReconnect(device, transport);

            Assert.Equal(ChannelDirection.Input, pin.Direction);
            Assert.False(pin.IsOutput);

            pin.IsDigitalOn = true;
            await Sent(after, "DIO:PORt:STATe 1,1");
            Assert.DoesNotContain(after(), command => command.StartsWith("DIO:PORt:DIRection", StringComparison.Ordinal));
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>A PWM OFF that was written just before the drop can be lost, and the pin then still runs.</summary>
    [Fact]
    public async Task A_pwm_off_is_sent_again_after_a_hidden_reconnect()
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var pin = Pin(device, 0);
            pin.IsPwmEnabled = true;
            pin.IsPwmEnabled = false;

            var after = await DropAndReconnect(device, transport);

            Assert.False(pin.IsPwmEnabled);
            await Sent(after, "PWM:CHannel:ENable 0,0");
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// A board that restarted has its analog inputs off and says so in its status. Core then switches
    /// them on again. The tiles showed them as off, and a tap to switch one on switched it off.
    /// </summary>
    [Fact]
    public async Task An_analog_input_that_core_switches_on_again_after_a_restart_shows_on()
    {
        var status = BoardStatus();
        var transport = ScriptedReplyTransport.Board(status);
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var input = device.DataChannels.OfType<AnalogChannel>().Single(channel => channel.Index == 0);
            device.AddChannel(input);
            Assert.True(input.IsActive);
            // What a tile shows: the value that it read at the last notification.
            var shown = input.IsActive;
            var wasOff = false;
            input.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(IChannel.IsActive))
                {
                    shown = input.IsActive;
                    wasOff |= !shown;
                }
            };
            status.AnalogInPortEnabled = ByteString.CopyFrom(0, 0);

            await DropAndReconnect(device, transport, transport.Commands[^1]);

            await Eventually.True(() => shown, saw: () => $"tile={shown}, input={input.IsActive}");
            Assert.True(input.IsActive);
            Assert.True(wasOff, "The status of the restarted board did not switch the input off.");
        }
        finally
        {
            device.Disconnect();
        }
    }

    private static DigitalChannel Pin(ScriptedWifiDevice device, int index) =>
        device.DataChannels.OfType<DigitalChannel>().Single(pin => pin.Index == index);

    /// <summary>
    /// The board closes the console once it has every command sent so far, and Core reconnects.
    /// <paramref name="meanwhile"/> runs before the attempt, which Core starts one second after the
    /// drop. Returns the commands sent since the drop.
    /// </summary>
    private static async Task<Func<IReadOnlyList<string>>> DropAndReconnect(
        ScriptedWifiDevice device, ScriptedReplyTransport transport, Action? meanwhile = null)
    {
        // Core writes in order, so the board has the test's commands once it has this one. The last of
        // them is no such sign: the same command can be in the list two times.
        const string marker = "TEST:MARKer";
        device.Core.Send(new ScpiMessage(marker));
        await Sent(() => transport.Commands, marker);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.Core.Reconnected += (_, _) => reconnected.TrySetResult();
        var before = transport.Commands.Count;

        transport.Disconnect();
        meanwhile?.Invoke();

        await reconnected.Task.WaitAsync(HangCeiling);
        return () => transport.Commands.Skip(before).ToArray();
    }

    /// <summary>Core writes a command on another thread, some time after the call.</summary>
    private static Task Sent(Func<IReadOnlyList<string>> commands, string command) =>
        Eventually.True(() => commands().Contains(command), saw: () => string.Join(" | ", commands()));

    /// <summary>The direction bits of a status, where a set bit is an input.</summary>
    private static ByteString Outputs(params int[] pins)
    {
        var inputs = pins.Aggregate(0xFFFF, (bits, pin) => bits & ~(1 << pin));
        return ByteString.CopyFrom((byte)inputs, (byte)(inputs >> 8));
    }

    #endregion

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
}
