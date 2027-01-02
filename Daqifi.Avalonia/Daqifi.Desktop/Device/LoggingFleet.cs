using Avalonia.Threading;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Desktop.Device;

/// <summary>
/// One device's refusal of a logging command, in the terms the UI reports it.
/// </summary>
/// <param name="Device">
/// The device that declined. Carried so a caller can act on the device itself and not just say
/// its name — the stop path uses it to record that what it last knew about that device's SD state
/// is now stale.
/// </param>
/// <param name="DeviceName">
/// The device the command was issued against, named the way the rest of the UI names it.
/// </param>
/// <param name="Exception">The failure the device (or the wrapper) raised.</param>
// Downstream-only: no upstream counterpart. Upstream WPF issues these commands from the property
// setters directly and has the same crash.
public sealed record DeviceCommandRefusal(IStreamingDevice Device, string DeviceName, Exception Exception)
{
    /// <summary>
    /// The sentence shown to the user: the device, what occurred and what to do. Not Core's own text,
    /// which is written for a developer ("StartStreaming cannot run because the device's message
    /// reader is stopped …", #1439). The app log has it, with the exception.
    /// </summary>
    public string Description => $"{DeviceName}: {FailureText.DescribeWithDetails(Exception)}";
}

/// <summary>
/// What happened when one command was fanned out over the connected fleet.
/// </summary>
/// <param name="Succeeded">The devices that accepted the command.</param>
/// <param name="Refusals">The devices that declined it, and why.</param>
public sealed record FleetCommandResult(
    IReadOnlyList<IStreamingDevice> Succeeded,
    IReadOnlyList<DeviceCommandRefusal> Refusals)
{
    /// <summary>
    /// Devices a rollback could not put back, and why — so they are left in a mode the UI is
    /// about to stop claiming they are in. Only <see cref="LoggingFleet.SwitchMode"/> rolls back,
    /// so this is always empty for a start or a stop.
    /// </summary>
    /// <remarks>
    /// Reported rather than swallowed because the device is not where the app says it is. The next
    /// <see cref="LoggingFleet.Start"/> tries to move it again, and refuses it if it will not move.
    /// </remarks>
    public IReadOnlyList<DeviceCommandRefusal> Stranded { get; init; } = [];

    /// <summary>True when at least one device declined the command.</summary>
    public bool AnyRefused => Refusals.Count > 0;

    /// <summary>The stranded-device sentences, newline-joined.</summary>
    public string StrandedSummary => string.Join(Environment.NewLine, Stranded.Select(r => r.Description));

    /// <summary>
    /// True when the command was issued to at least one device and every one of them declined —
    /// the case where carrying on would leave the app claiming to do something that is not
    /// happening anywhere. An empty fleet is NOT this: nothing refused, there was simply nobody
    /// to ask.
    /// </summary>
    public bool EveryDeviceRefused => Refusals.Count > 0 && Succeeded.Count == 0;

    /// <summary>The refusal sentences, newline-joined, for a notification or dialog body.</summary>
    public string RefusalSummary => string.Join(Environment.NewLine, Refusals.Select(r => r.Description));
}

/// <summary>
/// Issues a logging command to every connected device and reports what each of them did, instead
/// of letting the first refusal decide the outcome for the whole fleet.
/// </summary>
/// <remarks>
/// <para>
/// This exists because of issue #214. <c>DaqifiViewModel.IsLogging</c> and
/// <c>DaqifiViewModel.SelectedLoggingMode</c> drove the fleet from bare loops inside UI property
/// setters, and every device call in those loops can throw: Core raises
/// <see cref="Daqifi.Core.Device.DeviceNotConnectedException"/> the moment a transport is gone
/// (daqifi-core#395), <see cref="Daqifi.Core.Device.SdCard.SdCardNotPresentException"/> and
/// <see cref="Daqifi.Core.Device.SdCard.SdCardBusyException"/> for a missing or wedged card, and
/// the app's own <see cref="AbstractStreamingDevice.SwitchMode"/> refuses SD logging on anything
/// that is not USB. A throw out of a property setter reaches
/// <c>Dispatcher.UIThread.UnhandledException</c>, which <c>App.OnDispatcherUnhandledException</c>
/// only logs — it never sets <c>Handled</c> — so the process ends mid-session. Same ground as
/// #183, one loop further down; <c>LoggingManager</c> carries the note.
/// </para>
/// <para>
/// The decision this class encodes is that <b>a fleet is not an all-or-nothing unit for
/// start/stop</b>. One device refusing to start or stop says nothing about the others, so the
/// others are commanded anyway and the refusals are collected and reported together. The caller
/// then decides what the result means for the session — see
/// <see cref="FleetCommandResult.EveryDeviceRefused"/>, which is the one outcome that has to
/// unwind the session, because nothing is recording.
/// </para>
/// <para>
/// A mode switch is different and stays all-or-nothing: <c>SelectedLoggingMode</c> is a single
/// value for the whole app and the UI has no way to show half a fleet in each mode, so a fleet
/// that cannot all move is put back where it was. That rollback already existed; what did not was
/// surviving it.
/// </para>
/// <para>
/// Every method takes a snapshot of the device collection before iterating. The live collection is
/// <c>DaqifiViewModel.ConnectedDevices</c>, and a command that surfaces as a lost connection tears
/// its own device out of it through <c>ConnectionManager.Disconnect</c> — which ended the old
/// loops with <c>InvalidOperationException: Collection was modified</c>, the same process death
/// wearing a message about nothing.
/// </para>
/// </remarks>
// Downstream-only: no upstream counterpart.
public static class LoggingFleet
{
    /// <summary>
    /// Starts logging on every device in <paramref name="mode"/>, the mode the app shows.
    /// </summary>
    /// <remarks>
    /// A device in the other mode is moved first, and one that cannot move is refused. It never
    /// starts in its own mode: a device that streams while the app is in Log to Device mode records
    /// nowhere, because the app drops its samples and nothing goes to the SD card (#1352).
    /// <para>
    /// The device whose firmware is updated is refused, and the others start. The update can still
    /// download its package then, and Core stops a stream of the device before it writes: the
    /// recording ended with no word, and the app went on to show it.
    /// </para>
    /// <para>
    /// The devices that stream to the app start at the same time (<see cref="StartTogether"/>), because one recording holds
    /// them all. Each log on an SD card is a recording of its own, so those start one after the other.
    /// </para>
    /// </remarks>
    /// <param name="devices">The connected fleet. Enumerated once, up front.</param>
    /// <param name="mode">The mode of the app.</param>
    /// <param name="appLogger">Logger for the per-device diagnostics.</param>
    public static FleetCommandResult Start(
        IEnumerable<IStreamingDevice> devices,
        DeviceMode mode,
        IAppLogger appLogger)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(appLogger);

        const string what = "start logging on";
        var fleet = devices.ToList();
        // On the UI thread they start one after the other: a device can need that thread during its start.
        if (mode != DeviceMode.StreamToApp || SynchronizationContext.Current is AvaloniaSynchronizationContext)
        {
            return Issue(fleet, appLogger, what, device => StartOne(device, mode, static () => false));
        }

        var failures = StartTogether.Run(fleet, (device, waitForOthers) => StartOne(device, mode, waitForOthers));
        var results = fleet.Zip(failures).ToList();
        return new FleetCommandResult(
            [.. results.Where(result => result.Second is null).Select(result => result.First)],
            [.. results.Where(result => result.Second is not null).Select(result => Refuse(result.First, result.Second!, appLogger, what))]);
    }

    private static void StartOne(IStreamingDevice device, DeviceMode mode, Func<bool> waitForOthers)
    {
        if (ConnectionManager.Instance.IsDeviceBeingUpdated(device))
        {
            throw new FirmwareUpdateRunsException();
        }

        if (device.Mode != mode)
        {
            device.SwitchMode(mode);
        }

        if (mode == DeviceMode.StreamToApp)
        {
            device.InitializeStreaming(waitForOthers);
        }
        else
        {
            device.StartSdCardLogging();
        }
    }

    /// <summary>Why the device whose firmware is updated does not start.</summary>
    internal const string FirmwareUpdateRunsMessage =
        "Its firmware is being updated. Wait until the update finishes, and then start again.";

    /// <summary>
    /// Moves each device that is not in <paramref name="mode"/> to it, and leaves the others alone.
    /// A new device object always starts in Stream to App, so this gives it the mode of the app.
    /// </summary>
    /// <remarks>No rollback, unlike <see cref="SwitchMode"/>: the caller decides what a refusal means.</remarks>
    /// <param name="devices">The connected fleet. Enumerated once, up front.</param>
    /// <param name="mode">The mode of the app.</param>
    /// <param name="appLogger">Logger for the per-device diagnostics.</param>
    public static FleetCommandResult MatchMode(
        IEnumerable<IStreamingDevice> devices,
        DeviceMode mode,
        IAppLogger appLogger)
        => Issue(devices.Where(device => device.Mode != mode), appLogger, $"set {mode} logging mode on",
            device => device.SwitchMode(mode));

    /// <summary>
    /// Stops logging on every device, each in whichever mode it is currently in. Not on the device
    /// whose firmware is updated now: the update owns its connection. The caller leaves out a device
    /// that <see cref="Start"/> refused for an update that has ended since.
    /// </summary>
    /// <remarks>
    /// A refusal here is reported but changes nothing: the app's own session ends either way. A
    /// device that will not stop is usually one that is already gone, and refusing to end the
    /// local session over it would strand the user with a toggle they cannot turn off.
    /// </remarks>
    /// <param name="devices">The connected fleet. Enumerated once, up front.</param>
    /// <param name="appLogger">Logger for the per-device diagnostics.</param>
    public static FleetCommandResult Stop(IEnumerable<IStreamingDevice> devices, IAppLogger appLogger)
        => Issue(devices.Where(device => !ConnectionManager.Instance.IsDeviceBeingUpdated(device)), appLogger, "stop logging on", device =>
        {
            if (device.Mode == DeviceMode.StreamToApp)
            {
                device.StopStreaming();
            }
            else if (device.Mode == DeviceMode.LogToDevice)
            {
                device.StopSdCardLogging();
            }
        });

    /// <summary>
    /// Ends the stream of every device, and nothing else: unlike <see cref="Stop"/>, it leaves a log on an SD card alone.
    /// </summary>
    public static FleetCommandResult StopStreams(IEnumerable<IStreamingDevice> devices, IAppLogger appLogger)
        => Issue(devices, appLogger, "stop the stream of", device => device.StopStreaming());

    /// <summary>
    /// Moves the whole fleet to <paramref name="mode"/>, or puts it back where it was.
    /// </summary>
    /// <remarks>
    /// All-or-nothing, for the reason given on the class: there is one <c>SelectedLoggingMode</c>
    /// for the app. On any refusal every device that did move is moved back, and a rollback that
    /// itself fails is logged and does not stop the rest of the rollback — the alternative is
    /// abandoning the remaining devices in a mode the UI is about to stop claiming they are in.
    /// </remarks>
    /// <param name="devices">The connected fleet. Enumerated once, up front.</param>
    /// <param name="mode">The mode to move every device to.</param>
    /// <param name="appLogger">Logger for the per-device diagnostics.</param>
    /// <returns>
    /// A result whose <see cref="FleetCommandResult.Succeeded"/> is empty when the switch was
    /// rolled back, so a caller can treat "no refusals" as "the fleet moved".
    /// </returns>
    public static FleetCommandResult SwitchMode(
        IEnumerable<IStreamingDevice> devices,
        DeviceMode mode,
        IAppLogger appLogger)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(appLogger);

        var fleet = devices.ToList();
        var originalModes = fleet.ToDictionary(
            device => device,
            device => device.Mode,
            ReferenceComparer<IStreamingDevice>.Instance);

        var moved = new List<IStreamingDevice>();
        var refusals = new List<DeviceCommandRefusal>();

        foreach (var device in fleet)
        {
            try
            {
                device.SwitchMode(mode);
                moved.Add(device);
            }
            catch (Exception ex)
            {
                appLogger.Warning(ex, $"{Describe(device)} refused the switch to {mode} logging mode.");
                refusals.Add(new DeviceCommandRefusal(device, Describe(device), ex));

                // One refusal settles it for everyone, so there is nothing to gain by asking the
                // rest and a partially-moved fleet to unwind if we did.
                break;
            }
        }

        if (refusals.Count == 0)
        {
            return new FleetCommandResult(moved, refusals);
        }

        var stranded = new List<DeviceCommandRefusal>();

        foreach (var (device, originalMode) in originalModes)
        {
            if (device.Mode == originalMode)
            {
                continue;
            }

            try
            {
                device.SwitchMode(originalMode);
            }
            catch (Exception rollbackException)
            {
                // Recorded, not just logged. The rollback is what entitles the caller to say the
                // fleet was left alone, and a device that would not go back makes that untrue —
                // it stays in the new mode, which the UI is not showing.
                appLogger.Warning(
                    rollbackException,
                    $"Failed to roll back logging mode for {Describe(device)}; it is stranded in {device.Mode}.");
                stranded.Add(new DeviceCommandRefusal(device, Describe(device), rollbackException));
            }
        }

        // Carry on through the whole loop above rather than returning on the first failure: the
        // devices after a stranded one can still be put back, and abandoning them would strand
        // more of the fleet than actually refused.
        return new FleetCommandResult([], refusals) { Stranded = stranded };
    }

    /// <summary>
    /// The shared fan-out: snapshot, command each device, keep going past a refusal, collect.
    /// </summary>
    /// <param name="devices">The connected fleet.</param>
    /// <param name="appLogger">Logger for the per-device diagnostics.</param>
    /// <param name="what">
    /// What was being attempted, for the log line — "start logging on" / "stop logging on".
    /// </param>
    /// <param name="command">The command to issue to one device.</param>
    private static FleetCommandResult Issue(
        IEnumerable<IStreamingDevice> devices,
        IAppLogger appLogger,
        string what,
        Action<IStreamingDevice> command)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(appLogger);

        var succeeded = new List<IStreamingDevice>();
        var refusals = new List<DeviceCommandRefusal>();

        foreach (var device in devices.ToList())
        {
            try
            {
                command(device);
                succeeded.Add(device);
            }
            catch (Exception ex)
            {
                refusals.Add(Refuse(device, ex, appLogger, what));
            }
        }

        return new FleetCommandResult(succeeded, refusals);
    }

    private static DeviceCommandRefusal Refuse(IStreamingDevice device, Exception ex, IAppLogger appLogger, string what)
    {
        // Warning, not Error: a device declining a command is a device/environmental
        // condition the app cannot prevent (no card, no link, wrong transport), and the
        // repo routes those away from Sentry — same rule SdCardFailureClassifier applies.
        appLogger.Warning(ex, $"Could not {what} {Describe(device)}.");
        return new DeviceCommandRefusal(device, Describe(device), ex);
    }

    /// <summary>
    /// How a device is named to the user: its short label (<see cref="DeviceLabels.For"/>), the name
    /// the device tile, the drawer and the Channels pane show (issue #816), so a refusal names the
    /// device the way the user is already looking at it.
    /// </summary>
    private static string Describe(IStreamingDevice device)
    {
        var name = DeviceLabels.For(device);
        // The text goes to the log too.
        return string.IsNullOrWhiteSpace(name) ? "Device" : PrivateDetails.InMessage(name);
    }
}
