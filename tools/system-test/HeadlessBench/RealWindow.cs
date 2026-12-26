using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;

// --window: the app in a real window on this computer, with a ScriptedDevice in the place of a board. The headless
// runs draw in software and on the UI thread, so how fast they draw says nothing about a screen.
//
//   --window look      four signals at 1 kHz, for a person who tries the app. It ends when the window closes.
//   --window maximum   16 channels at the highest rate of the board, recorded. It measures each tool of the
//                      signal lab for --seconds, prints the times, and closes the window.

internal static partial class HeadlessBench
{
    private static string? _window;

    private static int RunRealWindow()
    {
        AlarmSignaler.Current = DesktopAlarmSignaler.Create();
        return AppBuilder.Configure<Daqifi.Avalonia.App>()
            .UsePlatformDetect()
            .AfterSetup(_ => Dispatcher.UIThread.Post(StartRealWindow, DispatcherPriority.Background))
            .StartWithClassicDesktopLifetime([]) != 0 || _failed ? 1 : 0;
    }

    private static async void StartRealWindow()
    {
        var lifetime = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        try
        {
            while (lifetime.MainWindow is not { IsVisible: true, DataContext: DaqifiViewModel }) { await Task.Delay(50); }
            var main = lifetime.MainWindow;
            var shell = (DaqifiViewModel)main.DataContext;
            var isMaximum = _window == "maximum";
            var rate = isMaximum ? LabMaximumRateHz : LabRateHz;
            var device = new ScriptedDevice(ScriptedSerial) { StreamingFrequency = rate };
            var channels = Enumerable.Range(0, isMaximum ? LabChannels : 4).Select(IChannel (i) => device.AddAnalogInput(i)).ToArray();
            var connected = await ConnectionManager.Instance.Connect(device);
            if (!connected.IsConnected) { throw new InvalidOperationException($"the scripted device was not accepted: {connected.Status}"); }
            while (!shell.ConnectedDevices.Contains(device)) { await Task.Delay(50); }
            using (var pane = new ChannelsPaneViewModel())
            {
                await Task.Delay(200);
                foreach (var channel in channels) { pane.ToggleChannelCommand.Execute(FindTile(pane, channel)); }
                await Task.Delay(200);
            }

            shell.SelectedIndex = LiveGraphTabIndex;
            if (!isMaximum)
            {
                // The user starts and stops the stream. The signals come only while it runs, as from a board.
                LabSender? sender = null;
                var isOn = false;
                var watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                watch.Tick += (_, _) =>
                {
                    if (shell.IsLogging == isOn) { return; }
                    isOn = shell.IsLogging;
                    sender?.Stop();
                    sender = isOn ? new LabSender(device, channels, LookValue, rate, DateTime.Now) : null;
                    sender?.Start();
                };
                watch.Start();
                lifetime.Exit += (_, _) => sender?.Stop();
                Console.WriteLine("ready");
                return;
            }

            await MeasureRealWindow(main, shell, device, channels);
            ConnectionManager.Instance.Disconnect(device);
            lifetime.Shutdown();
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] window: {ex}");
            lifetime.Shutdown(1);
        }
    }

    private static async Task MeasureRealWindow(Window main, DaqifiViewModel shell, ScriptedDevice device, IChannel[] channels)
    {
        var lab = shell.SignalLab ?? throw new InvalidOperationException("the shell has no signal lab");
        shell.IsRecording = true;
        while (!Daqifi.Desktop.Logger.LoggingManager.Instance.Active) { await Task.Delay(50); }
        var sender = new LabSender(device, channels, LabValue, LabMaximumRateHz);
        sender.Start();
        await Task.Delay(1000);
        lab.IsOpen = false;
        await Task.Delay(3000);
        await MeasureScreen("closed, no math", main, shell, sender);
        FillLab(lab);
        await Task.Delay(2000);
        await MeasureScreen("closed", main, shell, sender);
        lab.IsOpen = true;
        foreach (var tool in Enum.GetValues<LabTool>())
        {
            lab.Tool = tool;
            // The longest spectrum needs 19 s of samples for its first picture.
            await Task.Delay(tool == LabTool.Spectrum ? 20_000 : 3000);
            await MeasureScreen(tool.ToString(), main, shell, sender);
        }

        sender.Stop();
        shell.IsLogging = false;
        while (Daqifi.Desktop.Logger.LoggingManager.Instance.Active) { await Task.Delay(50); }
    }

    /// <summary>How often the screen gets a picture, and how long a click must wait for the UI thread.</summary>
    private static async Task MeasureScreen(string name, Window main, DaqifiViewModel shell, LabSender sender)
    {
        var (pictures, redraws, isOver) = (0, 0, false);
        EventHandler countRedraw = (_, _) => redraws++;
#pragma warning disable CS0618 // Updated is obsolete in OxyPlot 2.2 but still raised once per update.
        shell.Plotter.PlotModel.Updated += countRedraw;
        void Count(TimeSpan _)
        {
            pictures++;
            if (!isOver) { main.RequestAnimationFrame(Count); }
        }

        main.RequestAnimationFrame(Count);
        var lab = shell.SignalLab!;
        var (busy, frames, from) = (lab.Engine.BusyTime, sender.Frames, Stopwatch.GetTimestamp());
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        var waits = await Task.Run(async () =>
        {
            var found = new List<double>();
            while (Stopwatch.GetElapsedTime(from).TotalSeconds < _seconds)
            {
                var asked = Stopwatch.GetTimestamp();
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Input);
                found.Add(Stopwatch.GetElapsedTime(asked).TotalMilliseconds);
                await Task.Delay(15);
            }

            return found;
        });
        isOver = true;
        shell.Plotter.PlotModel.Updated -= countRedraw;
#pragma warning restore CS0618
        var seconds = Stopwatch.GetElapsedTime(from).TotalSeconds;
        waits.Sort();
        Console.WriteLine(
            $"{name,-16} screen {pictures / seconds,5:F1}/s  graph {redraws / seconds,5:F1}/s  a click waits {waits[waits.Count / 2],5:F1} ms, 95 % {waits[(int)(waits.Count * 0.95)],5:F1} ms, longest {waits[^1],5:F1} ms  " +
            $"worker {(lab.Engine.BusyTime - busy).TotalSeconds / seconds,5:P1}  all threads {(Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalSeconds / seconds,5:P0} of one core  {(sender.Frames - frames) / seconds:F0} frames/s");
    }
}
