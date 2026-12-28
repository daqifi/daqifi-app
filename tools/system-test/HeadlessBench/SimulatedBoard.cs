using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Google.Protobuf;

/// <summary>
/// <c>--board &lt;port&gt;</c>: a Nyquist 1 in software, on a TCP port of this computer. The real app connects to it
/// with "connect by IP" and address 127.0.0.1, also from the iOS simulator. An Android device needs
/// <c>adb reverse tcp:9760 tcp:9760</c>. So the app that people get can be tried with its real link, its real
/// decoding and known signals, and without a board. Only this computer can reach the port.
/// </summary>
/// <remarks>
/// It answers what the app asks at a connect, and it streams. It has no SD card, no settings and no capability
/// document, so the app waits 3 seconds for that document at a connect and at a start. AI0 to AI3 are the signals of
/// <see cref="HeadlessBench.LookValue"/>, AI4 is at 3 V for 1 second in each 10 seconds and at 1 V in the others, and
/// each one after that is a sine with a frequency of its number in Hz.
/// </remarks>
internal static class SimulatedBoard
{
    /// <summary>What the board does. The next start of the stream uses it.</summary>
    /// <param name="IsScanLate">The scanned inputs have the value of the scan before, as the firmware reads them.</param>
    /// <param name="SameHz">All the inputs have one sine of this frequency, 1 V high around 2.5 V. Null: each has its own signal.</param>
    /// <param name="LostPercent">How many frames never come, each one by chance and alone, as on a weak WiFi link.</param>
    internal sealed record Behaviour(bool IsScanLate = false, double? SameHz = null, double LostPercent = 0);

    private const uint ClockHz = 50_000_000;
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

    public static int Run(string port, string[] options)
    {
        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 65535)
        {
            Console.WriteLine("--board needs a TCP port, for example 9760");
            return 2;
        }

        if (Read(options) is not { } behaviour) { return 2; }

        using var listener = new TcpListener(IPAddress.Loopback, number);
        try { listener.Start(); }
        catch (SocketException ex)
        {
            Console.WriteLine($"cannot use port {number}: {ex.Message}");
            return 2;
        }

        Console.WriteLine($"a simulated board is at 127.0.0.1:{number}. Ctrl+C stops it.");
        Serve(listener, () => behaviour, Console.WriteLine);
        return 0;
    }

    /// <summary>Waits for one app after another. It ends when <paramref name="listener"/> stops.</summary>
    internal static void Serve(TcpListener listener, Func<Behaviour> behaviour, Action<string> log)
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

    private static Behaviour? Read(string[] options)
    {
        var behaviour = new Behaviour();
        for (var i = 0; i < options.Length; i++)
        {
            switch (options[i])
            {
                case "--scan-late": behaviour = behaviour with { IsScanLate = true }; break;
                case "--same" when TryNumber(options, ++i, out var hz) && hz > 0: behaviour = behaviour with { SameHz = hz }; break;
                case "--lose" when TryNumber(options, ++i, out var percent) && percent is >= 0 and <= 100: behaviour = behaviour with { LostPercent = percent }; break;
                default:
                    Console.WriteLine("after the port, --board knows: --scan-late, --same <Hz>, --lose <percent>");
                    return null;
            }
        }

        return behaviour;
    }

    private static bool TryNumber(string[] options, int index, out double number)
    {
        number = 0;
        return index < options.Length && double.TryParse(options[index], NumberStyles.Float, CultureInfo.InvariantCulture, out number);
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
        private volatile uint _enabled;
        private CancellationTokenSource? _run;

        public void Serve()
        {
            try
            {
                using var lines = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (lines.ReadLine() is { } line)
                {
                    var command = line.Trim();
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
                case "SYSTEM:SYSINFOPB?": Send(Framed(Status())); break;
                // The app asks these before a start: does the board stream, and to which link? 1 is WiFi, as this link is.
                case "SYSTEM:STREAMDATA?" or "SYSTEM:STREAM:DATA?": Send(_run is null ? "0\r\n"u8.ToArray() : "1\r\n"u8.ToArray()); break;
                // Then it asks if the board is on. With no answer, the start waits, and the next one is refused.
                case "SYSTEM:POWER:STATE?": Send("1\r\n"u8.ToArray()); break;
                // Core asks all of it in one line at a connect: who the board is, if it streams, to which link, and if it uses the SD card.
                case var question when question.StartsWith("*IDN?;", StringComparison.Ordinal):
                    Send(Encoding.ASCII.GetBytes($"DAQiFi,Nq1,1,01-02;{(_run is null ? 0 : 1)};1;0\r\n"));
                    break;
                case "SYSTEM:STREAM:INTERFACE?": Send("1\r\n"u8.ToArray()); break;
                case "ENABLE:VOLTAGE:DC" when parts.Length == 2 && uint.TryParse(parts[1], out var mask): _enabled = mask; break;
                case "SYSTEM:STARTSTREAMDATA" when parts.Length == 2 && int.TryParse(parts[1], out var rate) && rate > 0: Start(rate); break;
                case "SYSTEM:STOPSTREAMDATA": Stop(); break;
            }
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
                    using var frames = new MemoryStream();
                    for (var due = (long)(clock.Elapsed.TotalSeconds * rate); sent < due; sent++)
                    {
                        if (chance.NextDouble() * 100 < how.LostPercent) { continue; }
                        var frame = new DaqifiOutMessage { MsgTimeStamp = (uint)(ClockHz + sent * ClockHz / rate) };
                        var enabled = _enabled;
                        for (var channel = 0; channel < Channels; channel++)
                        {
                            if ((enabled >> channel & 1) == 0) { continue; }
                            frame.AnalogInData.Add(Counts(channel, MeasuredAt(channel, sent, rate, enabled, how.IsScanLate), how.SameHz));
                        }

                        frame.WriteDelimitedTo(frames);
                    }

                    if (frames.Length > 0) { Send(frames.ToArray()); }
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

    private static int Counts(int channel, double seconds, double? sameHz)
    {
        var volts = channel switch
        {
            _ when sameHz is { } hz => 2.5 + Math.Sin(2 * Math.PI * hz * seconds),
            < 4 => HeadlessBench.LookValue(channel, seconds),
            4 => seconds % 10 < 1 ? 3 : 1,
            _ => 2.5 + Math.Sin(2 * Math.PI * channel * seconds),
        };
        return (int)Math.Clamp(Math.Round(volts / Range * Steps), 0, Steps);
    }

    private static DaqifiOutMessage Status()
    {
        var status = new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            DeviceFwRev = "3.9.1",
            DeviceSn = 1,
            TimestampFreq = ClockHz,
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
}
