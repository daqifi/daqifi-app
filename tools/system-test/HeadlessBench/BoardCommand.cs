using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Daqifi.Demo;

/// <summary>
/// <c>--board &lt;port&gt;</c>: a <see cref="SimulatedBoard"/> on a port that the user chooses. The real app connects to it
/// with "connect by IP" and address 127.0.0.1, also from the iOS simulator. An Android device needs
/// <c>adb reverse tcp:9760 tcp:9760</c>.
/// </summary>
internal static class BoardCommand
{
    public static int Run(string port, string[] options)
    {
        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 65535)
        {
            Console.WriteLine("--board needs a TCP port, for example 9760");
            return 2;
        }

        if (Read(options) is not { } behaviour) { return 2; }

        using var listener = new TcpListener(IPAddress.Loopback, number);
        try { listener.Start(); }
        catch (SocketException ex)
        {
            Console.WriteLine($"cannot use port {number}: {ex.Message}");
            return 2;
        }

        Console.WriteLine($"a simulated board is at 127.0.0.1:{number}. Ctrl+C stops it.");
        SimulatedBoard.Serve(listener, () => behaviour, Console.WriteLine);
        return 0;
    }

    private static SimulatedBoard.Behaviour? Read(string[] options)
    {
        var behaviour = new SimulatedBoard.Behaviour();
        for (var i = 0; i < options.Length; i++)
        {
            switch (options[i])
            {
                case "--scan-late": behaviour = behaviour with { IsScanLate = true }; break;
                case "--same" when TryNumber(options, ++i, out var hz) && hz > 0: behaviour = behaviour with { SameHz = hz }; break;
                case "--lose" when TryNumber(options, ++i, out var percent) && percent is >= 0 and <= 100: behaviour = behaviour with { LostPercent = percent }; break;
                default:
                    Console.WriteLine("after the port, --board knows: --scan-late, --same <Hz>, --lose <percent>");
                    return null;
            }
        }

        return behaviour;
    }

    private static bool TryNumber(string[] options, int index, out double number)
    {
        number = 0;
        return index < options.Length && double.TryParse(options[index], NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }
}
