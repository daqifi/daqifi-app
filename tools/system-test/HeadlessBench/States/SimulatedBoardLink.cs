using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Daqifi.Demo;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

// --scripted simulated-board: no board. The app connects by IP to the SimulatedBoard, which runs in this process, and
// starts, stops and starts it again.

internal static partial class HeadlessBench
{
    /// <summary>The port that the app uses for an address with no port.</summary>
    private const int BoardPort = 9760;

    /// <summary>
    /// The address of the simulated board of this process. On Linux every 127.x.x.x is this computer, so each process has
    /// its own address and several states can run at the same time. Other systems know only 127.0.0.1.
    /// </summary>
    private static readonly IPAddress BoardAddress = OperatingSystem.IsLinux()
        ? new IPAddress([127, (byte)(1 + (Environment.ProcessId >> 16)), (byte)(Environment.ProcessId >> 8), (byte)Environment.ProcessId])
        : IPAddress.Loopback;

    /// <summary>Starts the simulated board. It waits for the app until the caller stops the listener or the process ends.</summary>
    private static TcpListener ServeSimulatedBoard(Func<SimulatedBoard.Behaviour> behaviour, Action<string>? log = null)
    {
        var listener = new TcpListener(BoardAddress, BoardPort);
        listener.Start();
        new Thread(() => SimulatedBoard.Serve(listener, behaviour, log ?? (static _ => { }))) { IsBackground = true, Name = "simulated boards" }.Start();
        return listener;
    }

    private static void RunSimulatedBoardRow(Window main, DaqifiViewModel shell)
    {
        using var listener = ServeSimulatedBoard(static () => new SimulatedBoard.Behaviour());
        try
        {
            var device = ConnectSimulated(shell);
            using (var pane = new ChannelsPaneViewModel())
            {
                Pump();
                pane.ToggleChannelCommand.Execute(FindTile(pane, device.DataChannels.First(c => c.PhysicalName == "AI0")));
                Pump();
            }

            shell.SelectedIndex = LiveGraphTabIndex;
            Step(1, "SIM-BOARD", "start", StartSimulated(shell), "samples of AI0 come after the first start", Capture(main, "simulated-board"), 0);
            StopSimulated(shell);
            var last = LastSample(shell);
            PumpFor(TimeSpan.FromSeconds(1));
            Step(1, "SIM-BOARD", "stop", !LoggingManager.Instance.Active && ReferenceEquals(last, LastSample(shell)), "no sample comes after the stop", null, 0);
            Step(1, "SIM-BOARD", "restart", StartSimulated(shell), "new samples of AI0 come after the second start", null, 0);
            StopSimulated(shell);
        }
        finally
        {
            StopAndDisconnect(shell);
        }
    }

    /// <summary>A live preview of the first three inputs of the simulated board, for a row that needs moving signals.</summary>
    private static void StartSimulatedInputs(DaqifiViewModel shell)
    {
        ServeSimulatedBoard(static () => new SimulatedBoard.Behaviour());
        var device = ConnectSimulated(shell);
        using (var pane = new ChannelsPaneViewModel())
        {
            Pump();
            foreach (var name in new[] { "AI0", "AI1", "AI2" })
            {
                pane.ToggleChannelCommand.Execute(FindTile(pane, device.DataChannels.First(c => c.PhysicalName == name)));
            }

            Pump();
        }

        shell.SelectedIndex = LiveGraphTabIndex;
        StartSimulated(shell);
    }

    private static IStreamingDevice ConnectSimulated(DaqifiViewModel shell)
    {
        var connecting = new ConnectionDialogViewModel { ManualIpAddress = BoardAddress.ToString() }.ConnectManualWifiCommand.ExecuteAsync(null);
        return PumpUntil(() => connecting.IsCompleted && shell.ConnectedDevices.Count > 0, TimeSpan.FromSeconds(30))
            ? shell.ConnectedDevices[0]
            : throw new InvalidOperationException("the app did not connect to the simulated board in 30 s");
    }

    /// <summary>Starts a live view. False when no new sample came in 20 s, for example because the app refused the start.</summary>
    private static bool StartSimulated(DaqifiViewModel shell)
    {
        var before = LastSample(shell);
        shell.StartLiveViewCommand.Execute(null);
        return PumpUntil(() => LoggingManager.Instance.Active && LastSample(shell) is { } sample && !ReferenceEquals(sample, before), TimeSpan.FromSeconds(20));
    }

    private static void StopSimulated(DaqifiViewModel shell)
    {
        shell.IsLogging = false;
        PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(10));
        PumpFor(TimeSpan.FromSeconds(1));
    }

    /// <summary>The newest sample of the first channel that has one.</summary>
    private static object? LastSample(DaqifiViewModel shell) =>
        shell.ConnectedDevices[0].DataChannels.Select(c => c.ActiveSample).FirstOrDefault(sample => sample is not null);
}
