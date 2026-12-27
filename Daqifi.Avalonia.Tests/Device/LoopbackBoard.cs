using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Core.Communication.Messages;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A board on a loopback TCP port. It answers each command line as
/// <see cref="ScriptedReplyTransport.Board"/> does, for one client, or for a second one after <see cref="DropClient"/>.
/// </summary>
internal sealed class LoopbackBoard : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<string> _commands = new();
    private readonly Task _serve;
    private TcpClient? _client;

    /// <param name="status">The answer to a status request.</param>
    /// <param name="afterDrop">
    /// Takes a second client, and gives its commands these answers: how long the board needs, and the
    /// text or null for no answer. The board answers in order, so a slow answer holds back the next.
    /// </param>
    public LoopbackBoard(DaqifiOutMessage status, Func<string, (int DelayMs, string? Text)>? afterDrop = null)
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        var script = ScriptedReplyTransport.Board(status);
        _serve = Task.Run(async () =>
        {
            await ServeAsync(command => (0, script.ReplyFor(command)), _stop.Token);
            if (afterDrop != null)
            {
                await ServeAsync(
                    command => afterDrop(command) is var (delay, text) && text != null
                        ? (delay, Encoding.ASCII.GetBytes(text + "\r\n"))
                        : (0, null),
                    _stop.Token);
            }
        });
    }

    public int Port { get; }

    /// <summary>Every command line received so far, in order.</summary>
    public IReadOnlyList<string> Commands => _commands.ToArray();

    /// <summary>
    /// Ends when the last client closed the connection and the board read all that it sent. Await it
    /// before a check that a command did <b>not</b> arrive.
    /// </summary>
    public Task ClientClosed => _serve;

    /// <summary>Closes the connection from the side of the board, as its idle timeout does.</summary>
    public void DropClient() => Volatile.Read(ref _client)?.Close();

    private async Task ServeAsync(
        Func<string, (int DelayMs, byte[]? Bytes)> reply, CancellationToken cancellationToken)
    {
        try
        {
            using var client = await _listener.AcceptTcpClientAsync(cancellationToken);
            Volatile.Write(ref _client, client);
            var stream = client.GetStream();
            var line = new StringBuilder();
            var buffer = new byte[1024];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    return;
                }

                for (var i = 0; i < read; i++)
                {
                    var b = buffer[i];
                    if (b != (byte)'\n')
                    {
                        line.Append((char)b);
                        continue;
                    }

                    var command = line.ToString().Trim();
                    line.Clear();
                    _commands.Enqueue(command);
                    var (delay, bytes) = reply(command);
                    if (bytes != null)
                    {
                        await Task.Delay(delay, cancellationToken);
                        await stream.WriteAsync(bytes, cancellationToken);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // The test ended or the client closed the socket.
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _serve.Wait(TimeSpan.FromSeconds(60));
        _stop.Dispose();
    }
}
