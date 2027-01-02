using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;

// Moved from DaqifiViewModel, which passes on the values that the views bind.

namespace Daqifi.Desktop.ViewModels;

/// <summary>What <see cref="LoggingDevices"/> needs from the shell.</summary>
internal interface ILoggingDevicesHost
{
    /// <summary>A run is on, or a connected device logs to its SD card.</summary>
    bool IsLogging { get; }

    /// <summary>The window is about to close.</summary>
    bool IsQuitting { get; }

    /// <summary>Tells the user, in a dialog and in the bell.</summary>
    void ReportLoggingProblem(string title, string message);

    /// <summary>The mode changed. START needs a channel, and which one depends on the mode.</summary>
    void OnLoggingModeChanged();
}

/// <summary>
/// The connected devices as a run commands them: the one logging mode and SD card format of the app,
/// the start of each device, and which of them log to their SD card.
/// </summary>
/// <param name="connectedDevices">The connected devices of the shell.</param>
/// <param name="notifications">The bell, for a rate that a start lowered.</param>
/// <param name="logger">The app log.</param>
/// <param name="host">The shell.</param>
internal sealed class LoggingDevices(
    ObservableCollection<IStreamingDevice> connectedDevices,
    NotificationCenter notifications,
    IAppLogger logger,
    ILoggingDevicesHost host) : ObservableObject
{
    private SdCardLogFormat _selectedSdCardLogFormat = SdCardLogFormat.Protobuf;

    /// <summary>The <see cref="SelectedLoggingMode"/> in which samples reach the live plot.</summary>
    internal const string StreamToAppMode = "Stream to App";

    /// <summary>The <see cref="SelectedLoggingMode"/> in which samples go to the SD card of the device.</summary>
    internal const string LogToDeviceMode = "Log to Device";

    public string SelectedLoggingMode
    {
        get => IsLogToDeviceMode ? LogToDeviceMode : StreamToAppMode;
        set
        {
            if (SelectedLoggingMode != value)
            {
                var isLogToDeviceMode = value == LogToDeviceMode;
                var deviceMode = isLogToDeviceMode ? DeviceMode.LogToDevice : DeviceMode.StreamToApp;

                // No mode change during a session (#536). SwitchMode stops each device's stream or
                // SD log before it changes the mode, and the CurrentMode write below closes the
                // database session (toward SD) or leaves the run with none (toward streaming) — but
                // nothing turned the toggle OFF, so it read LOGGING ON over a run recording nothing.
                // IsLogging, not only the run of the app: a device still logging to its SD card after a reconnect
                // is a session the toggle shows as ON too. The mode buttons are disabled while a
                // session runs, so this is the backstop for any other route here.
                if (host.IsLogging)
                {
                    // The radio buttons have already moved themselves; they bind IsLogToDeviceMode
                    // one way, so announce both properties to put them back.
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsLogToDeviceMode));
                    host.ReportLoggingProblem(
                        "Cannot Change Logging Mode",
                        "Stop streaming before you change the logging mode.");
                    return;
                }

                // All-or-nothing, and reported rather than thrown (#214). SelectedLoggingMode is a
                // single value for the whole app, so a fleet that cannot all move is put back where
                // it was — that rollback already existed. What did not was surviving it: the setter
                // rethrew afterwards, out of the RelayCommand behind the LOG TO DEVICE radio and
                // into the dispatcher, which ended the process. The rollback had already restored
                // every device by then, so the throw's only remaining effect was to close the app.
                var switched = LoggingFleet.SwitchMode(connectedDevices, deviceMode, logger);
                if (switched.AnyRefused)
                {
                    // The fleet is back in its previous mode, so leave the mode alone
                    // and re-notify. The radio buttons have already moved themselves, and they bind
                    // IsLogToDeviceMode one way, so announce both properties (#578 review); without
                    // IsLogToDeviceMode the drawer kept showing LOG TO DEVICE over a fleet that
                    // stayed in Stream to App.
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsLogToDeviceMode));

                    var report =
                        $"The logging mode was left as \"{SelectedLoggingMode}\" because these devices could not change it:"
                        + Environment.NewLine + switched.RefusalSummary;

                    // A rollback that itself failed makes the sentence above untrue of part of the
                    // fleet, so it is never reported alone. The named device is still in the mode
                    // that was just abandoned.
                    if (switched.Stranded.Count > 0)
                    {
                        report += Environment.NewLine + Environment.NewLine
                            + "These devices could NOT be put back and are still in the mode that was cancelled. "
                            + "Reconnect them before logging again:"
                            + Environment.NewLine + switched.StrandedSummary;
                    }

                    host.ReportLoggingProblem("Cannot Change Logging Mode", report);
                    return;
                }

                IsLogToDeviceMode = isLogToDeviceMode;
                OnPropertyChanged(nameof(IsLogToDeviceMode));
                host.OnLoggingModeChanged();
                LoggingManager.Instance.CurrentMode = isLogToDeviceMode ? LoggingMode.SdCard : LoggingMode.Stream;

                OnPropertyChanged();
            }
        }
    }

    /// <summary>The mode of the app, <see cref="SelectedLoggingMode"/>, as a device takes it.</summary>
    private DeviceMode SelectedDeviceMode => IsLogToDeviceMode ? DeviceMode.LogToDevice : DeviceMode.StreamToApp;

    /// <summary>
    /// Gives the mode of the app to each connected device that is not in it (#1352). A device that
    /// connects, also the same board after a replug, is a new object that starts in Stream to App.
    /// Before this, a recording in Log to Device mode then streamed samples that the app dropped,
    /// and nothing went to the SD card.
    /// </summary>
    /// <remarks>
    /// A WiFi device cannot log to its SD card. The app has one mode for all devices, so it goes back
    /// to Stream to App and says so, the same result as a refused click on LOG TO DEVICE. During a run
    /// the mode does not change: the device is not part of the run, and the end of the run calls this again.
    /// </remarks>
    internal void ApplyLoggingModeToDevices()
    {
        // A switch to Stream to App would stop an SD log that a device still runs on its own.
        if (host.IsQuitting || (host.IsLogging && !IsLogToDeviceMode))
        {
            return;
        }

        var matched = LoggingFleet.MatchMode(connectedDevices, SelectedDeviceMode, logger);
        if (!matched.AnyRefused || host.IsLogging)
        {
            return;
        }

        if (!IsLogToDeviceMode)
        {
            host.ReportLoggingProblem(
                "Cannot Change Logging Mode",
                $"The logging mode is \"{StreamToAppMode}\", but these devices could not change to it:"
                + Environment.NewLine + matched.RefusalSummary);
            return;
        }

        // The setter reports it when a device refuses the way back.
        if (SwitchToStreamToApp())
        {
            host.ReportLoggingProblem(
                "Logging Mode Changed",
                $"The logging mode is now \"{StreamToAppMode}\", because these devices cannot log to their SD card:"
                + Environment.NewLine + matched.RefusalSummary);
        }
    }

    /// <summary>True in the mode in which samples go to the SD card. Only <see cref="SelectedLoggingMode"/> sets it.</summary>
    public bool IsLogToDeviceMode { get; private set; }

    public SdCardLogFormat SelectedSdCardLogFormat
    {
        get => _selectedSdCardLogFormat;
        set
        {
            if (_selectedSdCardLogFormat != value)
            {
                // A device reads the format when its log starts, and the Logging to Device panel shows
                // this value. The box is disabled during a log, so this is the backstop.
                if (host.IsLogging)
                {
                    OnPropertyChanged();
                    return;
                }

                _selectedSdCardLogFormat = value;
                foreach (var device in connectedDevices.ToList())
                {
                    device.SdCardLogFormat = value;
                }
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Puts the app in Stream to App mode through <see cref="SelectedLoggingMode"/>, the setter the
    /// LOGGING MODE buttons write, so the header MODE chip and the drawer show the change and a
    /// device that refuses it is reported. Returns <c>false</c> when the app is still in Log to Device.
    /// </summary>
    internal bool SwitchToStreamToApp()
    {
        if (IsLogToDeviceMode)
        {
            SelectedLoggingMode = StreamToAppMode;
        }

        return !IsLogToDeviceMode;
    }

    /// <summary>
    /// The device half of a start. After the devices started, the session stores the rate each one
    /// streams at, which the start can lower below the rate the user asked for (#980).
    /// </summary>
    /// <param name="devices">A snapshot of the fleet.</param>
    internal FleetCommandResult StartDevices(IReadOnlyList<IStreamingDevice> devices)
    {
        var start = LoggingFleet.Start(devices, SelectedDeviceMode, logger);
        LoggingManager.Instance.RecordStreamingRates(devices);
        foreach (var device in start.Succeeded) { ConnectionManager.Instance.RememberRunningChannelSet(device); }
        return start;
    }

    /// <summary>
    /// The lowered-rate notice in the bell for each device, by serial number, so that the next start
    /// of the device replaces it (#1254).
    /// </summary>
    private readonly Dictionary<string, NotificationCenter.Slot> _loweredRateNotices = [];

    /// <summary>
    /// Tells the user, in the bell, about each device that started at a lower rate than the one
    /// they set (#980). A device lowers its rate during its start to what its enabled channels can
    /// sustain, and before this only the log file said so. The RATE chip shows the lower rate; the
    /// notice says why.
    /// </summary>
    /// <remarks>
    /// One notice per device, for its latest start (#1254): each start that ran removes the
    /// device's earlier notice, and adds a new one only if that start lowered the rate. A device
    /// that disconnects takes its notice with it (<see cref="NotificationCenter.RemoveForMissingDevices"/>).
    /// </remarks>
    internal void ReportLoweredRates(FleetCommandResult start)
    {
        foreach (var device in start.Succeeded)
        {
            var key = device.DeviceSerialNo ?? string.Empty;
            if (!_loweredRateNotices.TryGetValue(key, out var slot))
            {
                _loweredRateNotices[key] = slot = notifications.NewSlot();
            }

            // Removed first, so the notice of a new start goes to the end of the list.
            slot.Show(null);
            if (device.RunningStreamingFrequency < device.StreamingFrequency)
            {
                slot.Show(Notifications.ForDevice(
                    device.DeviceSerialNo,
                    $"{PrivateDetails.InMessage(device.ShortLabel)}: {StreamRate.DescribeLowered(device.StreamingFrequency, device.RunningStreamingFrequency)}"));
            }
        }
    }

    /// <summary>
    /// True when at least one connected device reports it is actively logging to its SD card.
    /// Used by the Live Graph to show a "Logging to Device" status panel in place of the
    /// (necessarily empty) plot, since SD-mode samples never reach the desktop.
    /// </summary>
    public bool IsSdCardLoggingActive => connectedDevices.Any(IsKnownToBeSdLogging);

    /// <summary>
    /// Devices whose last stop command was refused, so what this app last recorded about their
    /// SD-card state is stale rather than informative. Reference identity, because a device's
    /// value hash moves as its fields do. Cleared on the next start and whenever the connected set
    /// changes.
    /// </summary>
    private readonly HashSet<IStreamingDevice> _sdStateUnknownAfterFailedStop =
        new(ReferenceComparer<IStreamingDevice>.Instance);

    /// <summary>
    /// Whether this device is believed to be logging to its SD card.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="IStreamingDevice.IsLoggingToSdCard"/> is the ordinary answer, and reading it is
    /// deliberate: it is what makes the toggle tell the truth after reconnecting to a device that
    /// kept logging across a desktop restart.
    /// </para>
    /// <para>
    /// The exception is a device whose stop command was REFUSED.
    /// <c>AbstractStreamingDevice.StopSdCardLogging</c> clears its flag only after the device
    /// answers, so a refusal leaves the flag reading <c>true</c> — not because the device is known
    /// to be logging, but because the command never got through. Counting that as "actively
    /// logging" makes <see cref="DaqifiViewModel.IsLogging"/> return true straight after an explicit stop, and the
    /// toggle springs back ON: the user turns logging off, is told a device did not confirm, and
    /// watches the switch refuse to move. That is the trap this whole change exists to avoid, so
    /// the stale value is dropped until the app learns something new about that device.
    /// </para>
    /// </remarks>
    internal bool IsKnownToBeSdLogging(IStreamingDevice device)
        => device.IsLoggingToSdCard && !_sdStateUnknownAfterFailedStop.Contains(device);

    /// <summary>
    /// Records that this app no longer knows whether <paramref name="device"/> is logging to its SD
    /// card, because the command that would have told it was refused.
    /// </summary>
    /// <remarks>
    /// Only for a device that is STILL CONNECTED. A logging command can fail by disconnecting — the
    /// wrapper is torn out of the list mid-fan-out, which is the same
    /// mutation <c>LoggingFleet</c>'s snapshot exists to survive — and by the time the refusal is
    /// processed here, <see cref="ForgetDevicesNotIn"/> has already run. An entry added afterwards would therefore never be cleaned up: it does nothing
    /// while the device is gone (the getters only walk connected devices), and if that same wrapper
    /// instance reconnected it would silently suppress the state the device had just reported.
    /// </remarks>
    /// <param name="device">The device whose SD-card state is now unknown.</param>
    internal void ForgetSdState(IStreamingDevice device)
    {
        // Reference identity, matching the set's comparer: a device's value equality moves as its
        // fields do, so Contains() on the collection is not a safe identity test here.
        if (connectedDevices.Any(connected => ReferenceEquals(connected, device)))
        {
            _sdStateUnknownAfterFailedStop.Add(device);
        }
    }

    /// <summary>
    /// Takes the answers to a start. Call it after the start, never before: a device that accepted
    /// it has just told the app what it does, so the doubt that an earlier failed stop left is gone.
    /// One that refused again is still unknown, and its stale flag must not hold the toggle ON.
    /// </summary>
    internal void TakeSdStates(FleetCommandResult start)
    {
        _sdStateUnknownAfterFailedStop.ExceptWith(start.Succeeded);
        foreach (var refusal in start.Refusals)
        {
            ForgetSdState(refusal.Device);
        }
    }

    /// <summary>Drops the devices that are not connected.</summary>
    internal void ForgetDevicesNotIn(HashSet<IStreamingDevice> current) =>
        _sdStateUnknownAfterFailedStop.RemoveWhere(device => !current.Contains(device));
}
