using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.DiskSpace;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.ViewModels;

/// <summary>What <see cref="LoggingRun"/> needs from the shell: what it tells the user, and the quit.</summary>
internal interface ILoggingRunHost : ILoggingDevicesHost
{
    /// <summary>The recording that a stop is about to close, or null. Call it before the stop.</summary>
    DaqifiViewModel.ClosingRecording? RecordingAboutToClose();

    /// <summary>The SD card logs that a stop is about to end. Call it before the stop.</summary>
    DaqifiViewModel.ClosingSdRecording SdRecordingAboutToClose();

    /// <summary>Shows what became of the recording that a stop closed.</summary>
    void ReportClosedRecording(DaqifiViewModel.ClosingRecording? closed);

    /// <summary>Shows what became of the SD card logs that a stop ended.</summary>
    void ReportClosedSdRecording(DaqifiViewModel.ClosingSdRecording closed);

    /// <summary>Takes the notice of the last recording away: a new run starts.</summary>
    void DismissRecordingOutcome();

    /// <summary>Says that a recording has a channel whose scale expression was refused.</summary>
    void ReportRefusedScaling();

    /// <summary>Tells the user that the session could not be created.</summary>
    void ReportLoggingCouldNotStart(string message);

    /// <summary>The run is open, and no device is commanded yet: the channels have the names that their samples get.</summary>
    void OnRunOpened();

    /// <summary>START and REC can be on or off now.</summary>
    void RefreshCanToggleLogging();

    /// <summary>The devices stopped, so the files on their cards can be listed.</summary>
    void NotifyStreamingStopped();
}

/// <summary>
/// The run: its start, its stop, and whether it records or only shows a preview. It opens and closes
/// the session in <see cref="LoggingManager"/>, commands the devices through
/// <see cref="LoggingDevices"/> and watches the disk. All its members belong to the UI thread; only
/// the device commands and the save of the session row leave it.
/// </summary>
/// <param name="connectedDevices">The connected devices of the shell.</param>
/// <param name="loggingDevices">The mode and the SD state of those devices.</param>
/// <param name="sessionStore">The gate that DELETE ALL claims too.</param>
/// <param name="logger">The app log.</param>
/// <param name="host">The shell.</param>
// Moved from DaqifiViewModel, which passes on the values that the views bind.
internal sealed partial class LoggingRun(
    ObservableCollection<IStreamingDevice> connectedDevices,
    LoggingDevices loggingDevices,
    SessionStoreGate sessionStore,
    IAppLogger logger,
    ILoggingRunHost host) : ObservableObject
{
    private bool _isLogging;

    // Disk-space gating + monitoring (pre-logging check, in-session monitor, low/critical handling)
    // lives in the coordinator (issue #592). Created during window init; null in non-window-init
    // construction paths, so callers null-check it exactly as the previous monitor field was.
    internal DiskSpaceMonitorCoordinator? DiskSpace { get; set; }

    /// <summary>
    /// Gets or sets whether a run is on: the devices stream to the app (a preview or a recording,
    /// see <see cref="IsRecording"/>), or log to their SD cards. The channel, rate, mode and profile
    /// locks read this, because the device streams in a preview too (#845).
    /// <para>
    /// A start records unless <see cref="DaqifiViewModel.ToggleStreamCommand"/> asked for a preview, so every
    /// older writer of this property (the bench rig, the tests) still starts a recording.
    /// </para>
    /// <para>
    /// The getter returns true if the user has toggled logging on, OR if any connected
    /// device reports it is actively logging to its SD card. Reading from device state
    /// ensures the value reflects reality even when SD-card logging was started in a
    /// prior session and the device kept logging across a desktop reconnect. Streaming-
    /// mode state is not tracked here because <c>IsStreaming</c> is not on the
    /// <see cref="IStreamingDevice"/> interface; the streaming path updates state
    /// synchronously through the setter, so the getter only needs to supplement that
    /// with the SD-card signal.
    /// </para>
    /// <para>
    /// The setter is the single entry point for starting/stopping logging: for a recording to
    /// the app it gates startup on available disk space and starts disk-space monitoring, and it
    /// starts or stops streaming (or SD-card logging) on every connected device. It
    /// also raises a change notification so all bindings — the logging toggle, the
    /// "LOGGING ON/OFF" status label, and the LIVE/MODE/RATE header chips — reflect the
    /// current session state.
    /// </para>
    /// <para>
    /// The START button and the REC switch do not write it to start: they call
    /// <see cref="StartRunAsync"/>, the same start with the devices commanded off the UI thread
    /// (#871). A write to this property is synchronous, so its writer sees the outcome at once.
    /// </para>
    /// </summary>
    public bool IsLogging
    {
        get => _isLogging || loggingDevices.IsSdCardLoggingActive;
        set
        {
            // A start from START or REC is still commanding the devices on another thread (#871).
            // A stop now could reach a device before its start does and leave it streaming while
            // the app shows the run as ended, so the stop waits until the start ends, and
            // StartRunAsync then carries it out. A second start is not needed: one is running.
            // A REC during a preview that saves its session row waits the same way (#897).
            if (IsStartingRun)
            {
                _stopAfterStart |= !value;
                OnPropertyChanged(nameof(IsLogging));
                return;
            }

            if (value)
            {
                // A quit is ending the run and closing the window (#1218).
                if (host.IsQuitting)
                {
                    OnPropertyChanged(nameof(IsLogging));
                    return;
                }

                // The device fan-out runs through LoggingFleet, which commands every device and
                // collects the refusals rather than letting the first one decide the outcome (#214).
                // These loops used to be bare: a device whose transport had gone threw
                // DeviceNotConnectedException out of this setter, and because the setter is written
                // both by a click on the toggle AND by the disk-space hard stop's
                // Dispatcher.UIThread.Post, the throw reached the dispatcher and ended the process
                // mid-session. Same ground as #183, one loop further down.
                if (CanStartOnDiskSpace(RecordsToThisComputer, nameof(IsLogging), out var warningShown))
                {
                    ShowRunOn();
                    if (OpenRun(warningShown))
                    {
                        FinishStart(loggingDevices.StartDevices(connectedDevices.ToList()));
                    }
                }

                return;
            }

            Stop();
        }
    }

    /// <summary>Ends the run: closes the session, and stops each device.</summary>
    private void Stop()
    {
        // Before the notification, which clears the elapsed clock.
        var closingSdRecording = host.SdRecordingAboutToClose();
        _isLogging = false;
        // Notify bindings on the normal start/stop path. The toggle is the binding
        // source so it flips on its own, but the "LOGGING ON/OFF" status label and
        // the LIVE/MODE/RATE header chips are consumers that only refresh on this
        // change notification — without it the label goes stale (toggle reads On
        // while the label still says "LOGGING OFF").
        OnPropertyChanged(nameof(IsLogging));
        var closingRecording = host.RecordingAboutToClose();
        // No IsPreview write: LoggingManager puts it back to false itself.
        LoggingManager.Instance.Active = false;
        host.ReportClosedRecording(closingRecording);

        DiskSpace?.StopMonitoring();
        // Before EndRunState, which clears the list.
        var toStop = connectedDevices
            .Where(device => !_leftOutForUpdate.Exists(leftOut => ConnectionManager.IsSameBoard(leftOut, device)))
            .ToList();
        EndRunState();

        var stop = LoggingFleet.Stop(toStop, logger);
        LastStopRefused = stop.AnyRefused;

        // A DEVICE LOGS list the device refused while it streamed can be listed now (#780).
        host.NotifyStreamingStopped();

        // The local session has ended regardless — see LoggingFleet.Stop. A device that
        // would not stop is reported, not obeyed: refusing to end the session over it
        // would leave the user with a toggle that cannot be turned off.
        if (stop.AnyRefused)
        {
            // ...and the toggle only actually moves if the getter stops counting these
            // devices as logging. A refused StopSdCardLogging leaves IsLoggingToSdCard
            // reading true — the command never got through, so the flag is stale, not
            // evidence — and IsSdCardLoggingActive would otherwise put IsLogging
            // straight back to true and spring the switch back ON. See IsKnownToBeSdLogging.
            foreach (var refusal in stop.Refusals)
            {
                loggingDevices.ForgetSdState(refusal.Device);
            }

            host.ReportLoggingProblem(
                "Logging Stopped With Errors",
                "Logging stopped, but these devices did not confirm it:"
                + Environment.NewLine + stop.RefusalSummary);
        }
        else if (closingRecording is null)
        {
            host.ReportClosedSdRecording(closingSdRecording);
        }

        OnPropertyChanged(nameof(IsLogging));
        OnPropertyChanged(nameof(LoggingDevices.IsSdCardLoggingActive));
        host.RefreshCanToggleLogging();

        // For a device that connected during the run and cannot do the mode of the app (#1352).
        loggingDevices.ApplyLoggingModeToDevices();
    }

    /// <summary>
    /// Whether a run that starts now opens a session and saves samples on this computer. A preview
    /// saves none (#845), and in Log to Device mode the samples go to the SD card of the device. The
    /// app has one mode for all devices, so a run is never of both kinds. The same test as the start
    /// in <c>LoggingManager.OnActiveChanged</c>.
    /// </summary>
    private bool RecordsToThisComputer => !_isPreview && LoggingManager.Instance.CurrentMode == LoggingMode.Stream;

    /// <summary>The first step of a start, and of a REC during a preview: the disk-space gate.</summary>
    /// <param name="recording">Whether the run saves samples on this computer (<see cref="RecordsToThisComputer"/>).</param>
    /// <param name="switchedOn">The property that the user switched on. It is announced when the gate refuses, so that its toggle goes back.</param>
    /// <param name="warningShown">True when the gate already showed the low-disk warning.</param>
    /// <returns>False when the start ended here. The reason is already reported.</returns>
    private bool CanStartOnDiskSpace(bool recording, string switchedOn, out bool warningShown)
    {
        // Pre-logging disk-space gate lives in the coordinator: it blocks the start (and shows the
        // appropriate dialog) when the disk is critically low, or warns when low-but-not-critical.
        warningShown = false;
        if (recording && DiskSpace != null)
        {
            var decision = DiskSpace.EvaluateStartLogging();
            if (!decision.CanStart)
            {
                OnPropertyChanged(switchedOn);
                return false;
            }

            warningShown = decision.SuppressInitialWarning;
        }

        return true;
    }

    /// <summary>
    /// The second step of a start: the run reads as on from here. The mode, START WITH AI0 and START
    /// LIVE PREVIEW refuse while it does, so nothing changes the start from now on.
    /// </summary>
    private void ShowRunOn()
    {
        host.DismissRecordingOutcome();
        PreviewWaitsForInput = false;
        _isLogging = true;
        // The label and the header chips refresh only on this notification; see the stop path.
        OnPropertyChanged(nameof(IsLogging));
    }

    /// <summary>
    /// The last step of a start before any device is commanded: the session and the disk-space
    /// monitor.
    /// </summary>
    /// <param name="preSessionWarningShown">From <see cref="CanStartOnDiskSpace"/>.</param>
    /// <returns>False when the start ended here. The reason is already reported.</returns>
    private bool OpenRun(bool preSessionWarningShown)
    {
        // Before Active: the start reads it to decide whether to open a session (#845).
        LoggingManager.Instance.IsPreview = _isPreview;
        LoggingManager.Instance.Active = true;
        // A row StartRunAsync saved ahead of the start and the start did not take (#871).
        LoggingManager.Instance.DiscardPreparedApplicationSession();

        // A start that could not create its session row reports it here rather than throwing,
        // because a throw out of this setter travels through the click on the toggle
        // into the dispatcher and ends the process (#183). Put the toggle back to OFF and say
        // why: without this the toggle reads ON, no device is ever told to stream, and the next
        // stop silently discards a run that never happened.
        if (LoggingManager.Instance.SessionStartFailure is { } sessionStartFailure)
        {
            LoggingManager.Instance.Active = false;
            _isLogging = false;
            EndRunState();
            OnPropertyChanged(nameof(IsLogging));
            host.ReportLoggingCouldNotStart(sessionStartFailure);
            return false;
        }

        if (RecordsToThisComputer)
        {
            DiskSpace?.StartMonitoring(suppressInitialWarning: preSessionWarningShown);
        }

        if (!_isPreview)
        {
            host.ReportRefusedScaling();
        }

        host.OnRunOpened();
        return true;
    }

    /// <summary>
    /// The part of a start that runs on the UI thread after the devices answered: what their
    /// answers mean for the run.
    /// </summary>
    /// <param name="start">What each device did with the start command.</param>
    private void FinishStart(FleetCommandResult start)
    {
        loggingDevices.TakeSdStates(start);
        // A REC during a preview can start a board that the preview left out.
        _leftOutForUpdate.RemoveAll(leftOut => start.Succeeded.Any(device => ConnectionManager.IsSameBoard(leftOut, device)));
        _leftOutForUpdate.AddRange(start.Refusals
            .Where(refusal => refusal.Exception is FirmwareUpdateRunsException)
            .Select(refusal => refusal.Device));

        // Nothing anywhere is recording, so this is not a session — unwind it exactly the
        // way a failed session row does in BeginStart, rather than leaving the toggle ON over a
        // fleet that refused. A start with no devices connected at all is not this: it is
        // the ordinary "arm the session, connect a device next" case and stays ON. Nor is a
        // refused start of late devices: the devices that streamed before still record.
        if (start.EveryDeviceRefused && _runDevices.Count == 0)
        {
            DiskSpace?.StopMonitoring();
            LoggingManager.Instance.Active = false;
            _isLogging = false;
            EndRunState();
            OnPropertyChanged(nameof(IsLogging));
            OnPropertyChanged(nameof(LoggingDevices.IsSdCardLoggingActive));
            // The run is idle now. START and REC were last refreshed while it still read on: the
            // end of a background start refreshes them before this unwind (review of #882).
            host.RefreshCanToggleLogging();
            host.ReportLoggingProblem(
                "Cannot Start Logging",
                "Logging could not be started on any connected device." + Environment.NewLine + start.RefusalSummary);
            // For a device that connected while the start ran, as after a normal stop (#1352).
            loggingDevices.ApplyLoggingModeToDevices();
            return;
        }

        // The devices are commanded on another thread, so the list can change before they answer. If
        // only devices that did not start are connected now, nothing records (#1352). With no device
        // connected at all, the removal of the last one has already asked for the stop.
        _runDevices.UnionWith(start.Succeeded);
        if (_runDevices.Count > 0 && connectedDevices.Count > 0 && !connectedDevices.Any(_runDevices.Contains))
        {
            IsLogging = false;
            host.ReportLoggingProblem(
                "Logging Stopped",
                "Logging stopped, because each device that started is now disconnected."
                + (start.AnyRefused
                    ? Environment.NewLine + "These devices did not start:" + Environment.NewLine + start.RefusalSummary
                    : string.Empty));
            return;
        }

        // A partial refusal keeps the session: the devices that did start are recording,
        // and taking the run away from them because a sibling declined would lose data
        // the user asked for. Say which ones are not in the run and why.
        if (start.AnyRefused)
        {
            host.ReportLoggingProblem(
                "Some Devices Are Not Logging",
                "Logging started, but these devices are not part of it:"
                + Environment.NewLine + start.RefusalSummary);
        }

        loggingDevices.ReportLoweredRates(start);

        OnPropertyChanged(nameof(IsLogging));
        OnPropertyChanged(nameof(LoggingDevices.IsSdCardLoggingActive));
        host.RefreshCanToggleLogging();
    }

    /// <summary>
    /// True while a start from START or REC waits for the devices (#871), or while a REC during a
    /// preview saves its session row (#897). START reads STARTING, and START, REC and Ctrl/Cmd+L are
    /// disabled until the start ends.
    /// </summary>
    [ObservableProperty]
    private bool _isStartingRun;

    partial void OnIsStartingRunChanged(bool value) => host.RefreshCanToggleLogging();

    /// <summary>
    /// The start that <see cref="IsStartingRun"/> marks is a live preview: START, or the restart
    /// after a channel click. Set before <see cref="IsStartingRun"/> goes true.
    /// </summary>
    private bool _startingPreview;

    /// <summary>True while a live preview starts, as <see cref="_startingPreview"/> says.</summary>
    internal bool IsStartingPreview => IsStartingRun && _startingPreview;

    /// <summary>A stop that came while a start was still running. See the IsLogging setter.</summary>
    private bool _stopAfterStart;

    /// <summary>
    /// Runs the device half of <see cref="StartRunAsync"/>. On the Avalonia UI thread it runs on
    /// the thread pool, and the await brings the rest of the start back to the UI thread. Anywhere
    /// else it runs inline, so the start is synchronous there, as the IsLogging setter is: the unit
    /// tests have no Avalonia dispatcher to come back to.
    /// </summary>
    internal Func<Func<FleetCommandResult>, Task<FleetCommandResult>> RunDeviceStart { get; set; } =
        static work => SynchronizationContext.Current is AvaloniaSynchronizationContext
            ? Task.Run(work)
            : Task.FromResult(work());

    /// <summary>
    /// Runs the session-row save of <see cref="StartRunAsync"/> and of a REC during a preview
    /// (<see cref="StartRecordingDuringPreviewAsync"/>), on the same rule as
    /// <see cref="RunDeviceStart"/>: on the thread pool from the Avalonia UI thread, inline anywhere
    /// else.
    /// </summary>
    internal Func<Action, Task> RunSessionSave { get; set; } = static work =>
    {
        if (SynchronizationContext.Current is AvaloniaSynchronizationContext)
        {
            return Task.Run(work);
        }

        work();
        return Task.CompletedTask;
    };

    /// <summary>
    /// A start the user asked for: START, START WITH AI0, START LIVE PREVIEW, and the REC switch
    /// and Ctrl/Cmd+L from idle (#871).
    /// </summary>
    /// <remarks>
    /// The same start as the <see cref="IsLogging"/> setter, but the devices are commanded off the
    /// UI thread. Each device reads its capability document before it starts (see
    /// <c>StreamRate.PrepareStart</c>), and on the bench board
    /// that kept the window frozen for approximately 0.4 s on every start, 1.5 s on the first start
    /// after a connect, and up to the 5 s limit of #547 on a busy device. The order on each device
    /// does not change: capability read, rate cap, then the start.
    /// <para>
    /// A recording also saves its session row off the UI thread, before any device is commanded,
    /// so the session exists before the first sample. The first row in a process held the window
    /// for approximately 90 ms (review of #882).
    /// </para>
    /// </remarks>
    private async Task StartRunAsync()
    {
        // One start at a time: a second fan-out would race the first on the same devices.
        if (IsStartingRun)
        {
            return;
        }

        // A quit is ending the run and closing the window (#1218).
        if (host.IsQuitting)
        {
            RaiseRunStateChanged();
            return;
        }

        var opensSession = RecordsToThisComputer;
        using var storeClaim = opensSession ? ClaimSessionStoreForRecording() : null;
        if ((opensSession && storeClaim is null) || !CanStartOnDiskSpace(opensSession, nameof(IsLogging), out var warningShown))
        {
            return;
        }

        ShowRunOn();
        _stopAfterStart = false;
        _startingPreview = _isPreview;
        IsStartingRun = true;
        FleetCommandResult? start = null;
        try
        {
            if (opensSession)
            {
                await RunSessionSave(LoggingManager.Instance.PrepareApplicationSession);
            }

            if (OpenRun(warningShown))
            {
                // A snapshot taken here: connectedDevices belongs to the UI thread.
                var devices = connectedDevices.ToList();
                start = await RunDeviceStart(() => loggingDevices.StartDevices(devices));
            }
        }
        finally
        {
            IsStartingRun = false;
        }

        if (start is null)
        {
            // OpenRun ended the run and reported why. A stop that came meanwhile has nothing to do.
            return;
        }

        FinishStart(start);

        if (_stopAfterStart && _isLogging)
        {
            IsLogging = false;
        }
    }

    /// <summary>
    /// Why a recording cannot start while DELETE ALL replaces the database (review of #914), or while a
    /// rewrite after a delete writes its result (#1039).
    /// </summary>
    internal const string RecordingWaitsForDeleteAllMessage = "DAQiFi is finishing a delete. Turn REC on again in a few seconds.";

    /// <summary>
    /// Claims the session store for the session row of a recording start (review of #914). The row
    /// is saved on another thread, and DELETE ALL replaces the database file on another thread, so
    /// the two must not overlap: a recording would then record into a deleted session. The start
    /// holds the claim until its session is open; after that, DELETE ALL sees the recording and
    /// refuses. Returns null, and tells the user, while DELETE ALL holds the store.
    /// </summary>
    private IDisposable? ClaimSessionStoreForRecording()
    {
        var claim = sessionStore.TryBeginRecordingStart();
        if (claim is null)
        {
            OnPropertyChanged(nameof(IsRecording));
            host.ReportLoggingProblem("Cannot Start Logging", RecordingWaitsForDeleteAllMessage);
        }
        else
        {
            LoggingManager.Instance.SessionStore = sessionStore;
        }

        return claim;
    }

    /// <summary>
    /// The current or next stream run is a preview: it feeds the live plot and records nothing
    /// (#845). Mirrors <see cref="LoggingManager.IsPreview"/>, which this view model is the desktop's
    /// only writer of; kept here so the getters below never reach the singleton.
    /// </summary>
    private bool _isPreview;

    /// <summary>
    /// The recording was switched on during a preview, so switching it off goes back to that
    /// preview. A recording started from idle stops the stream when it ends, as LOGGING always did.
    /// </summary>
    private bool _recordingReturnsToPreview;

    /// <summary>
    /// The devices that took the start of this run. A device that connects later is not part of the
    /// run until a REC during a preview starts it, so it does not keep the run on when these have
    /// gone (<see cref="DaqifiViewModel.CloseSessionIfNoDeviceIsLeft"/>).
    /// </summary>
    private readonly HashSet<IStreamingDevice> _runDevices = new(ReferenceComparer<IStreamingDevice>.Instance);

    /// <summary>
    /// The devices that this run left out because their firmware was being updated. The stop of the
    /// run does not go to them, also when the update has ended: Core sends the stop of an SD card log
    /// to a device that has started none, and that changes its storage and its stream routing. Compare
    /// with <see cref="ConnectionManager.IsSameBoard"/>: a board that is plugged in again has a new object.
    /// </summary>
    private readonly List<IStreamingDevice> _leftOutForUpdate = [];

    /// <summary>Clears the state of the run. Every path that ends a run calls it.</summary>
    private void EndRunState()
    {
        _runDevices.Clear();
        _leftOutForUpdate.Clear();
        _isPreview = false;
        _recordingReturnsToPreview = false;
        PreviewWaitsForInput = false;
    }

    /// <summary>
    /// True while the run records (#845): a stream with a session open, or a device logging to its
    /// SD card. The REC switch in the Live Graph header and Ctrl/Cmd+L write it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Switching it on from idle starts the stream and records from the first sample: what the
    /// LOGGING switch always did. Switching that recording off stops the stream as well, so a user
    /// who never presses START sees the same app as before.
    /// </para>
    /// <para>
    /// Switching it on during a preview opens a session from that moment, and switching it off
    /// again closes the session and goes back to the preview. The stream does not stop. A device
    /// that came back during the preview starts then (<see cref="StartLateDevicesAsync"/>).
    /// </para>
    /// </remarks>
    public bool IsRecording
    {
        get => IsLogging && !_isPreview;
        set
        {
            if (value == IsRecording)
            {
                OnPropertyChanged();
                return;
            }

            if (!IsLogging)
            {
                // From idle: the stream and the session start together.
                EndRunState();
                _ = StartRunAsync();
                return;
            }

            if (value)
            {
                _ = StartRecordingDuringPreviewAsync();
            }
            else if (_recordingReturnsToPreview)
            {
                StopRecordingKeepStreaming();
            }
            else
            {
                IsLogging = false;
            }
        }
    }

    /// <summary>
    /// True while a stream runs as a preview, with nothing recorded. The header's LIVE chip.
    /// </summary>
    public bool IsPreviewing => IsLogging && _isPreview;

    /// <summary>
    /// Opens a session in the stream that is running, from this moment (#845). The same disk-space
    /// gate and monitor as a recording start from idle; the same report when the session row
    /// cannot be written, after which the preview continues.
    /// </summary>
    /// <remarks>
    /// The session row is saved off the UI thread first, as <see cref="StartRunAsync"/> saves it
    /// (#897): the first row in a process held the window for approximately 70 ms on the bench
    /// board. The session opens only when the row exists. While the row is saved,
    /// <see cref="IsStartingRun"/> is true, so REC, START, the channels and the rate are locked as
    /// during a start, and a stop waits until the save ends.
    /// </remarks>
    private async Task StartRecordingDuringPreviewAsync()
    {
        // One start at a time: the REC that is saving its row is still in progress.
        if (IsStartingRun)
        {
            return;
        }

        // A quit is ending the run and closing the window (#1218).
        if (host.IsQuitting)
        {
            RaiseRunStateChanged();
            return;
        }

        using var storeClaim = ClaimSessionStoreForRecording();
        if (storeClaim is null || !CanStartOnDiskSpace(recording: true, nameof(IsRecording), out var warningShown))
        {
            return;
        }

        host.DismissRecordingOutcome();
        _stopAfterStart = false;
        _startingPreview = false;
        IsStartingRun = true;
        try
        {
            await RunSessionSave(LoggingManager.Instance.PrepareApplicationSession);
        }
        finally
        {
            IsStartingRun = false;
        }

        // A stop came during the save. The run ends, and nothing is recorded.
        if (_stopAfterStart)
        {
            LoggingManager.Instance.DiscardPreparedApplicationSession();
            IsLogging = false;
            return;
        }

        var late = LateDevices();
        if (late.Count > 0)
        {
            FixRecordedNamesOf(late);
        }

        _isPreview = false;
        // Opens the session in the row saved above, or in a new row if a name changed.
        LoggingManager.Instance.IsPreview = false;
        LoggingManager.Instance.DiscardPreparedApplicationSession();
        if (LoggingManager.Instance.SessionStartFailure is { } failure)
        {
            _isPreview = true;
            LoggingManager.Instance.IsPreview = true;
            RaiseRunStateChanged();
            host.ReportLoggingCouldNotStart(failure);
            return;
        }

        _recordingReturnsToPreview = true;
        DiskSpace?.StartMonitoring(warningShown);
        host.ReportRefusedScaling();
        RaiseRunStateChanged();

        if (late.Count > 0)
        {
            await StartLateDevicesAsync(late);
        }
    }

    /// <summary>
    /// The connected devices that have a channel on and do not stream: they connected again during
    /// the preview, or refused its start. The session of a recording lists their channels.
    /// </summary>
    private List<IStreamingDevice> LateDevices()
    {
        var channels = LoggingManager.Instance.SubscribedChannels;
        return connectedDevices
            .Where(device => !_runDevices.Contains(device) && channels.Any(channel => Owns(device, channel)))
            .ToList();
    }

    /// <summary>Not by the serial number alone: two boards can report none (<see cref="AbstractChannel.IsSameDevice"/>).</summary>
    private static bool Owns(IStreamingDevice device, IChannel channel) =>
        device.DataChannels.Any(own => AbstractChannel.IsSameInput(own, channel));

    /// <summary>
    /// Fixes the names of the channels of <paramref name="late"/> before the session reads them, as
    /// the start of a run does (#668, #670).
    /// </summary>
    /// <remarks>
    /// The channels that stream keep the names they have. One of them changes only when a late device
    /// with the same stored serial number, which is a blank one, has a channel with that name: the
    /// samples of the two would share a column.
    /// </remarks>
    private static void FixRecordedNamesOf(IReadOnlyList<IStreamingDevice> late)
    {
        var names = LoggingManager.RecordedNamesFor(
            LoggingManager.Instance.SubscribedChannels,
            channel => late.Any(device => Owns(device, channel)) ? channel.Name : channel.RecordedName);
        foreach (var (channel, name) in names)
        {
            channel.SetRecordedName(name);
        }
    }

    /// <summary>
    /// Starts <paramref name="late"/> for a recording that was switched on during a preview. A
    /// device that connects during a preview does not join it (#894), but a user who switches
    /// recording on wants the data of each device whose channels are on.
    /// </summary>
    /// <remarks>
    /// The session is open already, so the devices that stream record while these start, and get no
    /// command. A device that refuses is reported by name and the recording goes on. The run is
    /// locked as during a start (<see cref="StartRunAsync"/>), and a stop waits until the devices answer.
    /// </remarks>
    private async Task StartLateDevicesAsync(IReadOnlyList<IStreamingDevice> late)
    {
        // Before they answer: if the other devices of the run go meanwhile, the run goes on with these.
        _runDevices.UnionWith(late);
        IsStartingRun = true;
        FleetCommandResult start;
        try
        {
            start = await RunDeviceStart(() => loggingDevices.StartDevices(late));
        }
        finally
        {
            IsStartingRun = false;
        }

        _runDevices.ExceptWith(start.Refusals.Select(refusal => refusal.Device));
        FinishStart(start);

        if (_stopAfterStart && _isLogging)
        {
            IsLogging = false;
        }
    }

    /// <summary>Closes the session and keeps the stream running as a preview (#845).</summary>
    private void StopRecordingKeepStreaming()
    {
        DiskSpace?.StopMonitoring();
        _isPreview = true;
        _recordingReturnsToPreview = false;
        var closingRecording = host.RecordingAboutToClose();
        LoggingManager.Instance.IsPreview = true;
        host.ReportClosedRecording(closingRecording);
        RaiseRunStateChanged();
    }

    /// <summary>Starts a stream that feeds the live plot and records nothing (#845).</summary>
    internal void StartPreview()
    {
        _isPreview = true;
        _ = StartRunAsync();
    }

    /// <summary>
    /// The last stop that the <see cref="IsLogging"/> setter sent was refused by a device, so that
    /// device can still be streaming.
    /// </summary>
    internal bool LastStopRefused { get; private set; }

    /// <summary>
    /// A channel change stopped the preview because it left no input (#1340). Each start and stop
    /// of a run and each change of the connected devices clears it.
    /// </summary>
    internal bool PreviewWaitsForInput { get; set; }

    private void RaiseRunStateChanged()
    {
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(IsPreviewing));
    }

    /// <summary>This app started the run and has not stopped it. <see cref="IsLogging"/> is also true for a device that logs on its own.</summary>
    internal bool IsOn => _isLogging;

    /// <summary>The current or next stream run is a preview.</summary>
    internal bool IsPreview => _isPreview;

    /// <summary>The devices that took the start of this run.</summary>
    internal IReadOnlySet<IStreamingDevice> Devices => _runDevices;
}
