using System.Net;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Google.Protobuf;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;
using WifiStreamingDevice = Daqifi.Desktop.Device.WiFiDevice.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A scripted board that can stream for another program, and the app's device on one of its links. The
/// device runs its real <c>Connect()</c>.
/// </summary>
internal sealed class BoardInUse : IDisposable
{
    private static readonly string StopCommand = ScpiMessageProducer.StopStreaming.Data.Trim();

    private readonly CancellationTokenSource _end = new();
    private volatile string? _streamsTo;

    /// <param name="link">The link of the app.</param>
    /// <param name="streamsTo">
    /// Where the stream of the board goes: 0 USB, 1 WiFi, 2 SD card, 3 USB with the SD card. Null for no stream.
    /// </param>
    public BoardInUse(ConnectionType link, string? streamsTo, ulong serial = 123)
    {
        _streamsTo = streamsTo;
        var free = ScriptedReplyTransport.Board(new DaqifiOutMessage
        {
            DevicePn = "Nq1", DeviceSn = serial, DeviceFwRev = "3.4.0", AnalogInPortNum = 8, AnalogInRes = 4095, DigitalPortNum = 2,
        });
        Transport = new ScriptedReplyTransport(command =>
        {
            if (command == StopCommand) { _streamsTo = null; }
            if (!ScriptedReplyTransport.IsConnectQuestion(command)) { return free.ReplyFor(command); }
            OnAsked?.Invoke();
            return IsMute ? null
                : Line(IsOld ? "DAQiFi,Nq1,7B,01-02;1;**ERROR: -113, \"Undefined header\"" : ScriptedReplyTransport.ConnectAnswer(_streamsTo, SaysItsSerial ? serial : 0));
        })
        {
            IsUsbConnection = link == ConnectionType.Usb,
        };
        Device = link == ConnectionType.Usb
            ? new SerialStreamingDevice("COM-TEST-IN-USE") { CreateTransport = _ => Transport, FindOtherPortHolders = _ => [] }
            : new WifiDevice(Transport);
        Device.AskToTakeOver = (question, linkLost) =>
        {
            Questions.Add(question.Use);
            return OnQuestion(linkLost);
        };
    }

    public ScriptedReplyTransport Transport { get; }

    public AbstractStreamingDevice Device { get; }

    /// <summary>Each question that the user got.</summary>
    public List<OtherProgramUse> Questions { get; } = [];

    /// <summary>Runs when the board got the question of a connect, before its answer: what occurs while the answer is late.</summary>
    public Action? OnAsked { get; set; }

    /// <summary>What the user does with a question. CANCEL by default.</summary>
    public Func<CancellationToken, Task<bool>> OnQuestion { get; set; } = _ => Task.FromResult(false);

    /// <summary>Another program changes what the board does.</summary>
    public string? StreamsTo { get => _streamsTo; set => _streamsTo = value; }

    /// <summary>The board answers no question about its stream.</summary>
    public bool IsMute { get; set; }

    /// <summary>The answer to the question of a connect has the serial number, as with firmware 3.5.0 and later.</summary>
    public bool SaysItsSerial { get; init; }

    /// <summary>The firmware streams, but it does not know the question where to.</summary>
    public bool IsOld { get; init; }

    /// <summary>The commands that can change the board. The others only ask.</summary>
    public IEnumerable<string> Changes => Transport.Commands.Where(command => !command.EndsWith('?'));

    /// <summary>The board sends <paramref name="data"/> on the link of the app, again and again, until its stream ends.</summary>
    public Task Pour(byte[] data, int everyMs = 20) => Task.Run(async () =>
    {
        while (_streamsTo is not null && !_end.IsCancellationRequested)
        {
            Transport.Answer(data);
            await Task.Delay(everyMs);
        }
    });

    public static byte[] Frame()
    {
        using var buffer = new MemoryStream();
        new DaqifiOutMessage { MsgTimeStamp = 10, AnalogInData = { 2571 } }.WriteDelimitedTo(buffer);
        return buffer.ToArray();
    }

    public static byte[] Line(string text) => Encoding.ASCII.GetBytes(text + "\r\n");

    public void Dispose()
    {
        _end.Cancel();
        Device.Disconnect();
        Transport.Dispose();
    }

    /// <summary>The WiFi device of the app over the scripted board instead of a socket.</summary>
    private sealed class WifiDevice(ScriptedReplyTransport transport) : WifiStreamingDevice(IPAddress.Loopback, 9760, "Nq1")
    {
        protected override CoreStreamingDevice CreateCoreDevice()
        {
            CoreDevice = new CoreStreamingDevice(Name, transport);
            CoreDevice.Connect();
            return CoreDevice;
        }
    }
}
