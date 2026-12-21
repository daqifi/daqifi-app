using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;

// Downstream-only (#1224): no upstream counterpart, so no @port markers.

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The Live Graph's notice after a recording ends (#1224): what was saved, and a button that opens
/// it in Logged Data. Downstream-only: upstream said nothing after a recording.
/// </summary>
/// <remarks>
/// The phone says the same in its recording banner (<c>MobileShellViewModel.ShowRecordingResult</c>),
/// with the same rules: "saving" until the sample count is read back from the database, then the
/// count; a warning when the save is not confirmed; and a sentence when no sample arrived. Like the
/// phone's banner (#1133), it stays until the user closes it, opens the session, or starts the
/// next run. A stopped live preview records nothing, so it shows no notice.
/// <para>
/// A recording to the SD card (#1318) shows the same notice with the same steps: "saving" until the
/// device answers after the stop, then "saved", or a warning when it does not answer. It gives no
/// sample count, because the app does not know it.
/// </para>
/// </remarks>
public partial class DaqifiViewModel
{
    /// <summary>The notice when a recording stopped before its first sample.</summary>
    internal const string NoSamplesRecordedNotice = "No samples arrived, so no session was saved.";

    /// <summary>The notice while the device closes its log on the SD card (#1318).</summary>
    internal const string SavingOnSdCardNotice = "Saving the recording on the SD card…";

    /// <summary>
    /// The notice when the device did not answer after the stop. It names the place as the phone's
    /// status line does after such a log.
    /// </summary>
    internal const string SdCardNotConfirmedNotice =
        "Logging stopped, but the device did not confirm that the recording was saved. " +
        "To check it, open Logged Data, DAQiFi SD CARD.";

    /// <summary>The notice's text, or empty when no notice shows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecordingOutcome))]
    private string _recordingOutcome = string.Empty;

    /// <summary>True while the notice shows.</summary>
    public bool HasRecordingOutcome => RecordingOutcome.Length > 0;

    /// <summary>
    /// The notice's amber state: the recording ended and nothing is confirmed saved.
    /// </summary>
    [ObservableProperty]
    private bool _isRecordingOutcomeWarning;

    /// <summary>
    /// The session that the notice's OPEN button opens in Logged Data, or null when there is none
    /// to open (still saving, or nothing was saved).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenRecordingOutcome))]
    [NotifyCanExecuteChangedFor(nameof(OpenRecordingOutcomeCommand))]
    private LoggingSession? _recordingOutcomeSession;

    /// <summary>
    /// The device whose SD card holds the recording, when the notice's OPEN button opens the card's
    /// logs (#1318). Null for a recording to the computer, and while the notice still saves.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenRecordingOutcome))]
    [NotifyPropertyChangedFor(nameof(OpenRecordingOutcomeLabel))]
    [NotifyCanExecuteChangedFor(nameof(OpenRecordingOutcomeCommand))]
    private IStreamingDevice? _recordingOutcomeDevice;

    /// <summary>True when the notice shows its OPEN button.</summary>
    public bool CanOpenRecordingOutcome => RecordingOutcomeSession is not null || RecordingOutcomeDevice is not null;

    /// <summary>The OPEN button's text: it names the place that the button opens.</summary>
    public string OpenRecordingOutcomeLabel => RecordingOutcomeDevice is null ? "OPEN IN LOGGED DATA" : "OPEN SD CARD LOGS";

    /// <summary>
    /// True while the Logged Data pane shows its ON THIS COMPUTER tab, false while it shows the
    /// DAQiFi SD CARD tab. Two-way with the tab's radio button, so OPEN can select the tab that
    /// lists the recording, also when the pane is not attached (review of PR #1244).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDeviceLogsTabSelected))]
    private bool _isComputerLogsTabSelected = true;

    /// <summary>
    /// The other tab's radio button, two-way. Both buttons are bound: the radio group does not
    /// clear the SD card tab when the pane attaches with the computer tab set from here, and the
    /// pane then showed both tabs selected (measured in the capture harness).
    /// </summary>
    public bool IsDeviceLogsTabSelected
    {
        get => !IsComputerLogsTabSelected;
        set => IsComputerLogsTabSelected = !value;
    }

    /// <summary>OPEN is disabled while Logged Data loads or deletes (review of PR #1244).</summary>
    partial void OnIsLoggedDataBusyChanged(bool value) => OpenRecordingOutcomeCommand.NotifyCanExecuteChanged();

    /// <summary>
    /// Counts the notices, so a save confirmed after the user closed the notice, or after the next
    /// run started, does not bring an old notice back.
    /// </summary>
    private int _recordingOutcomeGeneration;

    /// <summary>A recording that a stop is about to close, read before the stop.</summary>
    /// <param name="Session">The session the recording writes to.</param>
    /// <param name="SaveBefore">
    /// <see cref="LoggingManager.LastSessionSave"/> before the stop. The stop replaces it only when
    /// the session had samples, so an unchanged task after the stop means nothing was saved.
    /// </param>
    private sealed record ClosingRecording(LoggingSession Session, Task<long?> SaveBefore);

    /// <summary>
    /// The recording that the stop which follows closes, or null when no stream session records
    /// (a preview, an SD-card run, or no run). Call it before the stop.
    /// </summary>
    private static ClosingRecording? RecordingAboutToClose()
    {
        var manager = LoggingManager.Instance;
        return manager.IsRecording && manager.CurrentMode == LoggingMode.Stream && manager.Session is { } session
            ? new ClosingRecording(session, manager.LastSessionSave)
            : null;
    }

    /// <summary>Shows the notice for a recording that the stop just closed.</summary>
    private void ReportClosedRecording(ClosingRecording? closed)
    {
        if (closed is null)
        {
            return;
        }

        var save = LoggingManager.Instance.LastSessionSave;
        ShowRecordingOutcome(closed.Session, ReferenceEquals(save, closed.SaveBefore) ? null : save);
    }

    /// <summary>
    /// Shows the notice for a closed recording: "saving" until <paramref name="save"/> completes,
    /// then the committed sample count, or a warning when the count is not confirmed. A null
    /// <paramref name="save"/> means the session had no samples and was deleted. Internal so that a
    /// test can give a save that is still pending, or one that fails.
    /// </summary>
    internal void ShowRecordingOutcome(LoggingSession session, Task<long?>? save)
    {
        var generation = ++_recordingOutcomeGeneration;
        if (save is null)
        {
            SetRecordingOutcome(NoSamplesRecordedNotice, warning: true, session: null);
            return;
        }

        SetRecordingOutcome($"Saving {session.Name}…", warning: false, session: null);
        _ = FollowRecordingSaveAsync(save, count =>
        {
            if (generation != _recordingOutcomeGeneration)
            {
                return;
            }

            if (count is { } samples)
            {
                SetRecordingOutcome($"{session.Name} saved: {samples:N0} samples.", warning: false, session);
            }
            else
            {
                // The session is listed all the same; the count is repaired at the next start.
                SetRecordingOutcome(
                    $"{session.Name} could not be confirmed as saved. To check it, open it in Logged Data.",
                    warning: true,
                    session);
            }
        });
    }

    /// <summary>SD card logs that a stop is about to end, read before the stop.</summary>
    /// <param name="Devices">The devices that log to their cards.</param>
    /// <param name="Duration">
    /// The run's time, or null when this app did not start the run: a device that already logged
    /// when it connected started at a time the app does not know.
    /// </param>
    private sealed record ClosingSdRecording(IReadOnlyList<IStreamingDevice> Devices, TimeSpan? Duration);

    /// <summary>
    /// The SD card logs that the stop which follows ends. Call it before the stop. A device that
    /// already ended its own log is not in it, and neither is one that the stop does not tell to end
    /// its log (<see cref="LoggingFleet.Stop"/> reads the mode).
    /// </summary>
    private ClosingSdRecording SdRecordingAboutToClose() => new(
        ConnectedDevices.Where(d => d.Mode == DeviceMode.LogToDevice && IsKnownToBeSdLogging(d)).ToList(),
        _isLogging && _loggingStartedAt is { } start ? LoggingClock.GetElapsedTime(start) : null);

    /// <summary>
    /// Shows the notice for the SD card logs that a stop just ended (#1318). Only for a stop that no
    /// device refused. The stop does not prove that a device got it, so the notice says "saved" only
    /// after each device confirms it (<see cref="IStreamingDevice.ConfirmSdCardLoggingStoppedAsync"/>).
    /// </summary>
    private void ReportClosedSdRecording(ClosingSdRecording closed)
    {
        // A quit closes the window, and a question to the device would only delay its disconnect.
        if (closed.Devices.Count == 0 || _isQuitting)
        {
            return;
        }

        var generation = ++_recordingOutcomeGeneration;
        SetRecordingOutcome(SavingOnSdCardNotice, warning: false, session: null);

        // The next run, or the notice's close button, ends the question: see DismissRecordingOutcome.
        _sdRecordingConfirmation?.Cancel();
        var cancellation = _sdRecordingConfirmation = new CancellationTokenSource();
        _ = FollowSdRecordingAsync(closed.Devices, cancellation.Token, confirmed =>
        {
            if (generation != _recordingOutcomeGeneration)
            {
                return;
            }

            SetRecordingOutcome(
                confirmed ? SavedOnSdCardNotice(closed.Devices.Count, closed.Duration) : SdCardNotConfirmedNotice,
                warning: !confirmed,
                session: null,
                closed.Devices[0]);
        });
    }

    /// <summary>Ends the question to the device when its answer has no notice to go to.</summary>
    private CancellationTokenSource? _sdRecordingConfirmation;

    /// <summary>What the notice says when each device confirmed its log.</summary>
    internal static string SavedOnSdCardNotice(int devices, TimeSpan? duration)
    {
        var saved = devices == 1 ? "Recording saved on the SD card" : $"Recording saved on {devices} SD cards";
        return duration is { } time ? $"{saved} ({LoggingSession.FormatDuration(time)})." : $"{saved}.";
    }

    /// <summary>
    /// Hands <paramref name="onAnswer"/> whether every device confirmed the end of its log. Never
    /// throws: it runs unawaited. As in <see cref="FollowRecordingSaveAsync"/>, the continuation
    /// comes back to the caller's thread.
    /// </summary>
    private static async Task FollowSdRecordingAsync(
        IReadOnlyList<IStreamingDevice> devices, CancellationToken cancellationToken, Action<bool> onAnswer)
    {
        bool confirmed;
        try
        {
            var answers = await Task.WhenAll(devices.Select(d => d.ConfirmSdCardLoggingStoppedAsync(cancellationToken)));
            confirmed = answers.All(answer => answer);
        }
        catch (Exception)
        {
            confirmed = false;
        }

        onAnswer(confirmed);
    }

    private void SetRecordingOutcome(
        string text, bool warning, LoggingSession? session, IStreamingDevice? sdCardDevice = null)
    {
        RecordingOutcomeSession = session;
        RecordingOutcomeDevice = sdCardDevice;
        IsRecordingOutcomeWarning = warning;
        RecordingOutcome = text;
        _appLogger.Information($"Recording notice: {text}");
    }

    /// <summary>The notice's close button; also called when the next run starts.</summary>
    [RelayCommand]
    private void DismissRecordingOutcome()
    {
        _recordingOutcomeGeneration++;
        _sdRecordingConfirmation?.Cancel();
        _sdRecordingConfirmation = null;
        RecordingOutcomeSession = null;
        RecordingOutcomeDevice = null;
        IsRecordingOutcomeWarning = false;
        RecordingOutcome = string.Empty;
    }

    /// <summary>
    /// The notice's OPEN button: shows Logged Data, on its ON THIS COMPUTER tab, with the saved
    /// session selected and on the plot. After a recording to the SD card it shows the DAQiFi SD CARD
    /// tab, for the device that recorded, and that tab reads the card again (#1318).
    /// </summary>
    /// <remarks>
    /// Disabled while Logged Data loads or deletes a session, as a click on a row is (the busy
    /// overlay). Before, OPEN then closed the notice and loaded nothing, and the other session
    /// stayed on the plot (review of PR #1244). The button comes back when the load ends.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanRunOpenRecordingOutcome))]
    private void OpenRecordingOutcome()
    {
        if (!CanRunOpenRecordingOutcome())
        {
            return;
        }

        var session = RecordingOutcomeSession;
        var sdCardDevice = RecordingOutcomeDevice;
        DismissRecordingOutcome();
        if (sdCardDevice is not null)
        {
            OpenSdCardLogs(sdCardDevice);
            return;
        }

        IsComputerLogsTabSelected = true;
        SelectedIndex = LoggedDataTabIndex;

        // Deleted in Logged Data since the notice showed: the tab is enough.
        if (session is null || !LoggingSessions.Contains(session))
        {
            return;
        }

        // A search that hides the session would leave it on the plot with no row selected.
        if (_sessionSearchMatches is { } matches && !matches.Contains(session))
        {
            ClearSessionSearch();
        }

        DisplayLoggingSessionCommand.Execute(session);
    }

    private void OpenSdCardLogs(IStreamingDevice device)
    {
        // A device that is gone since leaves the tab as it is: the tab says what is connected.
        if (DeviceLogsViewModel is { } logs)
        {
            if (logs.ConnectedDevices.Contains(device))
            {
                logs.SelectedDevice = device;
            }

            logs.MarkFilesStale();
        }

        IsDeviceLogsTabSelected = true;
        SelectedIndex = LoggedDataTabIndex;
    }

    private bool CanRunOpenRecordingOutcome() => CanOpenRecordingOutcome && !IsLoggedDataBusy;
}
