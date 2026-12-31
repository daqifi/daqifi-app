using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The import of an SD card log or a CSV export from the disk of this computer into Logged Data:
/// the claim on the session store, the busy text, and the words for the result.
/// <see cref="DeviceLogsViewModel"/> imports from the card of a device.
/// </summary>
/// <param name="sessionStore">The gate that DELETE ALL claims too (#682).</param>
/// <param name="showBusy">
/// Shows the text and the percentage on the busy Logged Data pane. No text ends the busy state, and with no
/// percentage the bar moves.
/// </param>
/// <param name="logger">The app log.</param>
// Moved from Daqifi.Desktop.ViewModels.DaqifiViewModel.ImportSdCardLogFile, which keeps the file picker.
internal sealed class SdCardLogFileImport(
    SessionStoreGate sessionStore,
    Action<string?, int?> showBusy,
    IAppLogger logger)
{
    /// <summary>The import itself, replaceable in a test. It gets the devices that are connected at its start.</summary>
    internal Func<string, IProgress<ImportProgress>, IReadOnlyCollection<IStreamingDevice>, CancellationToken, Task<SdCardImportResult>>
        ImportFile { get; set; } =
        static (path, progress, connected, ct) =>
            new SdCardSessionImporter(App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>())
                .ImportFromFileAsync(path, progress, ct, connected);

    /// <summary>The UI thread, for the progress. A test can replace it.</summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    /// <summary>Keeps the computer or the phone awake during an import. Settable for the tests.</summary>
    internal IKeepAwake KeepAwake { get; set; } = KeepAwakeOwner.ForThisProcess;

    /// <summary>
    /// Imports the file. Never throws: a failure is an outcome too. The busy state is over when this
    /// returns, so nothing says "Importing" behind the box that shows the outcome.
    /// </summary>
    /// <param name="selectedPath">The file.</param>
    /// <param name="ct">A cancel by the user. The import then leaves nothing.</param>
    /// <returns>What to tell the user, or null after a cancel that left nothing.</returns>
    internal async Task<SdCardOutcome?> ImportAsync(string selectedPath, CancellationToken ct = default)
    {
        // Claimed for the whole import, so it never overlaps DELETE ALL's purge (#682). Before the
        // busy state: that one is of DELETE ALL when the claim is refused.
        using var claim = sessionStore.TryBeginImport();
        if (claim is null)
        {
            return new SdCardOutcome("Cannot Import", SessionStoreGate.WaitForDeleteAll, IsFailure: false);
        }

        using var awake = KeepAwake.Hold();
        // After its Dispose, a late report shows nothing: the pane is free then.
        using var progress = new SdCardLogProgress(
            new SdCardFile { FileName = Path.GetFileName(selectedPath) }, "Importing", place: null,
            (message, percent) => { if (!ct.IsCancellationRequested) { showBusy(message, percent); } },
            update => UiThread.Post(update), TimeProvider.System, isOnThisComputer: true);
        try
        {
            // They give the board of the log its name (#1424). Copied before the pool thread starts,
            // because the UI thread changes the list.
            var connected = ConnectionManager.Instance.ConnectedDevices.ToList();
            var result = await Task.Run(() => ImportFile(selectedPath, progress, connected, ct));

            if (result.SessionPersisted)
            {
                UiThread.App.Invoke(() =>
                {
                    LoggingManager.Instance.AddImportedSession(result.Session);
                });
            }

            // The sample count and any recovery warnings must agree with device imports.
            return SdCardImportReport.DescribeImport(Path.GetFileName(selectedPath), result) with
            {
                ImportedSession = result.SessionPersisted ? result.Session : null,
            };
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            logger.Information("The user cancelled the import of a file.");
            return SdCardImportReport.DescribeCancelledImport(Path.GetFileName(selectedPath), ex, UiThread.App, logger);
        }
        catch (Exception ex) when (SdCardLogParseFailureClassifier.Classify(ex) is { } parseFailure)
        {
            // The parser refused the file. Two things follow from that, and the generic handler
            // below got both wrong (#515).
            //
            // The user is shown the parser's own sentence, which names the offending row and says
            // what is wrong with it. "Please verify the file is a valid SD card log file" is the
            // one thing a user cannot check by eye, and it replaced an explanation the app was
            // already holding.
            //
            // And it is logged at Warning, so it raises no Sentry issue: picking a hand-edited,
            // truncated or non-firmware file is an expected condition, not a fault in this app.
            // Note the import can still reach here having logged its own Warning from
            // SdCardSessionImporter — the parse is lazy, so the refusal surfaces mid-write — and
            // this line is the one that says what the user was told about it.
            logger.Warning(ex, $"SD card log file import refused: {parseFailure.Details}");
            return Failed(ex, parseFailure.BuildUserMessage());
        }
        catch (Exception ex) when (SdCardFailureClassifier.ClassifyLocalStorageFault(ex) is { } storageFault)
        {
            // The session could not be saved on this computer: a full disk, or the database
            // refused the write. The generic handler below told the user to verify the file, which
            // is not the problem (#698). The sentence comes from the classifier the DEVICE LOGS
            // import uses, so the two import paths say the same thing for one fault. Only a full
            // disk is an expected condition (Warning, no Sentry issue).
            if (storageFault.IsExpectedDeviceCondition)
            {
                logger.Warning(ex, $"SD card log file import could not be saved: {storageFault.Guidance}");
            }
            else
            {
                logger.Error(ex, "Error importing SD card log file");
            }

            return Failed(ex, storageFault.Guidance);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException and not EndOfStreamException)
        {
            // This import uses only two files: the one that the user picked, and the database, which
            // reports its faults as above. So this is the picked file, at the first open or at a
            // later one, and it says nothing about what is in the file.
            logger.Warning(ex, "SD card log file import could not read the file");
            return Failed(ex, CannotReadFile);
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Error importing SD card log file");
            return Failed(
                ex,
                "Failed to import the selected file. Please verify the file is a valid SD card log file and try again.");
        }
        finally
        {
            progress.Dispose();
            showBusy(null, null);
        }
    }

    /// <summary>For a file that another program holds open, that is gone, or that the app may not open.</summary>
    internal const string CannotReadFile =
        "The app could not read the file. If another program uses it, close that program and try again. " +
        "If not, make sure that the file is still there and that you have permission to open it.";

    /// <summary>Lists the part of the log that is saved, if any (#1478), and says so before why the import failed.</summary>
    private SdCardOutcome Failed(Exception ex, string message) => new(
        "Import Failed", SdCardImportReport.WithKeptPart(message, KeptImport.AddToList(ex, UiThread.App, logger)), IsFailure: true);
}
