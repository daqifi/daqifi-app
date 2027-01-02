using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Google.Protobuf;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A board that DAQiFi built for one customer, in software on a TCP port of this computer. It is not a
/// Nyquist and differs from all of them, and says so itself, as ADR 0004 of daqifi-core asks. Core has the same board in its tests.
/// </summary>
/// <remarks>
/// 20 analog inputs, two kinds of converter, a pressure sensor behind AI19, 8 digital pins of which 1 and
/// 2 do PWM, two analog outputs, and no SD card.
/// </remarks>
internal sealed class CustomBoard : IAsyncDisposable
{
    public const string PartNumber = "PumpRig1";

    /// <summary>The one code count in the status: the finer converter's.</summary>
    private const int FineCounts = 1 << 24;
    private const int CoarseCounts = 1 << 12;
    private const int InputCount = 20;
    private const int CoarseInput = 0;
    private const int PressureInput = 19;

    private readonly TcpListener _listener;
    private readonly Lock _sending = new();
    private readonly CancellationTokenSource _disposing = new();
    private readonly List<string> _commands = [];
    private readonly Task _serving;
    private uint _enabled;
    private CancellationTokenSource? _stream;

    /// <param name="address">Where the board listens, or null for this computer.</param>
    /// <param name="port">Its port, or 0 for a free one.</param>
    public CustomBoard(IPAddress? address = null, int port = 0)
    {
        _listener = new TcpListener(address ?? IPAddress.Loopback, port);
        _listener.Start();
        _serving = ServeAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public IReadOnlyList<string> Commands
    {
        get
        {
            lock (_commands)
            {
                return _commands.ToList();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _disposing.CancelAsync();
        _listener.Stop();
        await _serving;
        _disposing.Dispose();
    }

    private async Task ServeAsync()
    {
        try
        {
            using var client = await _listener.AcceptTcpClientAsync(_disposing.Token);
            var link = client.GetStream();
            using var reader = new StreamReader(link, Encoding.ASCII);
            while (await reader.ReadLineAsync(_disposing.Token) is { } line)
            {
                var command = line.Trim();
                lock (_commands)
                {
                    _commands.Add(command);
                }

                if (command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal))
                {
                    _stream?.Cancel();
                    _stream = CancellationTokenSource.CreateLinkedTokenSource(_disposing.Token);
                    var rate = int.Parse(command.Split(' ', 2)[1], CultureInfo.InvariantCulture);
                    _ = Task.Run(() => StreamAsync(link, rate, _stream.Token));
                }
                else if (command == "SYSTem:StopStreamData") { _stream?.Cancel(); }
                else if (Reply(command) is { } reply) { Send(link, reply); }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The test is over, or it closed the connection.
        }
    }

    private async Task StreamAsync(Stream link, int rate, CancellationToken stop)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            for (var sent = 0L; ; await Task.Delay(10, stop))
            {
                for (var due = (long)(clock.Elapsed.TotalSeconds * rate); sent < due; sent++) { Send(link, Framed(Frame(sent, rate))); }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The stream stopped, or the app is gone.
        }
    }

    private void Send(Stream link, byte[] bytes)
    {
        lock (_sending) { link.Write(bytes); }
    }

    private byte[]? Reply(string command)
    {
        var parts = command.Split(' ', 2);
        switch (parts[0])
        {
            case "SYSTem:SYSInfoPB?":
                return Framed(Status());
            case "ENAble:VOLTage:DC":
                _enabled = uint.Parse(parts[1], CultureInfo.InvariantCulture);
                return null;
            default:
                var text = command switch
                {
                    "*IDN?" => $"DAQiFi,{PartNumber},000000000000004D,3.10.1",
                    // Who the board is, if it streams, to which link, and if it uses the SD card.
                    _ when command.StartsWith("*IDN?;", StringComparison.Ordinal) =>
                        $"DAQiFi,{PartNumber},000000000000004D,3.10.1;0;1;0",
                    "SYSTem:StreamData?" => "0",
                    "SYSTem:ECHO?" => "-1",
                    "SYSTem:ERRor?" => "0,\"No error\"",
                    "CONFigure:CAPabilities:APIVersion?" => "2",
                    "CONFigure:CAPabilities:JSON?" => Document,
                    "SYSTem:STReam:START?" => "100",
                    _ when command.StartsWith("PWM:CHannel:ENable? ", StringComparison.Ordinal) => "0",
                    _ => null,
                };
                return text is null ? null : Encoding.ASCII.GetBytes(text + "\r\n");
        }
    }

    private static byte[] Framed(DaqifiOutMessage message)
    {
        using var bytes = new MemoryStream();
        message.WriteDelimitedTo(bytes);
        return bytes.ToArray();
    }

    private static DaqifiOutMessage Status()
    {
        var status = new DaqifiOutMessage
        {
            DevicePn = PartNumber,
            DeviceSn = 77,
            DeviceFwRev = "3.10.1",
            DeviceHwRev = "1.0.0",
            TimestampFreq = 50_000_000,
            AnalogInPortNum = InputCount,
            AnalogInRes = FineCounts,
            DigitalPortNum = 8,
        };
        for (var input = 0; input < InputCount; input++)
        {
            status.AnalogInCalM.Add(1f);
            status.AnalogInCalB.Add(0f);
            status.AnalogInPortRange.Add(5f);

            // One code count for the whole board: the coarse converter's ratio goes here.
            status.AnalogInIntScaleM.Add(input == CoarseInput ? FineCounts / CoarseCounts : 1f);
        }

        return status;
    }

    /// <summary>The same slow wave on every input: 1 V high around 2.5 V, 5 seconds long.</summary>
    private DaqifiOutMessage Frame(long number, int rate)
    {
        var part = 0.5 + 0.2 * Math.Sin(2 * Math.PI * number / rate / 5);
        var frame = new DaqifiOutMessage { MsgTimeStamp = (uint)(1 + number * 50_000_000 / rate) };
        for (var input = 0; input < InputCount; input++)
        {
            if ((_enabled >> input & 1) != 0)
            {
                frame.AnalogInData.Add((int)((input == CoarseInput ? CoarseCounts : FineCounts) * part));
            }
        }

        return frame;
    }

    public static string Document { get; } =
        """{"schema_version":2,"identity":{"vendor":"DAQiFi","model":"Custom","product_name":"Pump rig","variant":"PumpRig1","firmware_rev":"3.10.1"},"channels":["""
        + string.Join(',', Enumerable.Range(0, InputCount).Select(Input)
            .Concat(Enumerable.Range(0, 2).Select(output =>
                $$"""{"id":{{output}},"kind":"analog-output","name":"Valve {{output + 1}}","unit":"V","resolution_bits":12,"ranges":[{"min":0,"max":5}]}"""))
            .Concat(Enumerable.Range(0, 8).Select(pin =>
                $$$"""{"id":{{{pin}}},"kind":"digital-io","features":{{{{(pin is 1 or 2 ? "\"pwm\":{\"min_freq_hz\":6,\"max_freq_hz\":50000}" : "")}}}}}""")))
        + """],"streaming":{"sample_rate_range_hz":{"min":1,"max":5000}},"storage":{"sd_supported":false},"transports":{"usb":{"supported":true},"wifi":{"supported":true}}}""";

    private static string Input(int input) =>
        $$"""{"id":{{input}},"kind":"analog-input","signal_type":"voltage","unit":"V","resolution_bits":{{(input == CoarseInput ? 12 : 24)}},"ranges":[{"min":0,"max":5}]{{(input == PressureInput ? ",\"name\":\"Pump pressure\",\"sensor\":{\"quantity\":\"pressure\",\"unit\":\"psi\",\"slope\":25,\"intercept\":-12.5}" : "")}}}""";
}
