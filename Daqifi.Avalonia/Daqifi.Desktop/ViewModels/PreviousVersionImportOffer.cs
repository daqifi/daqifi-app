using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Avalonia.Threading;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The offer in the bell to import the sessions, profiles and settings of an earlier version (#353,
/// #512): the offer, the progress of the import, and its result, one after the other in one notice.
/// </summary>
internal sealed class PreviousVersionImportOffer(NotificationCenter.Slot notice, SessionStoreGate sessionStore)
{
    private readonly AppLogger _log = AppLogger.Instance;

    /// <summary>
    /// Offers, once, to import sessions left in the machine-wide <c>%ProgramData%\DAQiFi</c>
    /// database (#353). See <see cref="PreviousSessionImport"/>. The check reads both databases, so
    /// it runs off the UI thread; it never throws. Skipped in UI-test mode, whose screenshots must
    /// not depend on what is on the machine.
    /// </summary>
    public async Task CheckAsync()
    {
        if (AppDataPaths.IsTestMode)
        {
            return;
        }

        try
        {
            // Sessions, or saved profiles and settings with no sessions to copy (#512).
            var import = PreviousVersionImport.ForThisPc(App.DatabasePath);
            if (await Task.Run(import.CheckOffer) is { } message)
            {
                Dispatcher.UIThread.Post(() => notice.Show(OfferNotice(import, message)));
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to check for sessions from an earlier version");
        }
    }

    private volatile bool _isImporting;

    /// <summary>
    /// True while sessions from an earlier version are being copied. An app update waits for it
    /// (#513). Settable only so tests can stand in for a running import.
    /// </summary>
    public bool IsImporting
    {
        get => _isImporting;
        set => _isImporting = value;
    }

    /// <summary>
    /// The refusal with the size it needs, so a user knows whether freeing a little space is enough
    /// (#532). Sizes in the same units as the log list and Windows Explorer.
    /// </summary>
    public static string NotEnoughSpaceNotice(long bytesNeeded)
    {
        const double GB = 1024.0 * 1024 * 1024;
        var size = bytesNeeded >= 10 * GB ? $"{bytesNeeded / GB:0} GB"
            : bytesNeeded >= GB ? $"{bytesNeeded / GB:0.#} GB"
            : $"{Math.Max(1, Math.Ceiling(bytesNeeded / (1024.0 * 1024))):0} MB";
        return $"Not enough disk space to import: it needs about {size}.";
    }

    /// <summary>The offer (or a retry after a failure): a short line, Import, and Dismiss.</summary>
    private Notifications OfferNotice(PreviousVersionImport import, string message) => new()
    {
        Message = message,
        ActionText = "Import",
        Action = new AsyncRelayCommand(() => ImportAsync(import)),
        Dismiss = new RelayCommand(() =>
        {
            import.MarkDone();
            notice.Show(null);
        }),
    };

    private void ApplyImportedSessions(ImportOutcome outcome)
    {
        try
        {
            LoggingManager.Instance.ApplyPersistedSessionChanges(outcome.Removed, outcome.Imported);
        }
        catch (Exception ex)
        {
            // The sessions are in the database and show at the next launch.
            _log.Error(ex, "Failed to show imported sessions");
        }
    }

    public async Task ImportAsync(PreviousVersionImport import)
    {
        if (_isImporting)
        {
            return;
        }

        // Claimed for the whole import, so it never overlaps DELETE ALL's purge (#682 review: an
        // import started from the bell while the purge ran reported its session, and the purge then
        // deleted it). Refused, the offer stays in the bell with the reason.
        using var claim = sessionStore.TryBeginImport();
        if (claim is null)
        {
            notice.Show(OfferNotice(import, SessionStoreGate.WaitForDeleteAll));
            return;
        }

        _isImporting = true;
        var shownPercent = -1;
        var finished = false;
        void ShowProgress(double fraction)
        {
            var percent = (int)(fraction * 100);
            // A report still queued when the import ends must not cover the result.
            if (finished || percent == shownPercent) return;
            shownPercent = percent;
            notice.Show(new Notifications { Message = $"Importing sessions… {percent}%" });
        }

        var outcome = new ImportOutcome();
        try
        {
            ShowProgress(0);
            // Created here, on the UI thread, so its callbacks come back to it.
            var progress = new Progress<double>(ShowProgress);
            SettingsImportOutcome settings;
            try
            {
                // Saved profiles and the CSV delimiter first (#512), then the sessions.
                settings = await import.ImportAsync(outcome, progress);
            }
            finally
            {
                finished = true;
                // Even after a failure: sessions finished before it, and partial copies it deleted,
                // must show as they now are.
                ApplyImportedSessions(outcome);
            }

            // Not done while anything is left (a session still recording), or when the check
            // failed and cannot say: offered again next launch.
            if (await Task.Run(import.Sessions.CheckForSessionsToImport) == false)
            {
                import.Sessions.MarkDone();
            }

            // A profiles or settings part that did not finish (an old file locked, say) keeps a
            // retry here, even when no session is left (#512 review).
            notice.Show(settings.Complete
                ? new Notifications { Message = PreviousVersionImport.ResultMessage(outcome.Imported.Count, settings) }
                : OfferNotice(import, PreviousSettingsImport.RetryMessage));
        }
        catch (ImportAlreadyRunningException ex)
        {
            _log.Information(ex.Message);
            notice.Show(OfferNotice(import, "Already importing in another DAQiFi window."));
        }
        catch (NotEnoughDiskSpaceException ex)
        {
            _log.Warning(ex.Message);
            notice.Show(OfferNotice(import, NotEnoughSpaceNotice(ex.BytesNeeded)));
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Importing sessions from an earlier version failed");
            notice.Show(OfferNotice(import, "Couldn't import the sessions."));
        }
        finally
        {
            _isImporting = false;
        }
    }
}
