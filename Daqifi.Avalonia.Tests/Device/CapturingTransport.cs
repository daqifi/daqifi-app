using System.Diagnostics;
using System.Text;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// An <see cref="IStreamTransport"/> that is always willing to connect and records everything
/// written to it. Reads park until disposal, so Core's consumer thread sits idle instead of
/// spinning on an end-of-stream it would otherwise hit immediately.
/// </summary>
/// <remarks>
/// Shared rather than duplicated: it lets a test drive a real <c>DaqifiStreamingDevice</c> through
/// the app's own device wrapper and then read what actually reached the wire. Two suites want that
/// — <see cref="AbstractStreamingDeviceChannelAdoptionTests"/> for the channel-set commands
/// connect sends, and <see cref="CurrentRateCapEnforcementTests"/> for the rate the start command
/// carries.
/// </remarks>
internal sealed class CapturingTransport : IStreamTransport
{
    private readonly CapturingStream _stream;

    /// <summary>
    /// A transport that records, and answers <c>SYSTem:StreamData?</c> with <c>0</c>, as a board that
    /// does not stream: each live start asks this first. Core's question on a new connection gets the
    /// same answer. It answers that it is on, except as <see cref="StandbyAnswers"/> says, and it says who it
    /// is: Core sends <c>*IDN?</c> before a question whose answer is a number. It answers that it does not know the
    /// capability document: each start asks for it, and with no answer Core waits more than 3 s of the 5 s that
    /// the app gives a start. With <paramref name="answersErrorQueue"/>,
    /// it also answers each <c>SYSTem:ERRor?</c> with <c>0,"No error"</c>: Core empties the error queue before
    /// some commands (an SD log start, for one), and it fails the command when no answer comes.
    /// With <paramref name="entersWifiBridge"/> as well, it goes quiet as a board does in the WiFi
    /// bridge: from a <c>LAN:APPLY</c> sent after <c>LAN:FWUpdate</c>, until the transparent-mode
    /// exit. Core 2.1.0 confirms the bridge by that silence (daqifi-core#879).
    /// </summary>
    public CapturingTransport(bool answersErrorQueue = false, bool entersWifiBridge = false)
    {
        _stream = new CapturingStream(answersErrorQueue, entersWifiBridge);
    }

    public Stream Stream => _stream;

    /// <inheritdoc cref="CapturingStream.StandbyAnswers"/>
    public int StandbyAnswers { set => _stream.StandbyAnswers = value; }

    /// <inheritdoc cref="CapturingStream.RefusedStarts"/>
    public int RefusedStarts { set => _stream.RefusedStarts = value; }

    /// <inheritdoc cref="CapturingStream.RefusesNames"/>
    public bool RefusesNames { set => _stream.RefusesNames = value; }

    /// <inheritdoc cref="CapturingStream.DeviceLog"/>
    public string? DeviceLog { set => _stream.DeviceLog = value; }

    public bool IsConnected { get; private set; }

    public string ConnectionInfo => "capturing-transport";

    public event EventHandler<TransportStatusEventArgs>? StatusChanged;

    public string SentText => _stream.WrittenText;

    public void ClearSent() => _stream.ClearWritten();

    /// <summary>Cancelled when <c>LAN:APPLY</c> is on the wire. As a device's
    /// <c>NetworkRestartWaitEnd</c>, it lets an apply end without the 2 s wait.</summary>
    public CancellationToken LanApplySent => _stream.LanApplySent;

    /// <summary>Ends the parked read without reporting a transport-level disconnect.</summary>
    public void CloseStream() => _stream.Dispose();

    /// <summary>
    /// Polls for <paramref name="fragment"/> appearing on the wire. Core's producer flushes on
    /// its own thread, so the write is not visible the instant the send call returns.
    /// </summary>
    public bool WaitForSentText(string fragment, TimeSpan timeout)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            if (_stream.WrittenText.Contains(fragment, StringComparison.Ordinal))
            {
                return true;
            }

            Thread.Sleep(10);
        }

        return _stream.WrittenText.Contains(fragment, StringComparison.Ordinal);
    }

    // False, as Core 1.x read every transport that was not its own serial one: the tests
    // written against it expect a network link. Core 2.0 asks the transport.
    public bool IsUsbConnection { get; init; }

    public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Connect();
        return Task.CompletedTask;
    }

    /// <summary>Runs first when Core closes the link, so a test can hold the close, as a serial port can.</summary>
    public Action? BeforeClose { get; set; }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        BeforeClose?.Invoke();
        Disconnect();
        return Task.CompletedTask;
    }

    public void Connect()
    {
        if (IsConnected)
        {
            return;
        }

        IsConnected = true;
        StatusChanged?.Invoke(this, new TransportStatusEventArgs(true, ConnectionInfo));
    }

    public void Disconnect()
    {
        if (!IsConnected)
        {
            return;
        }

        IsConnected = false;
        StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
    }

    public void Dispose()
    {
        Disconnect();
        _stream.Dispose();
    }
}

/// <summary>
/// Write-capturing, read-parking stream. Not a loopback: nothing written is ever read back. Only the
/// answers that <see cref="CapturingTransport"/> describes can be read.
/// </summary>
internal sealed class CapturingStream(bool answersErrorQueue = false, bool entersWifiBridge = false) : Stream
{
    private static readonly byte[] ErrorQuery = Command(ScpiMessageProducer.GetSystemError.Data);
    private static readonly byte[] IdentityQuery = Command(ScpiMessageProducer.GetDeviceIdentity.Data);
    private static readonly byte[] StreamQuery = Command("SYSTem:StreamData?");
    private static readonly byte[] PowerQuery = Command("SYSTem:POWer:STATe?");
    private static readonly byte[] CapabilitiesQuery = Command(ScpiMessageProducer.GetCapabilitiesJson.Data);
    private static readonly byte[] LogQuery = Command(ScpiMessageProducer.GetSystemLog.Data);
    private static readonly byte[] Reboot = Command(ScpiMessageProducer.RebootDevice.Data);
    private static readonly byte[] BridgeRequest = Command(ScpiMessageProducer.SetLanFirmwareUpdateMode.Data);
    private static readonly byte[] LanApply = Command(ScpiMessageProducer.ApplyNetworkLan.Data);
    private static readonly byte[] BridgeExit = Command(ScpiMessageProducer.SetUsbTransparencyMode(false).Data);
    private static readonly byte[] NoError = Encoding.ASCII.GetBytes("0,\"No error\"\r\n");

    private readonly Lock _gate = new();
    private readonly ManualResetEventSlim _closed = new(false);
    private readonly MemoryStream _written = new();
    private readonly SemaphoreSlim _answerReady = new(0);
    private readonly Queue<byte> _answers = new();
    private readonly CancellationTokenSource _lanApplySent = new();
    private bool _bridgeRequested;
    private bool _inBridge;
    private bool _hasError;
    private bool _restarting;

    private static byte[] Command(string data) => Encoding.ASCII.GetBytes(data.Trim());

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public CancellationToken LanApplySent => _lanApplySent.Token;

    /// <summary>How many more times the board answers that it is in standby, before it answers that it is on.</summary>
    public int StandbyAnswers { private get; set; }

    /// <summary>How many more starts the board refuses, with <c>-200</c> in its error queue.</summary>
    public int RefusedStarts { private get; set; }

    /// <summary>Whether the board refuses a new name, with <c>-200</c> in its error queue.</summary>
    public bool RefusesNames { private get; set; }

    /// <summary>What the board answers to <c>SYSTem:LOG?</c>, one entry on a line. Null: no answer.</summary>
    public string? DeviceLog { private get; set; }

    public string WrittenText
    {
        get
        {
            lock (_gate)
            {
                return Encoding.ASCII.GetString(_written.ToArray());
            }
        }
    }

    public void ClearWritten()
    {
        lock (_gate)
        {
            _written.SetLength(0);
        }
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count), ScriptedReplyTransport.IdleRead, CancellationToken.None);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return await Task.Run(() => Read(buffer.Span, Timeout.InfiniteTimeSpan, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    // Park until an answer is queued, the stream is closed or the read times out. Returning 0
    // straight away would spin Core's consumer thread flat out for the life of the test.
    private int Read(Span<byte> buffer, TimeSpan idle, CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_answers.Count > 0)
                {
                    var n = 0;
                    while (n < buffer.Length && _answers.Count > 0)
                    {
                        buffer[n++] = _answers.Dequeue();
                    }

                    return n;
                }
            }

            if (_closed.IsSet)
            {
                return 0;
            }

            if (WaitHandle.WaitAny(
                    [_closed.WaitHandle, _answerReady.AvailableWaitHandle, cancellationToken.WaitHandle], idle) ==
                WaitHandle.WaitTimeout)
            {
                return 0;
            }

            cancellationToken.ThrowIfCancellationRequested();
            _answerReady.Wait(0);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            _written.Write(buffer, offset, count);
            var written = buffer.AsSpan(offset, count);
            if (written.IndexOf(LanApply) >= 0)
            {
                // Not on this thread: it is Core's writer, and it holds the lock.
                _ = _lanApplySent.CancelAsync();
            }

            if ((written.IndexOf("SYSTem:StartStreamData"u8) >= 0 && RefusedStarts-- > 0)
                || (RefusesNames && written.IndexOf("SYSTem:DEVice:NAME \""u8) >= 0))
            {
                _hasError = true;
            }

            if (_restarting) { return; }
            if (written.IndexOf(Reboot) >= 0)
            {
                // A board that restarts says so, and then answers nothing.
                _restarting = true;
                Answer("System reset initiated\r\n"u8);
                return;
            }

            if (entersWifiBridge)
            {
                if (written.IndexOf(BridgeRequest) >= 0)
                {
                    _bridgeRequested = true;
                }
                else if (_bridgeRequested && written.IndexOf(LanApply) >= 0)
                {
                    _bridgeRequested = false;
                    _inBridge = true;
                }
                else if (written.IndexOf(BridgeExit) >= 0)
                {
                    _inBridge = false;
                }
            }

            if (answersErrorQueue && !_inBridge && written.IndexOf(ErrorQuery) >= 0)
            {
                Answer(_hasError ? "-200,\"Execution error\"\r\n"u8 : NoError);
                _hasError = false;
            }

            if (DeviceLog != null && written.IndexOf(LogQuery) >= 0)
            {
                Answer(Encoding.ASCII.GetBytes(DeviceLog.ReplaceLineEndings("\r\n") + "\r\n"));
            }

            if (!_inBridge && written.IndexOf(CapabilitiesQuery) >= 0)
            {
                Answer("**ERROR: -113, \"Undefined header\"\r\n"u8);
            }

            if (!_inBridge && ScriptedReplyTransport.IsConnectQuestion(Encoding.ASCII.GetString(written)))
            {
                Answer(Encoding.ASCII.GetBytes(ScriptedReplyTransport.ConnectAnswer(null) + "\r\n"));
            }
            else if (!_inBridge && written.IndexOf(IdentityQuery) >= 0)
            {
                Answer("DAQiFi,Nq1,7B,01-02\r\n"u8);
            }
            else if (!_inBridge && written.IndexOf(StreamQuery) >= 0)
            {
                Answer("0\r\n"u8);
            }
            else if (!_inBridge && written.IndexOf(PowerQuery) >= 0)
            {
                Answer(StandbyAnswers-- > 0 ? "0\r\n"u8 : "1\r\n"u8);
            }
        }
    }

    private void Answer(ReadOnlySpan<byte> answer)
    {
        foreach (var b in answer)
        {
            _answers.Enqueue(b);
        }

        _answerReady.Release();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closed.Set();
        }

        base.Dispose(disposing);
    }
}
