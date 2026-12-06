using System.Net;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Desktop.Device;
using Google.Protobuf;
using Xunit;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;
using UsbStreamingDevice = Daqifi.Desktop.Device.UsbDevice.UsbStreamingDevice;
using WifiStreamingDevice = Daqifi.Desktop.Device.WiFiDevice.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The WiFi heartbeat and the silent reconnect (issue #843). The board closes a TCP console that
/// sends nothing for 300 s, so an idle WiFi device must send a harmless query before that, and
/// must not send it while it streams or over USB.
/// </summary>
/// <remarks>
/// Each row runs the wrapper's real <c>Connect()</c> over a real Core streaming device and a
/// scripted board (<see cref="ScriptedReplyTransport"/>), and moves a fake clock. The heartbeat is
/// seen on the wire, as the board would see it.
/// </remarks>
public class WifiHeartbeatTests
{
    private static readonly string ErrorCountQuery = ScpiMessageProducer.GetSystemErrorCount.Data.Trim();
    private static readonly string StatusQuery = ScpiMessageProducer.GetDeviceInfo.Data.Trim();

    /// <summary>The board's console idle timeout (firmware #663).</summary>
    private static readonly TimeSpan BoardIdleTimeout = TimeSpan.FromSeconds(300);

    [Fact]
    public void An_idle_wifi_device_sends_a_heartbeat_before_the_board_closes_the_console()
    {
        var clock = new SteppingClock();
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport) { HeartbeatClock = clock };
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            Assert.Equal(0, HeartbeatsSent(transport));

            // Step one second at a time and stop at the first heartbeat. It must come well inside
            // the board's timeout.
            var idle = TimeSpan.Zero;
            while (HeartbeatsSent(transport) == 0 && idle < BoardIdleTimeout)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                idle += TimeSpan.FromSeconds(1);
                WaitForHeartbeats(device, transport, expected: 1, idle >= AbstractStreamingDevice.HeartbeatInterval);
            }

            Assert.Equal(1, HeartbeatsSent(transport));
            Assert.Equal(AbstractStreamingDevice.HeartbeatInterval, idle);
            Assert.True(idle < BoardIdleTimeout);

            // And it keeps coming: the board sees console traffic once a minute for as long as the
            // device is connected and quiet.
            for (var i = 2; i <= 6; i++)
            {
                clock.Advance(AbstractStreamingDevice.HeartbeatInterval);
                WaitForHeartbeats(device, transport, expected: i, mustArrive: true);
            }

            Assert.Equal(6, HeartbeatsSent(transport));
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public void No_heartbeat_is_sent_while_the_device_streams()
    {
        var clock = new SteppingClock();
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport) { HeartbeatClock = clock };
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());

            // The stream is traffic on its own, and a text query pauses its decoding.
            device.IsStreaming = true;
            for (var i = 0; i < 10; i++)
            {
                clock.Advance(AbstractStreamingDevice.HeartbeatInterval);
            }

            Assert.Equal(0, HeartbeatsSent(transport));

            // Positive control on the same device: once the stream stops, the heartbeat resumes.
            device.IsStreaming = false;
            clock.Advance(AbstractStreamingDevice.HeartbeatInterval);
            WaitForHeartbeats(device, transport, expected: 1, mustArrive: true);
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public async Task A_heartbeat_on_the_wire_ends_before_a_stream_start_sends_anything()
    {
        var clock = new SteppingClock();
        var board = RacingBoard.Create(holdHeartbeatAnswer: true);
        var device = new ScriptedWifiDevice(board) { HeartbeatClock = clock };
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var frames = CountStreamFrames(device);

            // The heartbeat goes out, and the board holds its answer: the text exchange is open.
            clock.Advance(AbstractStreamingDevice.HeartbeatInterval);
            WaitUntil(() => HeartbeatsSent(board) == 1);
            Assert.True(device.IsHeartbeatInFlight);

            // The user taps Start during the exchange. The start must wait for it.
            var start = Task.Run(device.InitializeStreaming);
            Assert.NotSame(start, await Task.WhenAny(start, Task.Delay(500)));
            Assert.Equal(0, StartCommandsSent(board));

            // The board answers. The exchange ends, then the start goes out.
            board.Answer(Ascii("0\r\n"));
            await start.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(device.IsStreaming);

            var commands = board.Commands.ToList();
            Assert.True(commands.IndexOf(ErrorCountQuery) < commands.FindIndex(IsStartCommand));

            // Every frame the board sends after the start reaches the app as a frame.
            WaitUntil(() => frames.Count == RacingBoard.FramesPerStart);
            Assert.Equal(RacingBoard.FramesPerStart, frames.Count);
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public void A_stream_start_that_wins_the_race_to_a_queued_heartbeat_sends_no_heartbeat()
    {
        var clock = new SteppingClock();
        var board = RacingBoard.Create(holdHeartbeatAnswer: false);
        var device = new ScriptedWifiDevice(board) { HeartbeatClock = clock };
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var frames = CountStreamFrames(device);

            // The tick has found the device quiet and decided to send. Before the heartbeat is
            // admitted, the user's Start runs to the end.
            device.BeforeHeartbeatAdmission = device.InitializeStreaming;
            clock.Advance(AbstractStreamingDevice.HeartbeatInterval);
            WaitUntil(() => !device.IsHeartbeatInFlight);

            Assert.True(device.IsStreaming);
            Assert.Equal(1, StartCommandsSent(board));
            Assert.Equal(0, HeartbeatsSent(board));

            WaitUntil(() => frames.Count == RacingBoard.FramesPerStart);
            Assert.Equal(RacingBoard.FramesPerStart, frames.Count);
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public void No_heartbeat_is_sent_over_usb()
    {
        var clock = new SteppingClock();
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new UsbStreamingDevice(transport, "DAQiFi Nq1") { HeartbeatClock = clock };
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());

            // The board's idle timeout is on its TCP console only.
            Assert.Equal(0, clock.LiveTimers);
            for (var i = 0; i < 10; i++)
            {
                clock.Advance(AbstractStreamingDevice.HeartbeatInterval);
            }

            Assert.Equal(0, HeartbeatsSent(transport));
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public void Disconnect_stops_the_heartbeat()
    {
        var clock = new SteppingClock();
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport) { HeartbeatClock = clock };

        Assert.True(device.Connect(), device.LastConnectError?.ToString());
        Assert.Equal(1, clock.LiveTimers);

        device.Disconnect();

        Assert.Equal(0, clock.LiveTimers);
    }

    [Fact]
    public void A_wifi_connect_arms_one_core_reconnect_attempt_that_does_not_resume_a_stream()
    {
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport) { HeartbeatClock = new SteppingClock() };
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());

            var options = device.Core.ReconnectOptions;
            Assert.True(options.Enabled);
            Assert.Equal(1, options.MaximumAttempts);
            Assert.False(options.ResumeStreaming);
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
        var device = new ScriptedWifiDevice(transport) { HeartbeatClock = new SteppingClock() };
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
        var device = new ScriptedWifiDevice(transport) { HeartbeatClock = new SteppingClock() };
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
    public void The_board_closing_an_idle_console_is_reconnected_by_core_without_a_report()
    {
        var clock = new SteppingClock();
        var transport = ScriptedReplyTransport.Board(BoardStatus());
        var device = new ScriptedWifiDevice(transport) { HeartbeatClock = clock };
        var lost = 0;
        device.ConnectionLost += (_, _) => lost++;
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            var statusRequests = StatusRequests(transport);

            // The board closes the socket. Core sees the drop and runs its one attempt, which asks
            // for the status again as a new connect does.
            transport.Disconnect();

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (device.Core.State != DeviceState.Ready && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20);
            }

            Assert.Equal(DeviceState.Ready, device.Core.State);
            Assert.True(StatusRequests(transport) > statusRequests);
            Assert.Equal(0, lost);
            Assert.True(device.IsConnected);

            // The heartbeat goes on over the new session.
            clock.Advance(AbstractStreamingDevice.HeartbeatInterval);
            WaitForHeartbeats(device, transport, expected: 1, mustArrive: true);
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
        var device = new ScriptedWifiDevice(transport) { HeartbeatClock = new SteppingClock() };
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

    private static int HeartbeatsSent(ScriptedReplyTransport transport) =>
        transport.Commands.Count(command => command == ErrorCountQuery);

    private static int StatusRequests(ScriptedReplyTransport transport) =>
        transport.Commands.Count(command => command == StatusQuery);

    private static bool IsStartCommand(string command) =>
        command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal);

    private static int StartCommandsSent(ScriptedReplyTransport transport) =>
        transport.Commands.Count(IsStartCommand);

    private static byte[] Ascii(string text) => System.Text.Encoding.ASCII.GetBytes(text);

    private static void WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }
    }

    /// <summary>Counts the stream frames that Core decodes as frames, not as text.</summary>
    private static List<uint> CountStreamFrames(ScriptedWifiDevice device)
    {
        var frames = new List<uint>();
        device.Core.MessageReceived += (_, e) =>
        {
            if (e.Message is { MsgTimeStamp: > 0 } frame)
            {
                lock (frames) { frames.Add(frame.MsgTimeStamp); }
            }
        };
        return frames;
    }

    /// <summary>
    /// A board for the heartbeat-against-start races. It answers a stream start with
    /// <see cref="FramesPerStart"/> stream frames at once, so a text exchange that is open at
    /// that moment would read them as text. It can hold back the answer to the heartbeat, which
    /// keeps the heartbeat's text exchange open until the test gives the answer.
    /// </summary>
    private static class RacingBoard
    {
        public const int FramesPerStart = 3;

        public static ScriptedReplyTransport Create(bool holdHeartbeatAnswer)
        {
            var errorQuery = ScpiMessageProducer.GetSystemError.Data.Trim();
            return new ScriptedReplyTransport(command =>
                command == errorQuery ? Ascii("0,\"No error\"\r\n")
                : command == ErrorCountQuery ? (holdHeartbeatAnswer ? null : Ascii("0\r\n"))
                : command == StatusQuery ? Delimited(BoardStatus())
                : IsStartCommand(command) ? StreamFrames()
                : null);
        }

        private static byte[] StreamFrames()
        {
            using var buffer = new MemoryStream();
            for (var i = 1; i <= FramesPerStart; i++)
            {
                var frame = new DaqifiOutMessage { MsgTimeStamp = (uint)(i * 1000) };
                frame.AnalogInData.Add(100);
                frame.WriteDelimitedTo(buffer);
            }

            return buffer.ToArray();
        }

        private static byte[] Delimited(Google.Protobuf.IMessage message)
        {
            using var buffer = new MemoryStream();
            message.WriteDelimitedTo(buffer);
            return buffer.ToArray();
        }
    }

    /// <summary>
    /// The heartbeat leaves on a pool thread, so a tick that sends one shows on the wire a moment
    /// later. When one must arrive, waits for <paramref name="expected"/> heartbeats and for the
    /// answer to the last one, so the next tick is not skipped as a second query on top of the
    /// first. Otherwise returns at once.
    /// </summary>
    private static void WaitForHeartbeats(
        AbstractStreamingDevice device, ScriptedReplyTransport transport, int expected, bool mustArrive)
    {
        if (!mustArrive)
        {
            return;
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while ((HeartbeatsSent(transport) < expected || device.IsHeartbeatInFlight) && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }

        Assert.Equal(expected, HeartbeatsSent(transport));
        Assert.False(device.IsHeartbeatInFlight, "The board answered, so the heartbeat must be over.");
    }

    /// <summary>
    /// The bench Nq1's status reduced to what Core's connect reads. The firmware version is below
    /// v3.5.0, so Core does not ask for a capability document this board would not answer.
    /// </summary>
    private static DaqifiOutMessage BoardStatus() => new()
    {
        DevicePn = "Nq1",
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

        /// <summary>Replays a Core state change, as Core raises it during its reconnect.</summary>
        public void ReplayCoreState(DeviceState previous, DeviceState current) =>
            OnCoreStatusChanged(Core, new DeviceStateChangedEventArgs(previous, current));
    }

    /// <summary>
    /// A clock that moves only when the test moves it. Unlike <c>ManualClock</c>, a timer fires
    /// when the clock passes its due time, and again every period after that.
    /// </summary>
    private sealed class SteppingClock : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<SteppingTimer> _timers = [];
        private TimeSpan _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_gate) { return _now.Ticks; }
        }

        public int LiveTimers
        {
            get { lock (_gate) { return _timers.Count(t => t.Due != null); } }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new SteppingTimer(this, callback, state);
            lock (_gate)
            {
                _timers.Add(timer);
                timer.Set(_now, dueTime, period);
            }

            return timer;
        }

        /// <summary>Moves the clock and fires, in order, every timer that came due on the way.</summary>
        public void Advance(TimeSpan by)
        {
            TimeSpan target;
            lock (_gate) { target = _now + by; }

            while (true)
            {
                SteppingTimer? next;
                lock (_gate)
                {
                    next = _timers
                        .Where(t => t.Due is { } due && due <= target)
                        .MinBy(t => t.Due);
                    if (next == null)
                    {
                        _now = target;
                        return;
                    }

                    _now = next.Due!.Value;
                    next.Due = next.Period is { } period ? _now + period : null;
                }

                next.Fire();
            }
        }

        private sealed class SteppingTimer(SteppingClock clock, TimerCallback callback, object? state) : ITimer
        {
            public TimeSpan? Due { get; set; }

            public TimeSpan? Period { get; private set; }

            public void Set(TimeSpan now, TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
                Period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : period;
            }

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._gate) { Set(clock._now, dueTime, period); }
                return true;
            }

            public void Dispose()
            {
                lock (clock._gate) { Due = null; Period = null; }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
