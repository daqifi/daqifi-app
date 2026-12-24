using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Desktop;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.View.Dialogs;

internal static partial class HeadlessBench
{
    /// <summary>
    /// The question before a connect takes over a board that is in use, with real clicks and keys. The
    /// view model, the connect and the device are the real ones. Only the board is scripted.
    /// </summary>
    private static void RunTakeOverCheck(Window main)
    {
        const string cancel = "a click on Cancel", enter = "Return", escape = "Escape", takeOver = "a click on Take Over";
        var failures = new List<string>();
        var checks = 0;
        string? shot = null;
        void Expect(bool pass, string what)
        {
            checks++;
            if (!pass) { failures.Add(what); }
        }

        // A firmware update pauses the discovery that a connect stops and starts again.
        ConnectionManager.Instance.DeviceBeingUpdated = new ScriptedDevice(ScriptedSerial);
        try
        {
            foreach (var (streamsTo, use, text) in new[]
                     {
                         ("0", "program", "Another program gets data from this board now. If you take over, its stream or recording ends."),
                         ("2", "sd", "This board is recording to its SD card. If you take over, that recording ends."),
                     })
            {
                foreach (var answer in new[] { cancel, enter, escape, takeOver })
                {
                    var name = $"{use}, {answer}";
                    using var board = new ScriptedWifiBoard(streamsTo);
                    using var rig = new ConnectRig(main, 0, "nothing", realDevice: new DaqifiStreamingDevice(IPAddress.Loopback, board.Port, "Nq1"));
                    Click(rig.Dialog, rig.VisibleButton());
                    if (!PumpUntil(() => Question() is not null, KeysStepTimeout))
                    {
                        Expect(false, $"{name}: no question opened");
                        continue;
                    }

                    var question = Question()!;
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    var saved = Capture(question, $"t1-take-over-{use}");
                    shot ??= saved;
                    Expect(question.Title == "This board is in use", $"{name}: the title is '{question.Title}'");
                    Expect(question.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text), $"{name}: the text is not shown");
                    Expect(!rig.Vm.ConnectCommand.CanExecute(rig.Vm.SelectedWiFiDevices), $"{name}: a second connect can start");
                    Expect(!board.Changed, $"{name}: the board got a command before the answer");
                    var askedBefore = board.Asked;

                    if (answer is cancel or takeOver)
                    {
                        Click(question, question.GetVisualDescendants().OfType<Button>()
                            .Single(b => b.IsEffectivelyVisible && b.Content as string == (answer == cancel ? "Cancel" : "Take Over")));
                    }
                    else
                    {
                        var (key, physical) = answer == enter ? (Key.Enter, PhysicalKey.Enter) : (Key.Escape, PhysicalKey.Escape);
                        question.KeyPress(key, RawInputModifiers.None, physical, null);
                    }

                    if (answer == takeOver)
                    {
                        Expect(PumpUntil(() => board.Changed, KeysStepTimeout), $"{name}: the connect did not go on");
                        Expect(board.Asked > askedBefore, $"{name}: the board was not asked again");
                        board.Dispose(); // ends the connect: the rest of it needs a full board
                    }

                    Expect(PumpUntil(() => !rig.Vm.IsCommandRunning, KeysStepTimeout), $"{name}: the connect did not end");
                    Expect(Question() is null, $"{name}: the question is still open");
                    Expect(!rig.Closed, $"{name}: the connect dialog closed");
                    if (answer != takeOver)
                    {
                        Expect(!board.Changed, $"{name}: the board got a command that changes it");
                        Expect(rig.Vm.WiFiConnectError is null, $"{name}: an error shows: {rig.Vm.WiFiConnectError}");
                        Expect(rig.VisibleButton().IsEffectivelyEnabled, $"{name}: Connect is not enabled again");
                    }

                    MessageDialog? Question() => rig.Dialog.OwnedWindows.OfType<MessageDialog>().FirstOrDefault();
                }
            }
        }
        finally
        {
            ConnectionManager.Instance.DeviceBeingUpdated = null;
        }

        Step(1, "EXPORT-FAIL", "take-over", failures.Count == 0,
            $"{checks} checks of the question before a take-over, with clicks and keys: " +
            (failures.Count == 0 ? "all passed" : string.Join("; ", failures)), shot);
    }

    /// <summary>A board on a loopback socket that answers only the question about its stream.</summary>
    private sealed class ScriptedWifiBoard : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<string> _commands = new();
        private TcpClient? _client;

        /// <param name="streamsTo">The interface of the stream: 0 USB, 2 SD card.</param>
        public ScriptedWifiBoard(string streamsTo)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    _client = await _listener.AcceptTcpClientAsync();
                    using var reader = new StreamReader(_client.GetStream());
                    await using var writer = new StreamWriter(_client.GetStream()) { AutoFlush = true, NewLine = "\r\n" };
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        if (line.Length == 0) { continue; }
                        _commands.Enqueue(line);
                        if (line.StartsWith("*IDN?;", StringComparison.Ordinal))
                        {
                            await writer.WriteLineAsync($"DAQiFi,Nq1,7B,01-02;1;{streamsTo};{(streamsTo == "2" ? 1 : 0)}");
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        /// <summary>How many questions the board got.</summary>
        public int Asked => _commands.Count(command => command.EndsWith('?'));

        /// <summary>The board got a command that can change it.</summary>
        public bool Changed => _commands.Any(command => !command.EndsWith('?'));

        public void Dispose()
        {
            _client?.Dispose();
            _listener.Dispose();
        }
    }
}
