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
    private const uint ClockHz = 50_000_000;
    private const int Channels = 16;
    private const int Steps = 4095;
    private const float Range = 5;

    public static int Run(string port)
    {
        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 65535)
        {
            Console.WriteLine("--board needs a TCP port, for example 9760");
            return 2;
        }

        using var listener = new TcpListener(IPAddress.Loopback, number);
        try { listener.Start(); }
        catch (SocketException ex)
        {
            Console.WriteLine($"cannot use port {number}: {ex.Message}");
            return 2;
        }

        Console.WriteLine($"a simulated board is at 127.0.0.1:{number}. Ctrl+C stops it.");
        while (true)
        {
            using var client = listener.AcceptTcpClient();
            client.NoDelay = true;
            Console.WriteLine("connected");
            using (var link = new Link(client.GetStream())) { link.Serve(); }
            Console.WriteLine("disconnected");
        }
    }

    /// <summary>One app that is connected.</summary>
    private sealed class Link(NetworkStream stream) : IDisposable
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
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {command}");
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
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var frames = new MemoryStream();
                    for (var due = (long)(clock.Elapsed.TotalSeconds * rate); sent < due; sent++)
                    {
                        var frame = new DaqifiOutMessage { MsgTimeStamp = (uint)(ClockHz + sent * ClockHz / rate) };
                        for (var channel = 0; channel < Channels; channel++)
                        {
                            if ((_enabled >> channel & 1) != 0) { frame.AnalogInData.Add(Counts(channel, sent / (double)rate)); }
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

    private static int Counts(int channel, double seconds)
    {
        var volts = channel switch
        {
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
