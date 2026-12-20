using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using DesktopApp = Daqifi.Desktop.App;

// A quit during a recording (issue #1218), kept out of Program.cs like FirstLiveTrace.cs.
//
//   * --scripted quit-during-recording: no board. Connects a ScriptedDevice with AI0, records, and
//     quits through the app lifetime's TryShutdown(), the call the macOS Quit item and Cmd+Q make
//     (Avalonia.Native's default application menu).
//
// The unit tests cannot run a desktop lifetime, and the window-close check on the real board does
// not go through TryShutdown(). TryShutdown() closes the window as a programmatic app-shutdown
// close, exactly as the forced Shutdown() does, and a first fix took it for the forced one: it quit
// at once, with no question and an unsaved sample count (review of #1231).

internal static partial class HeadlessBench
{
    private const string StateQuitDuringRecording = "quit-during-recording";

    /// <summary>Readings recorded before the quit.</summary>
    private const int QuitRunSamples = 120;

    /// <summary>
    /// APP-QUIT <c>try-shutdown</c>: REC on, then <c>TryShutdown()</c>. The first call must be
    /// cancelled (the window stays open while the quit ends the run), and the quit must then close
    /// the window by itself, with the session's sample count saved (in the database, equal to the
    /// rows) and the device stopped and disconnected. Test mode answers the question with Stop and
    /// Quit; the Cancel answer is a unit test (<c>QuitDuringRunTests</c>).
    /// </summary>
    private static void RunQuitDuringRecordingRow(Window main, DaqifiViewModel shell)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
        {
            throw new InvalidOperationException("APP-QUIT needs the desktop lifetime the rig boots");
        }

        var device = new ScriptedDevice(ScriptedSerial);
        var ai = device.AddAnalogInput(0);
        ConnectScripted(shell, device);

        using (var channelsPane = new ChannelsPaneViewModel())
        {
            Pump();
            channelsPane.ToggleChannelCommand.Execute(FindTile(channelsPane, ai));
            Pump();
        }

        shell.SelectedIndex = LiveGraphTabIndex;
        shell.IsRecording = true;
        var recording = PumpUntil(
            () => shell.IsRecording && !shell.IsStartingRun && LoggingManager.Instance.Active,
            TimeSpan.FromSeconds(15));
        var session = LoggingManager.Instance.Session;

        var startedAt = DateTime.Now;
        for (var i = 0; i < QuitRunSamples; i++)
        {
            device.PushSample(ai, startedAt.AddMilliseconds(i * 10), Math.Sin(i / 8.0));
            Pump();
        }
        PumpFor(TimeSpan.FromMilliseconds(500));
        var shot = Capture(main, "t1-quit-recording");

        var closed = false;
        main.Closed += (_, _) => closed = true;
        var sw = Stopwatch.StartNew();
        var firstCallQuit = lifetime.TryShutdown();
        var openAfterFirstCall = !closed && lifetime.Windows.Contains(main);
        var closedByQuit = PumpUntil(() => closed, TimeSpan.FromSeconds(20));
        sw.Stop();

        long? storedCount = null;
        long rows = -1;
        try
        {
            using var context = new SeedContextFactory(DesktopApp.DatabasePath).CreateDbContext();
            storedCount = context.Sessions.Single(s => s.ID == session.ID).SampleCount;
            rows = context.Samples.LongCount(s => s.LoggingSessionID == session.ID);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WARN] APP-QUIT database read: {ex.Message}");
        }

        var disconnected = !device.IsConnected && !ConnectionManager.Instance.ConnectedDevices.Contains(device);
        var stopped = !LoggingManager.Instance.Active;
        var saved = storedCount is { } n && n == rows && n >= QuitRunSamples;

        Step(1, "APP-QUIT", "try-shutdown",
             recording && !firstCallQuit && openAfterFirstCall && closedByQuit && saved && disconnected && stopped,
             $"recording before the quit={recording}; the first TryShutdown() returned {firstCallQuit} " +
             $"(must be false: the close is cancelled while the run ends) and left the window open=" +
             $"{openAfterFirstCall}; the quit closed the window by itself={closedByQuit} in " +
             $"{sw.Elapsed.TotalSeconds:F1} s; session {session.ID} SampleCount in the database=" +
             $"{storedCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"}, rows={rows}, " +
             $"pushed={QuitRunSamples}; LoggingManager stopped={stopped}; device disconnected={disconnected}",
             shot, sw.Elapsed.TotalSeconds);
    }
}
