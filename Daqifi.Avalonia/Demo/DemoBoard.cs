using System.Net;
using System.Net.Sockets;
using Daqifi.Desktop.Device.WiFiDevice;

namespace Daqifi.Demo;

/// <summary>
/// The demo board: a <see cref="SimulatedBoard"/> inside the app, for a person who has no board yet. Live graph,
/// recording, export and the signal lab work with it as with a real one.
/// </summary>
public static class DemoBoard
{
    /// <summary>The name that the app shows wherever it names the board, also in a recording and in its CSV file.</summary>
    public const string Name = "Demo board";

    /// <summary>What the app shows in the place of a connection or an address.</summary>
    public const string Signals = "Simulated signals";

    /// <summary>The inputs that TRY THE DEMO turns on. The signals of the others lie on top of each other.</summary>
    internal const int FirstInputs = 3;

    /// <summary>No real board has it: theirs are 16 digits long.</summary>
    internal const ulong Serial = 0xDE30;

    private static readonly Lock Starting = new();
    private static int _port;

    /// <summary>A device to connect. It starts the board when none runs.</summary>
    /// <exception cref="SocketException">The computer gives the app no local port.</exception>
    public static DemoDevice CreateDevice()
    {
        lock (Starting)
        {
            if (_port == 0)
            {
                // Port 0: the system picks a free one, so two copies of the app have two boards.
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                _port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var behaviour = new SimulatedBoard.Behaviour(IsDemo: true);
                new Thread(() =>
                {
                    SimulatedBoard.Serve(listener, () => behaviour, static _ => { });
                    // iOS takes the port from an app that it suspends. The next call then starts a new board.
                    listener.Stop();
                    lock (Starting) { _port = 0; }
                })
                {
                    IsBackground = true, Name = "demo board",
                }.Start();
            }

            return new DemoDevice(_port);
        }
    }
}

/// <summary>The connection to the <see cref="DemoBoard"/>. It is a type of its own, so that the app never offers
/// what the demo board does not have, and never takes its address for one of a real board.</summary>
public sealed class DemoDevice : DaqifiStreamingDevice
{
    internal DemoDevice(int port) : base(IPAddress.Loopback, port, DemoBoard.Name)
    {
    }

    /// <summary>In the place of 127.0.0.1, which tells a user nothing.</summary>
    public override string DisplayIdentifier => DemoBoard.Signals;
}
