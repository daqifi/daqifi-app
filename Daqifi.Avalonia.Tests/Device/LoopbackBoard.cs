using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Core.Communication.Messages;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A board on a loopback TCP port. It answers each command line as
/// <see cref="ScriptedReplyTransport.Board"/> does, for one client.
/// </summary>
internal sealed class LoopbackBoard : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<string> _commands = new();
    private readonly Task _serve;

    public LoopbackBoard(DaqifiOutMessage status)
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        var script = ScriptedReplyTransport.Board(status);
        _serve = Task.Run(() => ServeAsync(script, _stop.Token));
    }

    public int Port { get; }

    /// <summary>Every command line received so far, in order.</summary>
    public IReadOnlyList<string> Commands => _commands.ToArray();

    /// <summary>
    /// Ends when the client closed the connection and the board read all that it sent. Await it
    /// before a check that a command did <b>not</b> arrive.
    /// </summary>
    public Task ClientClosed => _serve;

    private async Task ServeAsync(ScriptedReplyTransport script, CancellationToken cancellationToken)
    {
        try
        {
            using var client = await _listener.AcceptTcpClientAsync(cancellationToken);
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
                    if (script.ReplyFor(command) is { } reply)
                    {
                        await stream.WriteAsync(reply, cancellationToken);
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
