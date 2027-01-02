using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Google.Protobuf;

namespace Daqifi.Demo;

/// <summary>
/// A Nyquist 1 in software, on a TCP port of this computer. The app connects to it as to a board on WiFi, so it uses
/// its real link and its real decoding with known signals. Only this computer can reach the port. The demo board of
/// the app is one (<see cref="DemoBoard"/>), and so is <c>--board</c> of HeadlessBench.
/// </summary>
/// <remarks>
/// It answers what the app asks at a connect, and it streams. It has no SD card and no settings. The analog inputs are
/// <see cref="DemoSignals.Volts"/>. The digital lines are <see cref="DemoSignals.IsHigh"/>, and a line that the app
/// drives reads back what the app wrote.
/// </remarks>
public static class SimulatedBoard
{
    /// <summary>What the board does. The next start of the stream uses it.</summary>
    /// <param name="IsScanLate">The scanned inputs have the value of the scan before, as the firmware reads them.</param>
    /// <param name="SameHz">All the inputs have one sine of this frequency, 1 V high around 2.5 V. Null: each has its own signal.</param>
    /// <param name="LostPercent">How many frames never come, each one by chance and alone, as on a weak WiFi link.</param>
    /// <param name="IsSilent">The link stays open, and nothing goes through it in either direction, as with a USB port without
    /// power. The outputs keep their levels. This one works at once.</param>
    /// <param name="HidesLevels">It never says which levels its digital lines have. It takes the commands for them.</param>
    /// <param name="EndsStream">A stream ends, as when another program stops it. The board still answers.</param>
    /// <param name="IsDemo">It has the name of the demo board, and it describes itself in a capability document. Without
    /// that document the app waits 3 seconds for it at a connect and at a start.</param>
    public sealed record Behaviour(bool IsScanLate = false, double? SameHz = null, double LostPercent = 0, bool IsDemo = false, bool IsSilent = false, bool HidesLevels = false, bool EndsStream = false);

    /// <summary>The highest rate of the demo board. The computer or the phone makes the samples and draws them too.</summary>
    public const int DemoMaximumHz = 1000;

    private const uint ClockHz = 50_000_000;

    /// <summary>The counter of a frame has 32 bits, and a pause longer than one turn of it looks shorter than it was. A
    /// turn takes 86 s at <see cref="ClockHz"/> and 5 days at this rate, so a recording shows how long the computer
    /// slept.</summary>
    private const uint DemoClockHz = 10_000;

    private const int Channels = 16;
    private const int Steps = 4095;
    private const float Range = 5;

    /// <summary>The inputs that one converter measures one after another, in that order. The other ones, AI4, AI8, AI10, AI12
    /// and AI14, have a converter each: NQ1BoardConfig.c and docs/ADC_HW_SEMANTICS.md of the firmware, v3.10.0.</summary>
    private static readonly int[] ScanOrder = [9, 11, 13, 15, 0, 1, 2, 3, 7, 6, 5];

    /// <summary>From the tick to the moment that the first scanned input is measured: 102 steps of 119 ns.</summary>
    private const double FirstScanSeconds = 12.143e-6;

    /// <summary>From one scanned input to the next one: 116 steps of 119 ns.</summary>
    private const double EachScanSeconds = 13.810e-6;

    /// <summary>Waits for one app after another. It ends when <paramref name="listener"/> stops.</summary>
    public static void Serve(TcpListener listener, Func<Behaviour> behaviour, Action<string> log)
    {
        while (true)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
            using (client)
            {
                client.NoDelay = true;
                log("connected");
                using (var link = new Link(client.GetStream(), behaviour, log)) { link.Serve(); }
                log("disconnected");
            }
        }
    }

    /// <summary>The moment that the value of <paramref name="channel"/> in the frame of <paramref name="tick"/> is from.</summary>
    private static double MeasuredAt(int channel, long tick, int rate, uint enabled, bool isScanLate)
    {
        var position = Array.IndexOf(ScanOrder, channel);
        if (!isScanLate || position < 0) { return tick / (double)rate; }
        // The frame is made before the scan of its tick is done, so it has the values of the scan before.
        var before = ScanOrder.Take(position).Count(c => (enabled >> c & 1) != 0);
        return (tick - 1) / (double)rate + FirstScanSeconds + before * EachScanSeconds;
    }

    /// <summary>One app that is connected.</summary>
    private sealed class Link(NetworkStream stream, Func<Behaviour> behaviour, Action<string> log) : IDisposable
    {
        private readonly Lock _sending = new();
        private readonly uint[] _written = new uint[2];
        private volatile uint _enabled;
        private volatile bool _hasDigital;
        private CancellationTokenSource? _run;

        public void Serve()
        {
            try
            {
                using var lines = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (lines.ReadLine() is { } line)
                {
                    var command = line.Trim();
                    if (behaviour().IsSilent) { continue; }
                    log($"{DateTime.Now:HH:mm:ss.fff} {command}");
                    Answer(command);
                }
            }
            catch (IOException)
            {
                // The app is gone.
            }
        }

        public void Dispose() => Stop();

        private void Answer(string command)
        {
            var parts = command.Split(' ', 2);
            switch (parts[0].ToUpperInvariant())
            {
                case "SYSTEM:ERROR?": Send("0,\"No error\"\r\n"u8.ToArray()); break;
                case "SYSTEM:ERROR:COUNT?": Send("0\r\n"u8.ToArray()); break;
                case "SYSTEM:SYSINFOPB?": Send(Framed(Status(behaviour().IsDemo))); break;
                // The app asks these before a start: does the board stream, and to which link? 1 is WiFi, as this link is.
                case "SYSTEM:STREAMDATA?" or "SYSTEM:STREAM:DATA?": Send(_run is null ? "0\r\n"u8.ToArray() : "1\r\n"u8.ToArray()); break;
                // Then it asks if the board is on. With no answer, the start waits, and the next one is refused.
                case "SYSTEM:POWER:STATE?": Send("1\r\n"u8.ToArray()); break;
                // Core asks all of it in one line at a connect: who the board is, if it streams, to which link, and if it uses the SD card.
                case var question when question.StartsWith("*IDN?;", StringComparison.Ordinal):
                    Send(Encoding.ASCII.GetBytes($"DAQiFi,Nq1,1,01-02;{(_run is null ? 0 : 1)};1;0\r\n"));
                    break;
                // Core puts this around its questions, to know which answer is the last one.
                case "*IDN?": Send("DAQiFi,Nq1,1,01-02\r\n"u8.ToArray()); break;
                case "SYSTEM:STREAM:INTERFACE?": Send("1\r\n"u8.ToArray()); break;
                case "ENABLE:VOLTAGE:DC" when parts.Length == 2 && uint.TryParse(parts[1], out var mask): _enabled = mask; break;
                case "DIO:PORT:ENABLE" when parts.Length == 2: _hasDigital = parts[1] == "1"; break;
                case "DIO:PORT:DIRECTION" when TryPin(parts, out var pin, out var isOutput): Write(0, pin, isOutput); break;
                case "DIO:PORT:STATE" when TryPin(parts, out var pin, out var isHigh): Write(1, pin, isHigh); break;
                // Core asks it when no stream runs. A line that the app drives reads back its level here too.
                case "DIO:PORT:STATE?" when !behaviour().HidesLevels: Send(Encoding.ASCII.GetBytes($"{Levels(0)}\r\n")); break;
                case "PWM:CHANNEL:ENABLE?" when behaviour().IsDemo: Send("0\r\n"u8.ToArray()); break;
                case "CONFIGURE:CAPABILITIES:APIVERSION?" when behaviour().IsDemo: Send("2\r\n"u8.ToArray()); break;
                case "CONFIGURE:CAPABILITIES:JSON?" when behaviour().IsDemo: Send(Encoding.ASCII.GetBytes(Capabilities() + "\r\n")); break;
                case "SYSTEM:STREAM:START?" when behaviour().IsDemo: Send("100\r\n"u8.ToArray()); break;
                case "SYSTEM:STARTSTREAMDATA" when parts.Length == 2 && int.TryParse(parts[1], out var rate) && rate > 0: Start(rate); break;
                case "SYSTEM:STOPSTREAMDATA": Stop(); break;
            }
        }

        /// <summary>Reads "3,1": the line and what it gets.</summary>
        private static bool TryPin(string[] parts, out int pin, out bool isOn)
        {
            (pin, isOn) = (0, false);
            if (parts.Length != 2 || parts[1].Split(',') is not [var line, var value]) { return false; }
            isOn = value.Trim() == "1";
            return int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out pin) && pin < Channels;
        }

        /// <summary>Row 0 has a bit for each line that the app drives, and row 1 has the level that it gave it.</summary>
        private void Write(int row, int pin, bool isOn)
        {
            if (isOn) { Interlocked.Or(ref _written[row], 1u << pin); }
            else { Interlocked.And(ref _written[row], ~(1u << pin)); }
        }

        private ByteString Lines(double seconds)
        {
            var lines = Levels(seconds);
            return ByteString.CopyFrom((byte)lines, (byte)(lines >> 8));
        }

        private uint Levels(double seconds)
        {
            var (driven, levels) = (Volatile.Read(ref _written[0]), Volatile.Read(ref _written[1]));
            var lines = levels & driven;
            for (var pin = 0; pin < Channels; pin++)
            {
                if ((driven >> pin & 1) == 0 && DemoSignals.IsHigh(pin, seconds)) { lines |= 1u << pin; }
            }

            return lines;
        }

        private void Start(int rate)
        {
            Stop();
            _run = new CancellationTokenSource();
            var stop = _run.Token;
            new Thread(() => Stream(rate, stop)) { IsBackground = true, Name = "simulated board" }.Start();
        }

        private void Stop()
        {
            _run?.Cancel();
            _run = null;
        }

        private void Stream(int rate, CancellationToken stop)
        {
            var clock = Stopwatch.StartNew();
            var sent = 0L;
            var how = behaviour();
            // The same frames go in each run.
            var chance = new Random(1);
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    if (behaviour().EndsStream)
                    {
                        Stop();
                        return;
                    }

                    using var frames = new MemoryStream();
                    var due = (long)(clock.Elapsed.TotalSeconds * rate);
                    for (sent = NextFrame(sent, due, rate); sent < due; sent++)
                    {
                        if (chance.NextDouble() * 100 < how.LostPercent) { continue; }
                        var frame = new DaqifiOutMessage { MsgTimeStamp = Stamp(sent, rate, how.IsDemo) };
                        var enabled = _enabled;
                        for (var channel = 0; channel < Channels; channel++)
                        {
                            if ((enabled >> channel & 1) == 0) { continue; }
                            frame.AnalogInData.Add(Counts(channel, MeasuredAt(channel, sent, rate, enabled, how.IsScanLate), how));
                        }

                        if (_hasDigital && !how.HidesLevels) { frame.DigitalData = Lines(sent / (double)rate); }
                        frame.WriteDelimitedTo(frames);
                    }

                    if (frames.Length > 0 && !behaviour().IsSilent) { Send(frames.ToArray()); }
                    Thread.Sleep(10);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The app is gone.
            }
        }

        private void Send(byte[] bytes)
        {
            lock (_sending) { stream.Write(bytes); }
        }
    }

    /// <summary>
    /// The frame to send after <paramref name="sent"/> frames, when <paramref name="due"/> are due. After a night of
    /// sleep of the computer millions are, and all of them at once would stop the app. A real board does not keep them.
    /// </summary>
    internal static long NextFrame(long sent, long due, int rate) => due - sent > 2L * rate ? due - 1 : sent;

    /// <summary>The counter of the frame <paramref name="tick"/>. It starts at 1 second.</summary>
    internal static uint Stamp(long tick, int rate, bool isDemo)
    {
        long clock = isDemo ? DemoClockHz : ClockHz;
        return (uint)(clock + tick * clock / rate);
    }

    private static int Counts(int channel, double seconds, Behaviour behaviour)
    {
        var volts = channel switch
        {
            _ when behaviour.SameHz is { } hz => 2.5 + Math.Sin(2 * Math.PI * hz * seconds),
            _ when behaviour.IsDemo => DemoSignals.DemoVolts(channel, seconds),
            _ => DemoSignals.Volts(channel, seconds),
        };
        return (int)Math.Clamp(Math.Round(volts / Range * Steps), 0, Steps);
    }

    internal static DaqifiOutMessage Status(bool isDemo)
    {
        var status = new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            // With this version the app does not look for an SD card over WiFi, and this board has none.
            DeviceFwRev = "3.9.1",
            DeviceSn = isDemo ? DemoBoard.Serial : 1,
            FriendlyDeviceName = isDemo ? DemoBoard.Name : "",
            TimestampFreq = isDemo ? DemoClockHz : ClockHz,
            AnalogInPortNum = Channels,
            AnalogInRes = Steps,
            DigitalPortNum = 16,
        };
        status.AnalogInCalM.AddRange(Enumerable.Repeat(1f, Channels));
        status.AnalogInCalB.AddRange(Enumerable.Repeat(0f, Channels));
        status.AnalogInPortRange.AddRange(Enumerable.Repeat(Range, Channels));
        status.AnalogInIntScaleM.AddRange(Enumerable.Repeat(1f, Channels));
        return status;
    }

    private static byte[] Framed(DaqifiOutMessage message)
    {
        using var bytes = new MemoryStream();
        message.WriteDelimitedTo(bytes);
        return bytes.ToArray();
    }

    /// <summary>The parts of the capability document of a Nyquist 1 that the app reads.</summary>
    private static string Capabilities()
    {
        var inputs = Enumerable.Range(0, Channels).Select(id =>
            $$"""{"id":{{id}},"kind":"analog-input","signal_type":"voltage","unit":"V","resolution_bits":12,"simultaneous":false,"differential":false,"ranges":[{"min":0,"max":5}]}""");
        var lines = Enumerable.Range(0, Channels).Select(id =>
            $$$"""{"id":{{{id}}},"kind":"digital-io","features":{"input":true,"output":true}}""");
        return $$$"""{"schema_version":2,"channels":[{{{string.Join(',', inputs.Concat(lines))}}}],"streaming":{"encodings":["pb"],"transports":["wifi"],"sample_rate_range_hz":{"min":1,"max":{{{DemoMaximumHz}}}},"current_max_rate_hz":{{{DemoMaximumHz}}}},"storage":{"sd_supported":false}}""";
    }
}
