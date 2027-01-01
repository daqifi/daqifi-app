using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A loopback "board" whose WiFi console stopped answering (#1262): it accepts each TCP connection,
/// reads what the app sends, and gives no status. The connection stays open until the
/// app closes it or the board is disposed.
/// </summary>
/// <remarks>
/// With <c>saysItIsFree</c>, it answers only the first question of a connect, whether it streams. The
/// connect of a board that answers nothing at all ends at that question.
/// </remarks>
internal sealed class SilentLoopbackBoard : IDisposable
{
    /// <summary>
    /// How long a connect waits for the status that this board never sends. Short, because the wait
    /// always goes to its end. <see cref="UsbStreamingDeviceConnectTests"/> spends the app's real one.
    /// </summary>
    public static readonly TimeSpan StatusWait = TimeSpan.FromMilliseconds(200);

    /// <summary>The same for a board with an identity reply. The reply must come in this time, also on a busy computer.</summary>
    public static readonly TimeSpan StatusWaitWithReply = TimeSpan.FromSeconds(1);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentBag<TcpClient> _clients = [];
    private readonly byte[]? _identityReply;
    private readonly bool _saysItIsFree;

    /// <param name="identityReply">
    /// When set, the board answers each <c>*IDN?</c> with this line and sends nothing else: a board
    /// that answers text but sends no status, so it is not silent.
    /// </param>
    public SilentLoopbackBoard(string? identityReply = null, bool saysItIsFree = true)
    {
        _saysItIsFree = saysItIsFree;
        _identityReply = identityReply is null ? null : Encoding.ASCII.GetBytes(identityReply + "\r\n");
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        OnOwnThread(Accept);
    }

    public int Port { get; }

    private void Accept()
    {
        try
        {
            while (true)
            {
                var client = _listener.AcceptTcpClient();
                _clients.Add(client);
                OnOwnThread(() => Serve(client));
            }
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        catch (SocketException) { }
    }

    private void Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var reader = new StreamReader(client.GetStream(), Encoding.Latin1);
                while (reader.ReadLine() is { } line)
                {
                    var command = line.Trim();
                    if (command == "*IDN?" && _identityReply is not null)
                    {
                        client.GetStream().Write(_identityReply);
                    }
                    else if (ScriptedReplyTransport.IsConnectQuestion(command) && _saysItIsFree)
                    {
                        client.GetStream().Write(Encoding.ASCII.GetBytes(ScriptedReplyTransport.ConnectAnswer(null) + "\r\n"));
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
    }

    /// <summary>
    /// Not the thread pool: the other tests can keep it busy for longer than the app waits for an answer.
    /// </summary>
    private static void OnOwnThread(Action work) => new Thread(() => work()) { IsBackground = true }.Start();

    public void Dispose()
    {
        _listener.Stop();
        foreach (var client in _clients) { client.Dispose(); }
    }
}
