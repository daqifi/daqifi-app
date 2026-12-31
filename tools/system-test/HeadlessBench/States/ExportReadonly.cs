using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Daqifi.Desktop.View;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

// --scripted export-readonly: an export to a folder that the app cannot write to.

internal static partial class HeadlessBench
{
    /// <summary>Samples in the small session <c>export-readonly</c> exports — enough
    /// that the control export writes a file with real rows in it, few enough to seed instantly.
    /// </summary>
    private const int ExportSampleCount = 600;

    private static (int Sessions, long Samples) SeedExportReadonly(LoggingContext db, DateTime start)
    {
        db.Sessions.Add(NewSession(1, start, "Export target", ExportSampleCount));
        db.SessionDeviceMetadata.Add(NewMetadata(1));
        db.SaveChanges();
        SeedSamples(Enumerable.Range(0, ExportSampleCount)
            .Select(i => NewSample(1, start.AddSeconds(i), i * 0.001)));
        return (1, ExportSampleCount);
    }

    /// <summary>
    /// EXPORT-FAIL: a destination the app cannot write. Runs the SAME export twice — once to a
    /// writable directory, then to a read-only one — because "no file appeared" is not evidence
    /// on its own. The control run is what makes the second one mean "the destination stopped it"
    /// rather than "nothing was ever going to be written".
    /// </summary>
    /// <remarks>
    /// The dialog's own view model is constructed the way <c>DaqifiViewModel.
    /// ShowExportDialogForSessionAsync</c> constructs it, and driven the way the dialog drives it:
    /// <c>ExportFilePath</c> is what the Browse picker assigns, and
    /// <c>ExportLoggingSessionsCommand</c> is the EXPORT button. Going through the shell's
    /// <c>ExportLoggingSessionCommand</c> instead would run the same code but drop the view model
    /// on the floor, and the failure message this row is about lives on it.
    /// </remarks>
    private static void RunExportFailureRow(Window main, DaqifiViewModel shell)
    {
        var session = shell.LoggedData.LoggingSessions.FirstOrDefault();
        if (session is null)
        {
            Step(1, "EXPORT-FAIL", "works", false, "the seeded session did not survive startup", null);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Emit(1, "EXPORT-FAIL", "works", "not-run",
                 "the read-only destination is made with a POSIX mode; on Windows the equivalent is an ACL " +
                 "denial this rig does not set up");
            return;
        }

        var writable = Path.Combine(_out, "export-ok");
        var readOnly = Path.Combine(_out, "export-readonly");
        Directory.CreateDirectory(writable);
        Directory.CreateDirectory(readOnly);

        // Control: the same session, the same command, a destination that works.
        var okPath = Path.Combine(writable, "session.csv");
        var control = RunExport(session.ID, okPath);
        var okBytes = File.Exists(okPath) ? new FileInfo(okPath).Length : 0;

        RunExportKeysCheck(main, session.ID, writable);
        RunOpenInSpreadsheetCheck(main, session.ID, writable);
        RunDialogKeysCheck(main);
        RunTakeOverCheck(main);

        try
        {
            File.SetUnixFileMode(readOnly,
                UnixFileMode.UserRead | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            // Root ignores the mode bits, and so would a filesystem that does not honour them.
            // Say the check could not run rather than reporting a pass it did not earn.
            if (CanStillWriteTo(readOnly))
            {
                Emit(1, "EXPORT-FAIL", "works", "not-run",
                     $"'{readOnly}' is still writable after chmod 555 — running as root, or a filesystem " +
                     "that ignores POSIX modes; there is no unwritable destination to test against");
                return;
            }

            var blockedPath = Path.Combine(readOnly, "session.csv");
            var blocked = RunExport(session.ID, blockedPath);
            var shot = Capture(main, "t1-exportfail-readonly");
            var leftBehind = Directory.EnumerateFileSystemEntries(readOnly).ToList();

            // "Classified" is the point of the row: DestinationFailureClassifier turns the denial
            // into a sentence naming the file and saying what to do, and the alternative is the
            // dialog's generic "Export failed. Please try again." — which is what a regression
            // here looks like, not a crash.
            var classified = blocked.Message is not null
                             && blocked.Message.Contains("access was denied", StringComparison.Ordinal)
                             && blocked.Message.Contains("session.csv", StringComparison.Ordinal);

            Step(1, "EXPORT-FAIL", "works",
                 control is { Completed: true, Succeeded: true } && okBytes > 0
                     && blocked is { Completed: true, Succeeded: false } && classified,
                 $"control export to a writable folder: Succeeded={control.Succeeded}, " +
                 $"{okBytes} byte(s) written, message '{control.Message}'; the same export to a " +
                 $"chmod-555 folder: Succeeded={blocked.Succeeded}, IsExportComplete={blocked.Completed}, " +
                 $"message '{blocked.Message}'",
                 shot);

            // Atomicity, and exactly as much of it as this destination can show. The exporter
            // stages each CSV beside its destination and renames it into place, so the interesting
            // case is a staged file that failed at the rename — and a read-only DIRECTORY cannot
            // produce one, because the staging file is refused by the same permission that refuses
            // the destination. So this says "nothing was created", not "a staged file was cleaned
            // up". A probe rather than a Step for that reason: with this destination it has no way
            // to fail, and a check that cannot fail should not be able to redden a run.
            Emit(1, "EXPORT-FAIL", "unexpected", leftBehind.Count == 0 ? "pass" : "finding",
                 leftBehind.Count == 0
                     ? "the blocked destination was left empty — though a read-only directory also " +
                       "refuses the staging file, so this confirms nothing was written rather than " +
                       "that a partial write was rolled back"
                     : $"the blocked destination holds {leftBehind.Count} leftover entr(y/ies): " +
                       string.Join(", ", leftBehind.Select(Path.GetFileName)));
        }
        finally
        {
            // A directory the run cannot delete is the filesystem equivalent of leaving the bench
            // board driving a pin: everything downstream — the next run, the user's `rm -rf` of
            // --out — trips over it. Restore, then check the restore rather than assuming it.
            string? restoreError = null;
            try
            {
                File.SetUnixFileMode(readOnly,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch (Exception ex) { restoreError = ex.Message; }

            Step(1, "EXPORT-FAIL", "cleanup", restoreError is null && CanStillWriteTo(readOnly),
                 restoreError is null
                     ? $"'{readOnly}' is writable again, verified by writing to it"
                     : $"could not restore '{readOnly}' to writable ({restoreError}) — remove it with " +
                       $"chmod u+w before deleting {_out}",
                 null);
        }
    }

    /// <summary>
    /// EXPORT-FAIL <c>keys</c> (#1266): the real dialog, driven only by the keyboard. Return on the form
    /// exports, and Return or Escape on the result page closes the dialog.
    /// </summary>
    private static void RunExportKeysCheck(Window main, int sessionId, string folder)
    {
        var ok = true;
        var evidence = new List<string>();
        string? shot = null;
        foreach (var (key, physical) in new[] { (Key.Enter, PhysicalKey.Enter), (Key.Escape, PhysicalKey.Escape) })
        {
            var vm = new ExportDialogViewModel(sessionId) { ExportFilePath = Path.Combine(folder, $"keys-{key}.csv") };
            var dialog = new ExportDialog { DataContext = vm };
            var closed = false;
            dialog.Closed += (_, _) => closed = true;
            dialog.Show(main);
            Pump();

            PressKey(dialog, Key.Enter, PhysicalKey.Enter);
            var exported = PumpUntil(() => vm.IsExportComplete, TimeSpan.FromSeconds(30)) && vm.ExportSucceeded && !closed;
            Pump();
            shot ??= Capture(dialog, "t1-export-complete");
            // The press closes the window, so there is no window left to send a release to.
            dialog.KeyPress(key, RawInputModifiers.None, physical, null);
            Pump();
            ok &= exported && closed;
            evidence.Add($"Return on the form exported={exported}, {key} on the result page closed the dialog={closed}");
            if (!closed) { dialog.Close(); }
        }
        Step(1, "EXPORT-FAIL", "keys", ok, string.Join("; ", evidence), shot);
    }

    /// <summary>
    /// EXPORT-FAIL <c>spreadsheet</c>: the real dialog that "Open in spreadsheet" shows. It exports with no click and
    /// closes when a program took the workbook. With no such program it stays and says where the file is.
    /// </summary>
    private static void RunOpenInSpreadsheetCheck(Window main, int sessionId, string folder)
    {
        var ok = true;
        var evidence = new List<string>();
        string? shot = null;
        foreach (var hasProgram in new[] { true, false })
        {
            var path = Path.Combine(folder, $"book-{hasProgram}.xlsx");
            string? opened = null;
            var vm = new ExportDialogViewModel(sessionId, openInSpreadsheet: true)
            {
                ExportFilePath = path, OpenFile = file => { opened = file; return Task.FromResult(hasProgram); },
            };
            var dialog = new ExportDialog { DataContext = vm };
            var closed = false;
            dialog.Closed += (_, _) => closed = true;
            dialog.Show(main);
            PumpUntil(() => closed || (opened != null && vm.IsExportComplete), TimeSpan.FromSeconds(30));
            Pump();

            ok &= closed == hasProgram && opened == path && File.Exists(path);
            evidence.Add($"a program for it={hasProgram}: opened={opened == path}, the dialog closed={closed}");
            if (closed) { continue; }

            shot = Capture(dialog, "t1-spreadsheet-no-program");
            dialog.Close();
        }
        Step(1, "EXPORT-FAIL", "spreadsheet", ok, string.Join("; ", evidence), shot);
    }

    /// <summary>Drives one export to <paramref name="destination"/> through the export dialog's own
    /// view model and returns what the dialog would be showing when it finishes.</summary>
    /// <remarks>
    /// A wait that ran out is an error, not a result. Disposing the view model cancels the export's
    /// token, and the caller goes straight on to read the destination and put its permissions back —
    /// so returning here with the command still in flight would have the cleanup racing an export
    /// that is still writing. So on a timeout this waits for the task to actually finish before
    /// returning, and says in the message that the wait ran out; the row fails either way, but it
    /// fails describing what happened rather than reporting whatever the half-finished dialog held.
    /// </remarks>
    private static (bool Completed, bool Succeeded, string? Message) RunExport(int sessionId, string destination)
    {
        using var dialog = new ExportDialogViewModel(sessionId)
        {
            // What BrowseExportPathAsync assigns when the save picker returns a path.
            ExportFilePath = destination,
        };
        var export = dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
        if (!PumpUntil(() => export.IsCompleted && dialog.IsExportComplete, TimeSpan.FromMinutes(2)))
        {
            var settled = PumpUntil(() => export.IsCompleted, TimeSpan.FromMinutes(1));
            return (false, false,
                    $"the export to '{destination}' had not reported a result 2 min after it was " +
                    $"started; the command task {(settled ? "has since finished" : "is STILL running, and " +
                    "anything read from the destination after this is racing it")}");
        }
        Pump();
        return (dialog.IsExportComplete, dialog.ExportSucceeded, dialog.ExportResultMessage);
    }

    private static bool CanStillWriteTo(string directory)
    {
        var probe = Path.Combine(directory, $".probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception) { return false; }
    }
}
