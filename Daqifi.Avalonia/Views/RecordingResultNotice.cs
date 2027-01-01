using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common.Loggers;
using BreadcrumbLevel = Daqifi.Desktop.Common.Loggers.BreadcrumbLevel;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// The banner about the phone's last recording: that it is being saved, what was saved or why nothing was,
/// and the notices of a recording that runs. Follows the save of a recording that ended.
/// </summary>
/// <param name="isStreaming">Whether the stream goes on. The texts are short then.</param>
/// <param name="postToUiThread">Runs an action on the UI thread.</param>
public sealed partial class RecordingResultNotice(
    Func<bool> isStreaming, Action<Action> postToUiThread) : ObservableObject
{
    /// <summary>
    /// What the last recording produced: the saved session, or why nothing was saved. Shown as a
    /// banner until the next stream starts, so the user knows where the data went.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecordingOutcome))]
    [NotifyPropertyChangedFor(nameof(RecordingOutcomeDetails))]
    [NotifyPropertyChangedFor(nameof(CanTapRecordingOutcome))]
    [NotifyPropertyChangedFor(nameof(RecordingOutcomeTapHelp))]
    private string _recordingOutcome = "";

    /// <summary>
    /// True when the last recording's samples are confirmed in SQLite, so APP LOGS lists it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRecordingSuccess))]
    [NotifyPropertyChangedFor(nameof(ShowRecordingWarning))]
    [NotifyPropertyChangedFor(nameof(CanTapRecordingOutcome))]
    [NotifyPropertyChangedFor(nameof(RecordingOutcomeTapHelp))]
    private bool _recordingSaved;

    /// <summary>
    /// True when the user did not stop the last recording, for example when the connection was lost
    /// (#1283). Its samples can be saved, but its banner must not look like a success.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRecordingSuccess))]
    [NotifyPropertyChangedFor(nameof(ShowRecordingWarning))]
    private bool _recordingEndedEarly;

    /// <summary>
    /// True from the stop of a recording until its samples are confirmed in SQLite (or the wait
    /// for them gives up).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRecordingWarning))]
    private bool _isSavingRecording;

    /// <summary>Whether the banner shows.</summary>
    public bool HasRecordingOutcome => RecordingOutcome.Length > 0;

    /// <summary>The banner's green state: the user stopped the recording, and it is saved.</summary>
    public bool ShowRecordingSuccess => RecordingSaved && !RecordingEndedEarly;

    /// <summary>The banner's amber state: nothing is confirmed saved, or the recording ended early.</summary>
    public bool ShowRecordingWarning => !ShowRecordingSuccess && !IsSavingRecording;

    /// <summary>The notice that a recording started with, or that came during it, and all it has to say.</summary>
    private (string Summary, string Details) _notice = ("", "");

    /// <summary>
    /// The full text of the notice on screen, or an empty text for another result. A stream leaves two
    /// lines for it, and one in landscape, so a tap on the notice shows this.
    /// </summary>
    public string RecordingOutcomeDetails =>
        HasRecordingOutcome && RecordingOutcome == _notice.Summary ? _notice.Details : "";

    /// <summary>Whether a tap on the text of the banner does something: it opens Logged Data or the full text.</summary>
    public bool CanTapRecordingOutcome => RecordingSaved || RecordingOutcomeDetails.Length > 0;

    /// <summary>What the tap does, for a screen reader.</summary>
    public string RecordingOutcomeTapHelp =>
        RecordingSaved ? "Tap to open Logged Data"
        : RecordingOutcomeDetails.Length > 0 ? "Tap to read the full message"
        : "Tap to close the message";

    /// <summary>
    /// Keeps the full text of a notice, and returns the short one, which goes into <see cref="RecordingOutcome"/>.
    /// </summary>
    public string SetNotice(string summary, string details)
    {
        _notice = (summary, details);
        return summary;
    }

    // Advances with each recording and each run: a result of an earlier one does not cover a later banner.
    private int _generation;

    /// <summary>
    /// Removes the last recording's banner for a new run or recording. A save still being confirmed
    /// from the last recording must not overwrite the new one's banner.
    /// </summary>
    public void Clear()
    {
        _generation++;
        BackgroundActivityStatus.BeginRun();
        IsSavingRecording = false;
        RecordingSaved = false;
        RecordingEndedEarly = false;
        RecordingOutcome = "";
    }

    /// <summary>
    /// Raised on the UI thread when the recorder confirms that a stopped recording's samples are
    /// committed to SQLite (review of PR #609).
    /// </summary>
    /// <remarks>
    /// The user can open Logged Data while the banner still says "Saving the recording…", and that
    /// visit reads its APP LOGS snapshot before the commit. The banner is on Live Graph, so nothing
    /// told the open list to re-read: it showed no new recording until a manual Refresh or another
    /// visit. <see cref="Mobile.StorageMobileView"/> listens while it is attached and re-reads the
    /// list in place, without closing a session viewer the user opened meanwhile. Static because the
    /// shell and the Storage pane are siblings that do not know each other; a committed session is an
    /// app-wide fact. Subscribers must unsubscribe, as with <c>AbstractChannel.ScaleResultsRejected</c>.
    /// </remarks>
    internal static event Action? RecordingCommitted;

    /// <summary>
    /// Completes when the last stopped recording's outcome is on screen. Internal for tests.
    /// </summary>
    public Task SaveTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Stops <paramref name="recorder"/> and shows what became of the recording when the samples are saved.
    /// </summary>
    /// <param name="recorder">The recorder of the recording that ends.</param>
    /// <param name="earlyEnd">Why the recording ended when the user did not stop it, or null.</param>
    /// <param name="missing">The devices that are not in the whole recording, such as "Nyquist 1 E898 did not start.", or an empty text.</param>
    internal void Save(IMobileStreamRecorder recorder, string? earlyEnd, string missing = "")
    {
        RecordingSaved = false;
        RecordingEndedEarly = earlyEnd is not null;
        IsSavingRecording = true;
        RecordingOutcome = earlyEnd is null ? "Saving the recording…" : $"{earlyEnd} Saving the recording…";
        var run = BackgroundActivityStatus.LatestRun;
        if (earlyEnd is not null)
        {
            BackgroundActivityStatus.ReportRecordingEndedEarly(new(RecordingOutcome, Saving: true, run));
        }
        var stop = recorder.StopAsync();
        var generation = ++_generation;
        SaveTask = FinishRecordingAsync(stop, generation, earlyEnd, missing, run);
    }

    private async Task FinishRecordingAsync(
        Task<RecordingResult> stop, int generation, string? earlyEnd, string missing, long run)
    {
        RecordingResult result;
        try { result = await stop.ConfigureAwait(false); }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "Mobile: the recording stop failed");
            result = new RecordingResult(null, 0, "an unexpected error occurred");
        }

        var done = new TaskCompletionSource();
        postToUiThread(() =>
        {
            try
            {
                // Before the generation check: a newer stream owns the banner, but this session is
                // in SQLite all the same, and an APP LOGS list read before the commit must show it.
                if (result.IsSaved) { RecordingCommitted?.Invoke(); }
                // Also before it: the Notifications page keeps the result of each recording. The
                // alert outside the app checks the run itself.
                if (earlyEnd is not null)
                {
                    BackgroundActivityStatus.ReportRecordingEndedEarly(
                        new(DescribeEarlyEnd(result, earlyEnd), Saving: false, run));
                }
                // A newer stream has started (or ended) since: its banner wins.
                if (generation != _generation) { return; }
                ShowRecordingResult(result, earlyEnd, missing);
            }
            finally { done.TrySetResult(); }
        });
        await done.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// The recording banner when a save is not confirmed and the stream still runs (review of PR
    /// #1191). It holds in the banner's two lines at 1.3x text, with the next step.
    /// </summary>
    public const string UnconfirmedSaveWhileStreaming = "Save not confirmed. See Logged Data.";

    /// <summary>
    /// The banner of a recording that ended because the storage is almost full, while the stream goes on. The long
    /// text was cut after its reason. It is in the notification and on the Notifications page.
    /// </summary>
    public const string StoppedForStorageWhileStreaming = "Storage full. See Logged Data.";

    /// <summary>The same, when the save is not confirmed. A tap shows the long text.</summary>
    public const string StorageStopNotConfirmedWhileStreaming = "Storage full. Save not confirmed.";

    /// <summary>The same, when no sample came before the stop. A tap shows the long text.</summary>
    public const string StorageStopWithoutSamplesWhileStreaming = "Storage full. No samples saved.";

    /// <summary>
    /// The banner, the notification and the Notifications page of a recording that the user did not
    /// stop (#1283): first why it stopped, then what is saved.
    /// </summary>
    private static string DescribeEarlyEnd(RecordingResult result, string earlyEnd) =>
        $"{earlyEnd} " + (result.IsSaved
            ? $"The {result.CommittedSamples:N0} samples up to then are saved in Logged Data as {result.SessionName}."
            : DescribeUnsaved(result));

    private static string DescribeUnsaved(RecordingResult result) => result.Problem is { } problem
        // With the next step, as every failure on the phone (#1177).
        ? $"The recording could not be confirmed as saved: {problem}. To check it, open Logged Data, IN THIS APP."
        : "No samples arrived, so no session was saved.";

    private void ShowRecordingResult(RecordingResult result, string? earlyEnd, string missing)
    {
        IsSavingRecording = false;
        RecordingSaved = result.IsSaved;
        var storageStop = earlyEnd == StorageAlmostFull && isStreaming()
            ? result switch
            {
                { IsSaved: true } => StoppedForStorageWhileStreaming,
                { Problem: not null } => StorageStopNotConfirmedWhileStreaming,
                _ => StorageStopWithoutSamplesWhileStreaming,
            }
            : null;
        if (storageStop is not null && !result.IsSaved)
        {
            // No tap to Logged Data, because no recording is certain to be there. So a tap shows the whole text.
            _notice = (storageStop, DescribeEarlyEnd(result, StorageAlmostFull));
        }

        RecordingOutcome = result switch
        {
            _ when storageStop is not null => storageStop,
            _ when earlyEnd is not null => DescribeEarlyEnd(result, earlyEnd),
            // REC ended the recording and the stream continues (#1144): the portrait banner then
            // has two lines, and landscape a one-line pill. The long text below was cut there, and
            // the cut removed where the session is (#1194). This text is whole in two lines on a
            // 320 dp phone at 1.3x text; with the sample count it was not. A tap opens Logged Data.
            { IsSaved: true } when isStreaming() =>
                $"{result.SessionName} saved. Open Logged Data.",
            // The notice during the recording said it too, and this one takes its place.
            { IsSaved: true } when missing.Length > 0 =>
                $"{result.SessionName} saved: {result.CommittedSamples:N0} samples. {missing} To see the recording, open Logged Data, IN THIS APP.",
            { IsSaved: true } =>
                $"{result.SessionName} saved: {result.CommittedSamples:N0} samples. To see it, open Logged Data, IN THIS APP.",
            // Short while the stream runs: the banner has two lines then, and the next step was cut
            // (review of PR #1191). The log has the problem.
            { Problem: not null } when isStreaming() => UnconfirmedSaveWhileStreaming,
            _ => DescribeUnsaved(result),
        };
        AppLogger.Instance.AddBreadcrumb(
            "logging",
            result.IsSaved
                ? $"Mobile recording saved as {result.SessionName}, {result.CommittedSamples} samples"
                : $"Mobile recording not confirmed: {result.Problem ?? "no samples"}",
            result.Problem is null ? BreadcrumbLevel.Info : BreadcrumbLevel.Warning);
    }

    /// <summary>Why the check ended a recording. The stream goes on.</summary>
    public const string StorageAlmostFull = "The storage is almost full, so the recording stopped.";

    /// <summary>The text in front of the outcome of a recording that stopped because the app closed.</summary>
    public const string AppClosedRecordingPrefix = "The app was closed, so the recording stopped.";

    /// <summary>
    /// Shows the result of a recording that stopped because the app closed, which <paramref name="previous"/>
    /// gets when it is saved.
    /// </summary>
    public async Task ShowResultOfClosedAppAsync(RecordingResultNotice previous)
    {
        var generation = _generation;
        RecordingSaved = false;
        RecordingEndedEarly = true;
        IsSavingRecording = true;
        RecordingOutcome = $"{AppClosedRecordingPrefix} Saving the recording…";

        await previous.SaveTask;

        // Each stream start advances the generation and clears the banner: that stream owns it now.
        if (generation != _generation) { return; }
        IsSavingRecording = false;
        RecordingSaved = previous.RecordingSaved;
        RecordingOutcome = $"{AppClosedRecordingPrefix} {previous.RecordingOutcome}";
    }

    /// <summary>
    /// Shows that a recording stopped because the process ended (#1181). A stream that the user started
    /// since then owns the banner.
    /// </summary>
    public void ShowCutRecording(string notice)
    {
        if (_generation != 0 || IsSavingRecording) { return; }
        RecordingEndedEarly = true;
        RecordingSaved = true;
        RecordingOutcome = notice;
    }
}
