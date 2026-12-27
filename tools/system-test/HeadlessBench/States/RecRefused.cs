using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.DiskSpace;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.ViewModels;
using Microsoft.Data.Sqlite;
using DesktopApp = Daqifi.Desktop.App;

// --scripted rec-refused: the REC switch after a start that the app refused.

internal static partial class HeadlessBench
{
    /// <summary>
    /// REC-REFUSED: a click on the REC switch that the app refuses must leave the switch off, from
    /// idle (<c>idle</c>) and during a live preview (<c>preview</c>). A two-way binding left it red and
    /// on, although nothing recorded, and the next click then only turned the switch off.
    /// </summary>
    /// <remarks>
    /// The clicks are real pointer input on the real switch, because the fault was between the switch
    /// and the view model: the view model was right all the time. After each refusal the cause goes
    /// away and ONE more click must record, and the click after that must stop.
    /// </remarks>
    private static void RunRecRefusedRow(Window main, DaqifiViewModel shell)
    {
        var device = new ScriptedDevice(ScriptedSerial);
        var ai = device.AddAnalogInput(0);
        ConnectScripted(shell, device);
        try
        {
            using (var channelsPane = new ChannelsPaneViewModel())
            {
                Pump();
                channelsPane.ToggleChannelCommand.Execute(FindTile(channelsPane, ai));
                Pump();
            }

            shell.SelectedIndex = LiveGraphTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(300));
            var rec = ByAutomationId(main, "StartLoggingToggle") as ToggleButton
                ?? throw new InvalidOperationException("the REC switch is not on the Live Graph tab");

            foreach (var preview in new[] { false, true })
            {
                var evidence = new List<string>();
                var ok = true;
                foreach (var (name, refuse) in new (string, Func<IDisposable>)[]
                {
                    ("disk full", () => FullDisk(shell)),
                    ("DELETE ALL runs", () => DeleteAllRuns(shell)),
                    ("session not saved", NoSessionTable),
                })
                {
                    if (preview)
                    {
                        shell.StartLiveViewCommand.Execute(null);
                        Settled(() => shell.IsPreviewing);
                    }

                    using (refuse()) { Click(main, rec); Settled(() => !shell.IsRecording); }
                    var refused = !shell.IsRecording && !LoggingManager.Instance.IsRecording && shell.IsPreviewing == preview;
                    var back = rec.IsChecked == false;
                    if (!back) { Capture(main, $"t1-recrefused-{(preview ? "preview" : "idle")}-stuck"); }

                    Click(main, rec);
                    var records = Settled(() => shell.IsRecording && LoggingManager.Instance.IsRecording) && rec.IsChecked == true;
                    Click(main, rec);
                    var stops = Settled(() => !LoggingManager.Instance.IsRecording) && rec.IsChecked == false && shell.IsPreviewing == preview;

                    ok &= refused && back && records && stops;
                    evidence.Add($"{name}: refused={refused}, switch off again={back}, next click records={records}, click after it stops={stops}");
                    shell.IsLogging = false;
                    Settled(() => !LoggingManager.Instance.Active);
                }

                Step(1, "REC-REFUSED", preview ? "preview" : "idle", ok, string.Join("; ", evidence),
                     Capture(main, $"t1-recrefused-{(preview ? "preview" : "idle")}"));
            }
        }
        finally
        {
            EndScriptedRow(shell, "REC-REFUSED", device);
        }

        bool Settled(Func<bool> state) => PumpUntil(() => !shell.IsStartingRun && state(), TimeSpan.FromSeconds(5));
    }

    /// <summary>Until it is disposed, the disk-space gate of the run sees a disk with 10 MB left.</summary>
    private static IDisposable FullDisk(DaqifiViewModel shell)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var run = typeof(DaqifiViewModel).GetProperty("Run", hidden)!.GetValue(shell)!;
        var gate = run.GetType().GetProperty("DiskSpace", hidden)!;
        var real = gate.GetValue(run);
        gate.SetValue(run, new DiskSpaceMonitorCoordinator(shell, new FullDiskMonitor(), AppLogger.Instance));
        return new Undo(() => gate.SetValue(run, real));
    }

    /// <summary>Until it is disposed, the session store is claimed as DELETE ALL claims it.</summary>
    private static IDisposable DeleteAllRuns(DaqifiViewModel shell)
    {
        var store = (SessionStoreGate)typeof(DaqifiViewModel)
            .GetField("_sessionStore", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!;
        return store.TryBeginPurge() ?? throw new InvalidOperationException("the session store is in use");
    }

    /// <summary>Until it is disposed, the database has no table for a session row, so its save fails.</summary>
    private static IDisposable NoSessionTable()
    {
        Rename("Sessions", "SessionsAway");
        return new Undo(() => Rename("SessionsAway", "Sessions"));

        static void Rename(string from, string to)
        {
            using var connection = new SqliteConnection($"Data Source={DesktopApp.DatabasePath}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"ALTER TABLE {from} RENAME TO {to}";
            command.ExecuteNonQuery();
        }
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    private sealed class FullDiskMonitor : IDiskSpaceMonitor
    {
#pragma warning disable CS0067 // Part of the interface; the gate before a start raises nothing.
        public event EventHandler<DiskSpaceEventArgs>? LowSpaceWarning;

        public event EventHandler<DiskSpaceEventArgs>? CriticalSpaceReached;
#pragma warning restore CS0067

        public bool IsMonitoring => false;

        public DiskSpaceCheckResult CheckPreLoggingSpace() => new(10L * 1024 * 1024, DiskSpaceLevel.Critical);

        public void StartMonitoring(bool suppressInitialWarning = false) { }

        public void StopMonitoring() { }

        public void Dispose() { }
    }
}
