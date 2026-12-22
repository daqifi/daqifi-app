using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A loopback "board" whose WiFi console stopped answering (#1262): it accepts each TCP connection,
/// reads what the app sends, and never writes a byte back. The connection stays open until the
/// app closes it or the board is disposed.
/// </summary>
internal sealed class SilentLoopbackBoard : IDisposable
{
    /// <summary>
    /// How long a connect waits for the status that this board never sends. Short, because the wait
    /// always goes to its end. <see cref="UsbStreamingDeviceConnectTests"/> spends the app's real one.
    /// </summary>
    public static readonly TimeSpan StatusWait = TimeSpan.FromMilliseconds(200);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[]? _identityReply;

    /// <param name="identityReply">
    /// When set, the board answers each <c>*IDN?</c> with this line and sends nothing else: a board
    /// that answers text but sends no status, so it is not silent.
    /// </param>
    public SilentLoopbackBoard(string? identityReply = null)
    {
        _identityReply = identityReply is null ? null : Encoding.ASCII.GetBytes(identityReply + "\r\n");
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var buffer = new byte[1024];
            var line = new StringBuilder();
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer, _stop.Token)) > 0)
                {
                    if (_identityReply is null) { continue; }

                    for (var i = 0; i < read; i++)
                    {
                        if (buffer[i] != (byte)'\n')
                        {
                            line.Append((char)buffer[i]);
                            continue;
                        }

                        if (line.ToString().Trim() == "*IDN?")
                        {
                            await stream.WriteAsync(_identityReply, _stop.Token);
                        }

                        line.Clear();
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
