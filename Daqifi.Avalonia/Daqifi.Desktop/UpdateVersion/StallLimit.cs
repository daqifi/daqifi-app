namespace Daqifi.Desktop.UpdateVersion;

/// <summary>
/// Ends a download that receives nothing for a while. <c>HttpClient</c> limits only the time until the
/// headers are in, so a connection that dies after that (a laptop leaves its WiFi) is waited for
/// forever. A slow download is fine: each part that arrives starts the time again.
/// </summary>
public static class StallLimit
{
    /// <summary>
    /// Runs <paramref name="download"/>, which writes to the stream it gets and stops on the token it
    /// gets. Each write is a sign of life.
    /// </summary>
    /// <exception cref="TimeoutException">Nothing was written for <paramref name="limit"/>.</exception>
    public static async Task RunAsync(Stream destination, TimeSpan limit,
        Func<Stream, CancellationToken, Task> download, CancellationToken cancellationToken = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(limit);
        try
        {
            await download(new SignOfLifeStream(destination, () => stop.CancelAfter(limit)), stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The download stopped: nothing arrived for {limit.TotalSeconds:0} s.", ex);
        }
    }

    /// <summary>Passes writes on to <paramref name="inner"/> and reports each one. Doesn't close it.</summary>
    private sealed class SignOfLifeStream(Stream inner, Action onWrite) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            onWrite();
            inner.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onWrite();
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
