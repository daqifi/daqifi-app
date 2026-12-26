namespace Daqifi.Avalonia.Android.Usb;

/// <summary>
/// One bulk transfer on a USB endpoint: the number of bytes moved, or a negative number when it
/// failed. Android gives no reason, so a timeout and an unplugged device look the same.
/// </summary>
internal delegate int UsbBulkTransfer(byte[] buffer, int offset, int count, int timeoutMs);

/// <summary>
/// A <see cref="Stream"/> adapter over the CDC bulk endpoints. Reads drain the bulk-IN
/// endpoint; writes push to the bulk-OUT endpoint. A read that times out with no data
/// returns 0 (the Core consumer treats that as "wait", not EOF). A read or a write on a device
/// that is gone throws, and reports the lost link.
/// </summary>
/// <remarks>
/// Free of Android types on purpose, so the unit tests compile this file and pin the behaviour.
/// </remarks>
/// <param name="bulkIn">Reads from the bulk-IN endpoint.</param>
/// <param name="bulkOut">Writes to the bulk-OUT endpoint.</param>
/// <param name="isAttached">Whether the device this stream was opened on is still attached.</param>
/// <param name="onLinkLost">
/// Told once, on the thread of the read or the write that failed, that the device is gone.
/// </param>
internal sealed class UsbCdcStream(
    UsbBulkTransfer bulkIn,
    UsbBulkTransfer bulkOut,
    Func<bool> isAttached,
    Action<Exception> onLinkLost) : Stream
{
    // Per-call bulk-IN timeout. The Core StreamMessageConsumer treats a 0-byte read as
    // "no data, wait briefly" (not EOF), so a finite timeout that returns 0 on no-data
    // keeps its read loop responsive without blocking teardown.
    private const int BulkReadTimeoutMs = 200;
    private const int BulkWriteTimeoutMs = 2000;

    private int _linkLost;

    /// <summary>False once the device is gone, which ends Core's reader.</summary>
    public override bool CanRead => Volatile.Read(ref _linkLost) == 0;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var transferred = bulkIn(buffer, offset, count, BulkReadTimeoutMs);
        if (transferred < 0)
        {
            ThrowIfDeviceIsGone();
        }

        // Negative => timeout / no data / transient error: report 0 so the consumer waits
        // and retries rather than treating it as end-of-stream.
        return transferred > 0 ? transferred : 0;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        // Bulk writes can transfer partially; loop until the whole slice is sent.
        var remaining = count;
        var position = offset;
        while (remaining > 0)
        {
            var transferred = bulkOut(buffer, position, remaining, BulkWriteTimeoutMs);
            if (transferred <= 0)
            {
                ThrowIfDeviceIsGone();
                throw new IOException(
                    $"USB bulk-OUT transfer failed (returned {transferred}) with {remaining} of {count} bytes unsent.");
            }

            position += transferred;
            remaining -= transferred;
        }
    }

    /// <summary>
    /// Asks whether the device is still attached, because a failed transfer does not say it. Without
    /// this an unplug looks like a quiet board, and nothing reports the lost connection.
    /// </summary>
    private void ThrowIfDeviceIsGone()
    {
        if (isAttached())
        {
            return;
        }

        var error = new IOException("The USB device is gone: it was unplugged or it restarted.");
        if (Interlocked.Exchange(ref _linkLost, 1) == 0)
        {
            onLinkLost(error);
        }

        throw error;
    }

    public override void Flush()
    {
        // Bulk transfers are issued synchronously in Write; nothing is buffered here.
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
