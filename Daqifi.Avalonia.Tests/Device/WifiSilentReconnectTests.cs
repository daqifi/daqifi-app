using System.Collections.Concurrent;
using System.Net;
using System.Text;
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
public class WifiSilentReconnectTests : WifiSilentReconnectTestBase
{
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
            // Core also asks *IDN? when the status does not come (daqifi-core#1233).
            Assert.All(replacementCommands, command => Assert.True(OnlyReads(command), command));
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// While this app was away, another program started a recording. The board obeys a stop from any
    /// connection, so the hidden reconnect must only read, and then end as a lost connection.
    /// </summary>
    /// <param name="streamsTo">
    /// The board's answer to where the stream goes: 0 USB, 2 SD card, 3 both, none (old firmware).
    /// </param>
    [Theory]
    [InlineData("0")]
    [InlineData("2")]
    [InlineData("3")]
    [InlineData(null)]
    public async Task A_hidden_reconnect_leaves_the_stream_of_another_program_alone(string? streamsTo)
    {
        var board = ScriptedReplyTransport.Board(BoardStatus());
        var streams = false;
        var transport = new ScriptedReplyTransport(command =>
            !streams ? board.ReplyFor(command)
            : ScriptedReplyTransport.IsConnectQuestion(command)
                ? Line(streamsTo is null
                    ? $"{ScriptedReplyTransport.Identification};1;**ERROR: -113, \"Undefined header\""
                    : ScriptedReplyTransport.ConnectAnswer(streamsTo))
            : board.ReplyFor(command));
        var device = new ScriptedWifiDevice(transport);
        var reasons = new List<string>();
        device.ConnectionLost += (_, e) => { lock (reasons) { reasons.Add(e.Reason); } };
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var before = transport.Commands.Count;
            var core = device.Core;
            // Ends when Core's attempt has ended, so that no command can come after the checks.
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            core.ReconnectFailed += (_, _) => ended.TrySetResult();
            core.Reconnected += (_, _) => ended.TrySetResult();

            streams = true;
            transport.Disconnect();
            await ended.Task.WaitAsync(HangCeiling);

            Assert.DoesNotContain(transport.Commands.Skip(before), c => !OnlyReads(c));
            var reason = streamsTo is "2" or "3" ? "the board records to its SD card" : "another program uses the board";
            lock (reasons) { Assert.Equal([reason], reasons); }
            Assert.False(device.IsConnected);
            Assert.False(core.IsConnected);
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// Review of PR #1604: only a clear answer to the question that was asked lets the reconnect go on
    /// and stop a stream. With a second try, the late answer to the first question was read as the
    /// answer to the next one, and the recording of another program ended.
    /// </summary>
    /// <param name="firstMs">
    /// How long the board needs for its first answer, which says that it is free. Another program starts
    /// after that, so each later answer says that it streams.
    /// </param>
    /// <param name="answer">Its later answers, or null when none comes.</param>
    [Theory]
    [InlineData(1200, ";1;0;0")]
    [InlineData(3500, ";1;0;0")]
    [InlineData(0, null)]
    [InlineData(0, ";1")]
    public async Task Without_a_clear_answer_the_hidden_reconnect_only_asks(int firstMs, string? answer)
    {
        var questions = 0;
        using var board = new LoopbackBoard(BoardStatus(), command =>
            command == IdentityQuery ? (0, ScriptedReplyTransport.Identification)
            : !ScriptedReplyTransport.IsConnectQuestion(command) ? (0, null)
            : firstMs > 0 && questions++ == 0 ? (firstMs, ScriptedReplyTransport.ConnectAnswer(null))
            : (0, answer is null ? null : ScriptedReplyTransport.Identification + answer));
        var device = new TcpWifiDevice(board.Port);
        var lost = 0;
        device.ConnectionLost += (_, _) => Interlocked.Increment(ref lost);
        try
        {
            Assert.True(await Task.Run(device.Connect), device.LastConnectError?.ToString());
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            device.Core.ReconnectFailed += (_, _) => ended.TrySetResult();
            device.Core.Reconnected += (_, _) => ended.TrySetResult();
            var before = board.Commands.Count;

            board.DropClient();
            await ended.Task.WaitAsync(HangCeiling);
            await board.ClientClosed.WaitAsync(HangCeiling);

            Assert.Contains(board.Commands.Skip(before), ScriptedReplyTransport.IsConnectQuestion);
            Assert.All(board.Commands.Skip(before), command => Assert.True(OnlyReads(command), command));
            Assert.Equal(1, Volatile.Read(ref lost));
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// On a real board the first question got no answer in 3 s while another program recorded over
    /// USB. The user then read "connection lost" and the advice to restart the board, which ends that
    /// recording.
    /// </summary>
    [Fact]
    public async Task A_board_that_accepts_the_connection_and_gives_no_answer_can_be_in_use()
    {
        using var board = new LoopbackBoard(BoardStatus(), _ => (0, null));
        var device = new TcpWifiDevice(board.Port);
        var reasons = new ConcurrentQueue<string>();
        device.ConnectionLost += (_, e) => reasons.Enqueue(e.Reason);
        try
        {
            Assert.True(await Task.Run(device.Connect), device.LastConnectError?.ToString());
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            device.Core.ReconnectFailed += (_, _) => ended.TrySetResult();
            device.Core.Reconnected += (_, _) => ended.TrySetResult();
            var before = board.Commands.Count;

            board.DropClient();
            await ended.Task.WaitAsync(HangCeiling);
            await board.ClientClosed.WaitAsync(HangCeiling);

            Assert.All(board.Commands.Skip(before), command => Assert.True(OnlyReads(command), command));
            Assert.Equal(["the device gave no clear answer"], reasons);
            Assert.Equal(OtherProgramUse.Possible, device.LostToOtherProgram);
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// A stop that went into the dead connection leaves the board streaming to WiFi. Only this app
    /// can receive that stream, so the reconnect stops it and works as before. If the frames hide
    /// the answers, it is not clear whose stream it is, and the reconnect ends.
    /// </summary>
    /// <param name="framesWithoutPause">True when the frames of that stream come during the question.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_hidden_reconnect_stops_a_stream_that_this_app_left_behind_after_a_clear_answer(bool framesWithoutPause)
    {
        var board = ScriptedReplyTransport.Board(BoardStatus());
        var streams = false;
        var transport = new ScriptedReplyTransport(command =>
        {
            if (command == StopCommand) { Volatile.Write(ref streams, false); }
            return !Volatile.Read(ref streams) ? board.ReplyFor(command)
                : ScriptedReplyTransport.IsConnectQuestion(command) ? Line(ScriptedReplyTransport.ConnectAnswer("1"))
                : board.ReplyFor(command);
        });
        var device = new ScriptedWifiDevice(transport);
        var lost = 0;
        device.ConnectionLost += (_, _) => Interlocked.Increment(ref lost);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var before = transport.Commands.Count;
            var core = device.Core;
            var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.ReconnectFailed += (_, _) => ended.TrySetResult(false);
            core.Reconnected += (_, _) => ended.TrySetResult(true);

            if (framesWithoutPause)
            {
                // A frame with only the time stamp 10, which is also a line break.
                byte[] frame = [0x02, 0x08, 0x0A];
                transport.BetweenAnswers = () => Volatile.Read(ref streams) ? frame : null;
            }

            // The read that waits now must see that the board streams.
            Volatile.Write(ref streams, true);
            transport.Answer([]);

            transport.Disconnect();

            // Core finds the answer between the frames most of the time.
            var reconnected = await ended.Task.WaitAsync(HangCeiling);
            Assert.True(reconnected || framesWithoutPause);
            Assert.Equal(reconnected, transport.Commands.Skip(before).Contains(StopCommand));
            Assert.Equal(reconnected ? 0 : 1, Volatile.Read(ref lost));
            Assert.Equal(reconnected, device.IsConnected);
        }
        finally
        {
            transport.BetweenAnswers = null;
            device.Disconnect();
        }
    }

    private static byte[] Line(string text) => Encoding.ASCII.GetBytes(text + "\r\n");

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
}

/// <summary>The outputs after a hidden reconnect.</summary>
public class WifiSilentReconnectOutputTests : WifiSilentReconnectTestBase
{
    /// <summary>
    /// A board keeps an output HIGH after the app is gone. The next connect showed it as LOW. An input that reads
    /// HIGH is not an output that is on.
    /// </summary>
    [Theory]
    [InlineData("24\r\n", true)]
    [InlineData("16\r\n", false)]
    public void A_connect_shows_the_level_that_the_board_drives(string answer, bool isHigh)
    {
        const string question = "DIO:PORt:STATe?";
        var status = BoardStatus();
        status.DigitalPortDir = Outputs(3);
        var board = ScriptedReplyTransport.Board(status);
        var transport = new ScriptedReplyTransport(command =>
            command == question ? System.Text.Encoding.ASCII.GetBytes(answer) : board.ReplyFor(command));
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());

            Assert.Equal(isHigh, Pin(device, 3).IsDigitalOn);
            Assert.False(Pin(device, 4).IsDigitalOn);
            Assert.Equal(2, transport.Commands.Count(c => c == question));
            Assert.DoesNotContain(transport.Commands, c => c.StartsWith("DIO:PORt:STATe ", StringComparison.Ordinal));
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>After a run an alarm asks for the level that it gave last. A board that refuses the question is there all the same.</summary>
    [Theory]
    [InlineData("24\r\n", true)]
    [InlineData("16\r\n", false)]
    [InlineData("**ERROR: -113,\"Undefined header\"\r\n", true)]
    [InlineData("**ERROR: -200,\"Execution error\"\r\n", null)]
    [InlineData("garbage\r\n", null)]
    [InlineData("", null)]
    public async Task A_question_for_one_level_gives_it_or_says_that_no_answer_came(string answer, bool? isHigh)
    {
        var status = BoardStatus();
        status.DigitalPortDir = Outputs(3);
        var board = ScriptedReplyTransport.Board(status);
        var transport = new ScriptedReplyTransport(command =>
            command == "DIO:PORt:STATe?" ? System.Text.Encoding.ASCII.GetBytes(answer) : board.ReplyFor(command));
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var pin = Pin(device, 3);
            pin.Drive(true);

            Assert.Equal(isHigh, await device.AskForLevelAsync(pin));
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>A board that gives a level one time knows the question. Its refusals say nothing about the level then.</summary>
    [Theory]
    [InlineData("16\r\n", "**ERROR: -113,\"Undefined header\"\r\n")]
    [InlineData("**ERROR: -113,\"Undefined header\"\r\n", "16\r\n")]
    public async Task A_refusal_beside_a_level_confirms_nothing(string first, string second)
    {
        var questions = 0;
        var status = BoardStatus();
        status.DigitalPortDir = Outputs(3);
        var board = ScriptedReplyTransport.Board(status);
        var transport = new ScriptedReplyTransport(command =>
            command == "DIO:PORt:STATe?" ? System.Text.Encoding.ASCII.GetBytes(questions++ % 2 == 0 ? first : second) : board.ReplyFor(command));
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var pin = Pin(device, 3);
            pin.Drive(true);
            questions = 0;

            Assert.Null(await device.AskForLevelAsync(pin));

            Assert.True(questions > 1);
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// A board that gives no level still connects, and the pin must not show the one from before, or LOW. A choice of
    /// LOW goes out then, although the app had LOW all the time.
    /// </summary>
    [Fact]
    public async Task A_level_that_the_board_does_not_give_shows_as_unknown_until_the_user_sets_one()
    {
        const string question = "DIO:PORt:STATe?";
        string? answer = "8\r\n";
        var status = BoardStatus();
        status.DigitalPortDir = Outputs(3, 5);
        var board = ScriptedReplyTransport.Board(status);
        var transport = new ScriptedReplyTransport(command =>
            command == question ? answer is null ? null : System.Text.Encoding.ASCII.GetBytes(answer) : board.ReplyFor(command));
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            Assert.True(Pin(device, 3).IsLevelHigh);
            device.Disconnect();

            answer = null;
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            using var tile = new Daqifi.Desktop.ViewModels.ChannelTileViewModel(Pin(device, 3), null, "Board", false);
            Assert.All([Pin(device, 3), Pin(device, 5)], pin =>
            {
                Assert.True(pin.IsLevelUnknown);
                Assert.False(pin.IsLevelHigh);
                Assert.False(pin.IsLevelLow);
            });
            Assert.Equal("UNKNOWN", tile.Value);
            Assert.False(tile.ShowDriveToggle);
            Assert.DoesNotContain(transport.Commands, c => c.StartsWith("DIO:PORt:STATe ", StringComparison.Ordinal));

            Pin(device, 3).IsLevelHigh = true;
            Pin(device, 5).IsLevelLow = true;
            await Sent(() => transport.Commands, "DIO:PORt:STATe 3,1");
            await Sent(() => transport.Commands, "DIO:PORt:STATe 5,0");
            Assert.True(Pin(device, 3).IsLevelHigh);
            Assert.True(Pin(device, 5).IsLevelLow);
            Assert.Equal("HIGH", tile.Value);
            Assert.True(tile.ShowDriveToggle);
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// Over WiFi the late answer to another question can come first, and each answer is then one question behind. A "0"
    /// would show LOW for an output that is HIGH. Input 1 changes all the time, and that is no doubt about output 3.
    /// </summary>
    [Theory]
    [InlineData("0|8|10", true)]
    [InlineData("nonsense|8|10", true)]
    [InlineData("8|0|2", false)]
    [InlineData("0|8|0|8", null)]
    public void A_late_answer_to_another_question_is_not_the_level(string answers, bool? isHigh)
    {
        var left = new Queue<string>(answers.Split('|'));
        var status = BoardStatus();
        status.DigitalPortDir = Outputs(3);
        var board = ScriptedReplyTransport.Board(status);
        var transport = new ScriptedReplyTransport(command =>
            command == "DIO:PORt:STATe?" ? System.Text.Encoding.ASCII.GetBytes(left.Dequeue() + "\r\n") : board.ReplyFor(command));
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());

            Assert.Equal(isHigh is null, Pin(device, 3).IsLevelUnknown);
            Assert.Equal(isHigh is true, Pin(device, 3).IsLevelHigh);
            Assert.Equal(isHigh is false, Pin(device, 3).IsLevelLow);
            Assert.Empty(left);
            Assert.DoesNotContain(transport.Commands, c => c.StartsWith("DIO:PORt:STATe ", StringComparison.Ordinal));
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>A board with no output is not asked, so its connect takes no longer.</summary>
    [Fact]
    public void A_connect_to_a_board_with_no_output_does_not_ask_for_levels()
    {
        var status = BoardStatus();
        status.DigitalPortDir = Outputs();
        var transport = ScriptedReplyTransport.Board(status);
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            Assert.DoesNotContain("DIO:PORt:STATe?", transport.Commands);
        }
        finally
        {
            device.Disconnect();
        }
    }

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

    private static DigitalChannel Pin(ScriptedWifiDevice device, int index) =>
        device.DataChannels.OfType<DigitalChannel>().Single(pin => pin.Index == index);
}

/// <summary>The inputs after a hidden reconnect, and a start during it.</summary>
public class WifiSilentReconnectInputTests : WifiSilentReconnectTestBase
{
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

            await DropAndReconnect(device, transport);

            await Eventually.True(() => shown, saw: () => $"tile={shown}, input={input.IsActive}");
            Assert.True(input.IsActive);
            Assert.True(wasOff, "The status of the restarted board did not switch the input off.");
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// The user switches inputs during the hidden attempt. Core then restored the set from before the
    /// drop, but the recording followed the user: it lost every sample of the first input.
    /// </summary>
    /// <param name="setup">Whether Core is already setting the board up, so that it still takes a command.</param>
    /// <param name="all">Whether the user switches every channel off before the new one goes on.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Inputs_switched_during_the_hidden_attempt_stay_switched(bool setup, bool all)
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var inputs = device.DataChannels.OfType<AnalogChannel>().OrderBy(channel => channel.Index).ToList();
            device.AddChannels([inputs[0], inputs[2]]);
            void Switch()
            {
                if (all) { device.RemoveAllChannels(); } else { device.RemoveChannel(inputs[2]); }
                device.AddChannel(inputs[1]);
            }

            if (setup)
            {
                device.Core.StateChanged += (_, e) =>
                {
                    if (e.CurrentState == DeviceState.Initializing) { Switch(); }
                };
            }

            await DropAndReconnect(device, transport, setup ? null : Switch);

            int[] expected = all ? [1] : [0, 1];
            string Active() => string.Join(",", inputs.Where(channel => channel.IsActive).Select(channel => channel.Index));
            await Eventually.True(() => Active() == string.Join(",", expected), saw: Active);
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// The user starts a stream during the hidden attempt. Core stops it when it sets the board up again,
    /// and the app showed a stream, or a recording, that never got a sample.
    /// </summary>
    [Theory]
    [InlineData(DeviceState.Retrying)]
    [InlineData(DeviceState.Initializing)]
    [InlineData(DeviceState.Ready)]
    public async Task A_start_during_the_hidden_attempt_is_refused_and_a_later_one_streams(DeviceState during)
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            device.AddChannel(device.DataChannels.OfType<AnalogChannel>().First());
            Exception? refusal = null;
            device.Core.StateChanged += (_, e) =>
            {
                if (e.CurrentState == during) { refusal = Record.Exception(device.InitializeStreaming); }
            };

            await DropAndReconnect(device, transport);

            Assert.Equal(
                AbstractStreamingDevice.StartRefusedInReconnect,
                Assert.IsType<CaptureStartBlockedException>(refusal).Message);
            Assert.False(device.IsStreaming);

            device.InitializeStreaming();
            Assert.True(device.IsStreaming);
            Assert.True(device.Core.IsStreaming);
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>A change for an attempt that failed must not come back on the next connection.</summary>
    [Fact]
    public async Task Inputs_switched_during_an_attempt_that_failed_are_forgotten()
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport);
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var input = device.DataChannels.OfType<AnalogChannel>().Single(channel => channel.Index == 0);
            device.ReplayCoreState(DeviceState.Ready, DeviceState.Lost);
            device.AddChannel(input);
            Assert.False(input.IsActive);

            device.ReplayCoreState(DeviceState.Retrying, DeviceState.Failed);
            device.AddChannel(input);

            await Eventually.True(() => input.IsActive);
        }
        finally
        {
            device.Disconnect();
        }
    }
}
/// <summary>
/// What these tests have in common. Each waits some seconds for a reconnect, and xUnit runs the tests of one
/// class one after the other, so they are in several classes.
/// </summary>
public abstract class WifiSilentReconnectTestBase
{
    private protected static readonly string StatusQuery = ScpiMessageProducer.GetDeviceInfo.Data.Trim();
    private protected static readonly string IdentityQuery = ScpiMessageProducer.GetDeviceIdentity.Data.Trim();
    private protected static readonly string StopCommand = ScpiMessageProducer.StopStreaming.Data.Trim();

    /// <summary>Whether a command changes nothing on the board.</summary>
    private protected static bool OnlyReads(string command) =>
        ScriptedReplyTransport.IsConnectQuestion(command) || command == StatusQuery || command == IdentityQuery;

    /// <summary>The board's console idle timeout (firmware #663).</summary>
    private protected static readonly TimeSpan BoardIdleTimeout = TimeSpan.FromSeconds(300);

    /// <summary>
    /// A ceiling for a wait that the test expects to end. It is not a timing assertion: it only
    /// stops a broken build from hanging the run.
    /// </summary>
    private protected static readonly TimeSpan HangCeiling = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The board closes the console once it has every command sent so far, and Core reconnects.
    /// <paramref name="meanwhile"/> runs before the attempt, which Core starts one second after the
    /// drop. Returns the commands sent since the drop.
    /// </summary>
    private protected static async Task<Func<IReadOnlyList<string>>> DropAndReconnect(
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
    private protected static Task Sent(Func<IReadOnlyList<string>> commands, string command) =>
        Eventually.True(() => commands().Contains(command), saw: () => string.Join(" | ", commands()));

    /// <summary>The direction bits of a status, where a set bit is an input.</summary>
    private protected static ByteString Outputs(params int[] pins)
    {
        var inputs = pins.Aggregate(0xFFFF, (bits, pin) => bits & ~(1 << pin));
        return ByteString.CopyFrom((byte)inputs, (byte)(inputs >> 8));
    }

    private protected static int StatusRequests(ScriptedReplyTransport transport) =>
        transport.Commands.Count(command => command == StatusQuery);

    /// <summary>
    /// The bench Nq1's status reduced to what Core's connect reads. The firmware version is below
    /// v3.5.0, so Core does not ask for a capability document this board would not answer.
    /// </summary>
    private protected static DaqifiOutMessage BoardStatus() => new()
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
    private protected sealed class ScriptedWifiDevice(IStreamTransport transport)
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
    private protected sealed class TcpWifiDevice(int port)
        : WifiStreamingDevice(IPAddress.Loopback, port, "DAQiFi Nq1")
    {
        public CoreStreamingDevice Core => CoreDevice ?? throw new InvalidOperationException("Not connected.");

        /// <inheritdoc cref="ScriptedWifiDevice.DispatchDeviceMessage"/>
        protected override void DispatchDeviceMessage(DeviceMessage deviceMessage)
        {
        }
    }
}
