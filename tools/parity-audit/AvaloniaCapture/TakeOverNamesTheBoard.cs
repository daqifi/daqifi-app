using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Device.Discovery;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the question before a take-over names the board that connects ----
    //
    // The board can answer late. The user can open another tab in that time, and the screen can show another
    // board. This check does both during a real connect to a scripted board on a loopback socket. The question
    // must show over that tab with the name and the address of its own board, and CANCEL must send nothing
    // that changes the board. It saves no screen.
    private static void CheckTakeOverNamesTheBoard(MobileMainView mobile, MobileShellViewModel shell)
    {
        const string name = "take-over-names-the-board";
        var problems = new List<string>();
        var status = shell.Status;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var tabIsOpen = new ManualResetEventSlim();
        listener.Start();
        var commands = new List<string>();
        var asked = false;
        var board = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var reader = new StreamReader(client.GetStream());
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.Trim() is not { Length: > 0 } command) { continue; }
                lock (commands) { commands.Add(command); }
                if (!command.StartsWith("*IDN?;", StringComparison.Ordinal)) { continue; }
                Volatile.Write(ref asked, true);
                tabIsOpen.Wait(TimeSpan.FromSeconds(30));
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes("DAQiFi,Nq1,7B,01-02;1;0;0\r\n"));
            }
        });
        try
        {
            NavClick(mobile, "NavStream");
            var row = new MobileDeviceItem(shell, new DeviceInfo
            {
                Name = "Nq1", FriendlyName = "Cold room", IpAddress = IPAddress.Loopback, Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            }, "take-over");
            row.ConnectCommand.Execute(null);
            if (!PumpUntil(() => Volatile.Read(ref asked))) { throw new InvalidOperationException("the connect did not ask the board"); }

            shell.ConnectedDeviceName = "Kiln rig";
            shell.IsConnected = true;
            NavClick(mobile, "NavChannels");
            tabIsOpen.Set();

            var question = shell.TakeOverQuestionOverlay;
            if (!PumpUntil(() => question.IsOpen)) { throw new InvalidOperationException("no question"); }
            if (mobile.FindControl<ContentControl>("SecondaryHost") is not { IsVisible: true }) { problems.Add("the other tab does not show"); }
            const string text = "Cold room (127.0.0.1)\nAnother program gets data from this board now. If you take over, its stream or recording ends.";
            if (!mobile.GetVisualDescendants().OfType<TextBlock>().Any(b => b.IsEffectivelyVisible && b.Text == text))
            {
                problems.Add($"the question says \"{question.Message}\"");
            }

            question.NegativeCommand.Execute(null);
            if (!PumpUntil(() => board.IsCompleted)) { problems.Add("the connection stays open after CANCEL"); }
            lock (commands)
            {
                var changes = commands.Where(command => !command.EndsWith('?')).ToList();
                if (changes.Count > 0) { problems.Add($"the board got {string.Join(", ", changes)}"); }
            }
            if (!shell.IsConnected) { problems.Add("the other board is no longer connected"); }
        }
        catch (Exception ex)
        {
            problems.Add(ex.Message);
        }
        finally
        {
            tabIsOpen.Set();
            shell.TakeOverQuestionOverlay.Cancel();
            shell.IsConnected = false;
            shell.ConnectedDeviceName = "";
            PumpUntil(() => shell.Status == "Connection cancelled.");
            shell.Status = status;
            Pump();
        }

        if (problems.Count > 0) { _failed = true; }
        Console.WriteLine(problems.Count == 0
            ? $"[OK]   {name}: the question shows over another tab and names its own board"
            : $"[FAIL] {name}: {string.Join("; ", problems)}");
    }
}
