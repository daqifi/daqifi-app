using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Google.Protobuf;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// An <see cref="IStreamTransport"/> that answers each command line written to it, so a test can
/// run a wrapper's real <c>Connect()</c> — Core's real <c>InitializeAsync</c> included — with no
/// board.
/// </summary>
/// <remarks>
/// <see cref="CapturingTransport"/> never answers. That is right for a test that only reads the
/// wire, and it is why no test reached <c>InitializeAsync</c> over a transport before #669. Here the
/// reply function gets each command as the device sees it (one line, trimmed) and returns the bytes
/// the device sends back, or <c>null</c> for no answer. <see cref="Board"/> scripts the connect
/// conversation of a board. The transport is its own stream. A read returns nothing when no answer comes in
/// time, and at once after disposal or a new connect: the read of the old connection must not take an
/// answer that belongs to the new one.
/// </remarks>
internal sealed class ScriptedReplyTransport(Func<string, byte[]?> reply) : Stream, IStreamTransport
{
    /// <summary>
    /// How long a read waits on a line without data, as with Core's serial and TCP transports. A connect
    /// waits for such an empty read to know that the board does not stream, for 2 seconds at most.
    /// </summary>
    internal static readonly TimeSpan IdleRead = TimeSpan.FromMilliseconds(50);

    private readonly object _gate = new();
    private readonly StringBuilder _line = new();
    private readonly List<string> _commands = [];
    private readonly Queue<byte> _answers = new();
    private bool _closed;
    private int _connection;
    private bool _failsWrites;
    private volatile Task<int>? _asyncRead;

    /// <summary>
    /// The question of a connect whether the board streams. Core asks four things in one line, and gets
    /// one line back.
    /// </summary>
    public static bool IsConnectQuestion(string command) => command.StartsWith("*IDN?;", StringComparison.Ordinal);

    /// <summary>The answer to <see cref="IsConnectQuestion"/>.</summary>
    /// <param name="streamsTo">Where the stream goes: 0 USB, 1 WiFi, 2 SD card, 3 USB with the SD card. Null for no stream.</param>
    /// <param name="serial">The serial number that the board says. 0, which Core takes for none, is a board that does not say it.</param>
    public static string ConnectAnswer(string? streamsTo, ulong serial = 0) =>
        $"DAQiFi,Nq1,{(serial == 0 ? "0" : serial.ToString("X16"))},01-02;{(streamsTo is null ? 0 : 1)};{streamsTo ?? "0"};{(streamsTo is "2" or "3" ? 1 : 0)}";

    /// <summary>The answer to <c>*IDN?</c>. Core puts that question around others, to know which answer is the last.</summary>
    public const string Identification = "DAQiFi,Nq1,7B,01-02";

    /// <summary>
    /// A board that is on, does not stream, has an empty error queue, and answers a status request with
    /// <paramref name="status"/>, or does not answer it when <paramref name="status"/> is null.
    /// </summary>
    public static ScriptedReplyTransport Board(DaqifiOutMessage? status)
    {
        var errorQuery = ScpiMessageProducer.GetSystemError.Data.Trim();
        var errorCountQuery = ScpiMessageProducer.GetSystemErrorCount.Data.Trim();
        var statusQuery = ScpiMessageProducer.GetDeviceInfo.Data.Trim();
        return new ScriptedReplyTransport(command =>
            command == errorQuery ? Encoding.ASCII.GetBytes("0,\"No error\"\r\n")
            : IsConnectQuestion(command) ? Encoding.ASCII.GetBytes(ConnectAnswer(null) + "\r\n")
            : command == "*IDN?" ? Encoding.ASCII.GetBytes(Identification + "\r\n")
            : command == "SYSTem:StreamData?" ? Encoding.ASCII.GetBytes("0\r\n")
            : command == "SYSTem:POWer:STATe?" ? Encoding.ASCII.GetBytes("1\r\n")
            : command == errorCountQuery ? Encoding.ASCII.GetBytes("0\r\n")
            : command == statusQuery && status != null ? Delimited(status)
            : null);
    }

    /// <summary>What this transport answers to <paramref name="command"/>, so a test can extend a script.</summary>
    public byte[]? ReplyFor(string command) => reply(command);

    /// <summary>Every command line written so far, in order.</summary>
    public IReadOnlyList<string> Commands
    {
        get { lock (_gate) { return _commands.ToArray(); } }
    }

    /// <summary>
    /// Sends <paramref name="bytes"/> from the board now, outside any command. A test that holds
    /// back the answer to a command (its reply function returns <c>null</c>) gives it here later.
    /// </summary>
    public void Answer(byte[] bytes)
    {
        lock (_gate)
        {
            foreach (var b in bytes)
            {
                _answers.Enqueue(b);
            }

            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>When true, the board refuses a reboot, with <c>-200</c> in its error queue.</summary>
    public bool RefusesReboot { get; set; }

    private bool _restarting;
    private bool _refusedReboot;

    /// <summary>A board that restarts says so, and then answers nothing on this connection.</summary>
    private byte[]? ReplyUnlessItRestarts(string command)
    {
        if (_restarting) { return null; }
        if (command == ScpiMessageProducer.RebootDevice.Data.Trim())
        {
            (_restarting, _refusedReboot) = (!RefusesReboot, RefusesReboot);
            return RefusesReboot ? null : "System reset initiated\r\n"u8.ToArray();
        }

        if (_refusedReboot && command == ScpiMessageProducer.GetSystemError.Data.Trim())
        {
            _refusedReboot = false;
            return "-200,\"Execution error\"\r\n"u8.ToArray();
        }

        return reply(command);
    }

    /// <summary>
    /// When true, each write fails as it does once the USB cable is out. The link still reads as
    /// connected, because a transport sees an unplug later than the write does.
    /// </summary>
    public bool FailsWrites { get => Volatile.Read(ref _failsWrites); set => Volatile.Write(ref _failsWrites, value); }

    /// <summary>
    /// What the board sends each few milliseconds while a read finds no answer, or null for nothing. The read makes
    /// it itself, so there is no gap when the thread pool is busy, as there is with a task that sends frames.
    /// </summary>
    public Func<byte[]?>? BetweenAnswers { get; set; }

    public Stream Stream => this;

    public bool IsConnected { get; private set; }

    /// <summary>
    /// Names this link. Each instance is its own link by default, so wrappers of different scripted
    /// links never share a pending release (#890).
    /// </summary>
    public string ConnectionInfo { get; } = "scripted-reply-transport-" + Guid.NewGuid().ToString("N");

    public event EventHandler<TransportStatusEventArgs>? StatusChanged;

    // False, as Core 1.x read every transport that was not its own serial one: the tests
    // written against it expect a network link. Core 2.0 asks the transport.
    public bool IsUsbConnection { get; init; }

    public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Connect();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs when Core or a wrapper asks the link to disconnect, before it does. A test sets it to
    /// make that slow, as closing a dead port can be (#890).
    /// </summary>
    public Func<Task>? OnDisconnectAsync { get; set; }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (OnDisconnectAsync is { } hook)
        {
            await hook().ConfigureAwait(false);
        }

        Disconnect();
    }

    public void Connect() => SetConnected(true);

    public void Disconnect() => SetConnected(false);

    /// <summary>
    /// The link is down, and nothing says so yet: Core's TCP transport reads as not connected a moment before it
    /// raises <see cref="StatusChanged"/>, so the device still reads as connected.
    /// </summary>
    public void DropBeforeTheStatus() => IsConnected = false;

    /// <summary>
    /// The newest asynchronous read, or null before the first one. Core's SD download reads this
    /// way; its message reader uses <see cref="Read"/>. Once it has started, only an answer or
    /// disposal completes it: it does not observe its token, as a serial read does not.
    /// </summary>
    public Task<int>? AsyncRead => _asyncRead;

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        _asyncRead = Task.Run(() => Read(buffer, offset, count, Timeout.InfiniteTimeSpan), CancellationToken.None);

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer, offset, count, IdleRead);

    private int Read(byte[] buffer, int offset, int count, TimeSpan idle)
    {
        lock (_gate)
        {
            var connection = _connection;
            while (_answers.Count == 0 && !_closed && connection == _connection)
            {
                if (BetweenAnswers?.Invoke() is not { } frame)
                {
                    if (!Monitor.Wait(_gate, idle)) { return 0; }
                }
                else if (!Monitor.Wait(_gate, 5))
                {
                    foreach (var b in frame) { _answers.Enqueue(b); }
                }
            }

            if (connection != _connection)
            {
                return 0;
            }

            var read = 0;
            while (read < count && _answers.Count > 0)
            {
                buffer[offset + read++] = _answers.Dequeue();
            }

            return read;
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (FailsWrites)
        {
            throw new IOException("The cable is out.");
        }

        lock (_gate)
        {
            foreach (var b in buffer.AsSpan(offset, count))
            {
                if (b != (byte)'\n')
                {
                    _line.Append((char)b);
                    continue;
                }

                var command = _line.ToString().Trim();
                _line.Clear();
                _commands.Add(command);
                foreach (var answer in ReplyUnlessItRestarts(command) ?? [])
                {
                    _answers.Enqueue(answer);
                }

                Monitor.PulseAll(_gate);
            }
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Disconnect();
            lock (_gate)
            {
                _closed = true;
                Monitor.PulseAll(_gate);
            }
        }

        base.Dispose(disposing);
    }

    private void SetConnected(bool connected)
    {
        if (IsConnected == connected)
        {
            return;
        }

        IsConnected = connected;
        if (connected)
        {
            lock (_gate)
            {
                _connection++;
                _restarting = false;
                Monitor.PulseAll(_gate);
            }
        }

        StatusChanged?.Invoke(this, new TransportStatusEventArgs(connected, ConnectionInfo));
    }

    /// <summary>A protobuf message with its length prefix, as the firmware frames it.</summary>
    private static byte[] Delimited(IMessage message)
    {
        using var buffer = new MemoryStream();
        message.WriteDelimitedTo(buffer);
        return buffer.ToArray();
    }
}
