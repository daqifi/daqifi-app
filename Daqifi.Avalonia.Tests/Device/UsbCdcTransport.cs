using System.Text;
using Daqifi.Avalonia.Android.Usb;
using Daqifi.Core.Communication.Transport;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The Android head's real <see cref="UsbCdcStream"/> over a scripted board on a cable that a test
/// can pull. It stands in for <c>AndroidUsbStreamTransport</c>, which needs Android's own types, and
/// it reports a lost link as that class does.
/// </summary>
/// <remarks>
/// A bulk transfer answers as Android's does: the bytes that are there, or -1 after its timeout, or
/// -1 at once when the board is gone.
/// </remarks>
internal sealed class UsbCdcTransport : IStreamTransport
{
    private readonly object _gate = new();
    private readonly ScriptedReplyTransport _script;
    private readonly StringBuilder _line = new();
    private readonly Queue<byte> _answers = new();
    private UsbCdcStream _stream;
    private bool _attached = true;
    private int _silentReads;

    /// <param name="script">What the board answers to each command.</param>
    public UsbCdcTransport(ScriptedReplyTransport script)
    {
        _script = script;
        _stream = NewStream();
    }

    private UsbCdcStream NewStream() =>
        new(BulkIn, BulkOut, () => { lock (_gate) { return _attached; } }, OnLinkLost);

    /// <summary>Sends <paramref name="bytes"/> from the board now, outside any command.</summary>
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

    /// <summary>The reads that ended with no data so far.</summary>
    public int SilentReads => Volatile.Read(ref _silentReads);

    /// <summary>Pulls the cable.</summary>
    public void Unplug()
    {
        lock (_gate)
        {
            _attached = false;
            Monitor.PulseAll(_gate);
        }
    }

    public Stream Stream => _stream;

    public bool IsConnected { get; private set; }

    public string ConnectionInfo { get; } = "usb-cdc-" + Guid.NewGuid().ToString("N");

    public bool IsUsbConnection => true;

    public event EventHandler<TransportStatusEventArgs>? StatusChanged;

    public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            _stream = NewStream();
        }

        SetConnected(true, null);
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _stream.Dispose();
        SetConnected(false, null);
    }

    private void OnLinkLost(Exception error) => SetConnected(false, error);

    private void SetConnected(bool connected, Exception? error)
    {
        if (IsConnected == connected)
        {
            return;
        }

        IsConnected = connected;
        StatusChanged?.Invoke(this, new TransportStatusEventArgs(connected, ConnectionInfo, error));
    }

    private int BulkIn(byte[] buffer, int offset, int count, int timeoutMs)
    {
        lock (_gate)
        {
            if (_attached && _answers.Count == 0)
            {
                Monitor.Wait(_gate, timeoutMs);
            }

            if (!_attached || _answers.Count == 0)
            {
                Interlocked.Increment(ref _silentReads);
                return -1;
            }

            var read = 0;
            while (read < count && _answers.Count > 0)
            {
                buffer[offset + read++] = _answers.Dequeue();
            }

            return read;
        }
    }

    private int BulkOut(byte[] buffer, int offset, int count, int timeoutMs)
    {
        lock (_gate)
        {
            if (!_attached)
            {
                return -1;
            }

            foreach (var b in buffer.AsSpan(offset, count))
            {
                if (b != (byte)'\n')
                {
                    _line.Append((char)b);
                    continue;
                }

                var command = _line.ToString().Trim();
                _line.Clear();
                foreach (var answer in _script.ReplyFor(command) ?? [])
                {
                    _answers.Enqueue(answer);
                }

                Monitor.PulseAll(_gate);
            }

            return count;
        }
    }
}
