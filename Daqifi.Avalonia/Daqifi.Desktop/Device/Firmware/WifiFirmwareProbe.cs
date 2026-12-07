// Extracted from Daqifi.Desktop/ViewModels/DaqifiViewModel.cs (the "WiFi firmware probe" region).
//
// DO NOT manually delete the `// @port:` markers — they link symbols back to
// the correspondence map.

using System.Collections.ObjectModel;
using Avalonia.Threading;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Models;
using Microsoft.Extensions.Logging;
using IWifiChipInfoProvider = Daqifi.Core.Firmware.IWifiChipInfoProvider;

namespace Daqifi.Desktop.Device.Firmware;

/// <summary>
/// The connect-time WiFi module probe: reads the WINC firmware version of each connected USB
/// device once per connection, shows the result on the device, and keeps the "WiFi module firmware
/// out of date" notices in step with it. A flash cancels the probe and waits for it to stop
/// (<see cref="QuiesceAsync"/>) before it touches the device.
/// </summary>
/// <remarks>
/// Owned by the shell view model, which passes in the few things the probe reads or writes. The
/// probe holds its own state: the once-per-connection cache, the cancellation source, the
/// single-flight guard and the running task.
/// </remarks>
public sealed class WifiFirmwareProbe
{
    private readonly ConnectionManager _connectionManager;
    private readonly ObservableCollection<Notifications> _notifications;
    private readonly Action _refreshNotificationCount;
    private readonly Func<bool> _isDebugModeEnabled;
    private readonly Func<bool> _isFirmwareUploading;
    private readonly Action _probeResultApplied;
    private readonly IAppLogger _appLogger;

    /// <summary>
    /// The same <see cref="Microsoft.Extensions.Logging"/> logger handed to the firmware
    /// coordinator, so the connect-time probe reports through the same channel the during-a-flash
    /// probe does rather than discarding Core's per-attempt diagnostics.
    /// </summary>
    private readonly ILogger _firmwareLogger;

    /// <summary>
    /// Keys (serial number, falling back to COM port) of USB devices whose WiFi firmware
    /// has already been probed this connection. Prevents the connect-time probe — which
    /// powers on the WiFi module and can take several seconds — from re-running on every
    /// UI refresh. Entries are pruned when their device disconnects. Case-insensitive to
    /// match the casing used elsewhere for serial numbers / COM keys.
    /// </summary>
    private readonly HashSet<string> _checkedDevices = new(StringComparer.OrdinalIgnoreCase);

    // Cancels an in-flight WiFi firmware probe. A probe powers on the WiFi module and runs a
    // multi-second SCPI exchange; if a firmware flash starts while one is in flight it corrupts
    // the bootloader handshake, so the flash commands cancel it before touching the device.
    private CancellationTokenSource? _cts;

    // Guards against overlapping probes. CheckAsync is fire-and-forget from the
    // ConnectedDevices change handler (UI thread); a second change firing before the first probe's
    // awaits finish would race on the cache / dispose the in-flight CTS out from under it.
    // 0 = idle, 1 = a probe pass is running. Interlocked single-flight guard (see CheckAsync).
    private int _inProgress;

    // The currently-running probe task (null when none). A flash awaits this after cancelling so an
    // in-flight POWer:STATe 1 / GETChipInfo? exchange is fully unwound before the device enters WiFi
    // update mode — cancelling the token alone does NOT abort an SCPI write already on the wire, and
    // any byte that lands while the WINC is bridging corrupts the program (bricks the module).
    private Task? _probeTask;

    /// <summary>
    /// How the probe asks "am I on the UI thread?". Nothing in the app replaces it. It is not
    /// <c>readonly</c> so that a test which drives the probe through the shell view model can
    /// replace it by reflection (the same reason as <c>DatabaseLogger._marshalToUiThread</c>); a
    /// test that builds the probe itself passes it to the constructor. The default is the
    /// <c>Dispatcher.UIThread.CheckAccess()</c> call the probe has always made, at the same two
    /// points, so the shipping path does not change. The lambda reads the dispatcher only when it
    /// runs, so making the probe does not touch it.
    ///
    /// <para>The seam is necessary. Outside a running Avalonia application the dispatcher binds to
    /// the first thread that touches it and is never pumped. In the full test suite another test
    /// touches it first, so the probe takes the <c>InvokeAsync</c> branch, which never completes:
    /// without this seam, <c>WifiChipInfoRetryStatusTests</c>' connect-time test timed out after
    /// 10 s (run alone, it passed). With an answer of "yes", the test runs the real probe on a thread
    /// that stands in for the UI thread, and shows that the probe does not write the firmware status
    /// line (issue #308, #241).</para>
    /// </summary>
    private Func<bool> _checkUiThreadAccess;

    /// <param name="connectionManager">Where the connected devices, and the device being updated, are read.</param>
    /// <param name="notifications">The shell's notification list, which holds the WiFi module notices.</param>
    /// <param name="refreshNotificationCount">Re-syncs the shell's notification badge after a notice is added or removed.</param>
    /// <param name="isDebugModeEnabled">The probe is debug-gated: it does nothing while this is false.</param>
    /// <param name="isFirmwareUploading">The probe never runs, or keeps running, while a flash is in progress.</param>
    /// <param name="probeResultApplied">Runs after a device's result lands, so the FLASH WIFI button re-evaluates.</param>
    /// <param name="appLogger">The app log.</param>
    /// <param name="firmwareLogger">Core's per-attempt diagnostics for the chip-info query.</param>
    /// <param name="checkUiThreadAccess">Test seam; see <see cref="_checkUiThreadAccess"/>.</param>
    public WifiFirmwareProbe(
        ConnectionManager connectionManager,
        ObservableCollection<Notifications> notifications,
        Action refreshNotificationCount,
        Func<bool> isDebugModeEnabled,
        Func<bool> isFirmwareUploading,
        Action probeResultApplied,
        IAppLogger appLogger,
        ILogger firmwareLogger,
        Func<bool>? checkUiThreadAccess = null)
    {
        _connectionManager = connectionManager;
        _notifications = notifications;
        _refreshNotificationCount = refreshNotificationCount;
        _isDebugModeEnabled = isDebugModeEnabled;
        _isFirmwareUploading = isFirmwareUploading;
        _probeResultApplied = probeResultApplied;
        _appLogger = appLogger;
        _firmwareLogger = firmwareLogger;
        _checkUiThreadAccess = checkUiThreadAccess ?? (static () => Dispatcher.UIThread.CheckAccess());
    }

    /// <summary>
    /// Starts a probe pass and tracks the running task so a subsequent flash can await it draining
    /// (see <see cref="QuiesceAsync"/>) — that tracking is load-bearing for the "no SCPI on the
    /// bridging WINC during a flash" guarantee. All probe-start paths in the app go through here,
    /// never a bare <see cref="CheckAsync"/>.
    /// </summary>
    public void Start()
    {
        var probe = CheckAsync();
        // The re-entrancy guard returns an already-completed task when a probe is in progress; only
        // track a task that actually started so the flash's quiesce awaits the real probe.
        if (!probe.IsCompleted)
        {
            _probeTask = probe;
        }
    }

    /// <summary>
    /// Probes the WiFi module firmware for each connected USB device and flags any whose
    /// firmware is below <see cref="FirmwareUpdateServiceOptions.DefaultMinimumSupportedWifiFirmwareVersion"/> — or whose
    /// chip info cannot be read (<c>SYSTem:COMMunicate:LAN:GETChipInfo?</c> fails) — as needing a
    /// WiFi-only flash. The probe powers on the WiFi module (<c>SYSTem:POWer:STATe 1</c>) and is run at
    /// most once per device connection. Only USB-connected serial devices can be probed or flashed.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.CheckWifiFirmwareAsync
    public async Task CheckAsync()
    {
        // Single-flight the probe: a second ConnectedDevices change before this one's awaits finish
        // would race on _checkedDevices and dispose the in-flight _cts out from
        // under the first probe. Triggers are UI-thread today, but use Interlocked so the guard holds
        // even if a probe continuation resumes off the UI thread.
        if (Interlocked.Exchange(ref _inProgress, 1) == 1)
        {
            return;
        }

        try
        {
            await CheckCoreAsync();
        }
        catch (OperationCanceledException)
        {
            // Expected when a firmware flash starts and cancels the probe.
        }
        catch (Exception ex)
        {
            // Fire-and-forget (Start()): swallow so an unexpected probe failure
            // can't surface as an unobserved task exception. This is the unexpected path (per-device
            // failures are handled in the loop), so log at Error to capture it in telemetry/Sentry.
            _appLogger.Error(ex, "WiFi firmware probe failed unexpectedly.");
        }
        finally
        {
            Interlocked.Exchange(ref _inProgress, 0);
        }
    }

    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.CheckWifiFirmwareCoreAsync
    private async Task CheckCoreAsync()
    {
        // WiFi firmware is an advanced, debug-gated feature: normal users shouldn't see or worry about
        // it. Gating the probe here means a non-debug session never queries the WINC at all — which also
        // means a blank/fresh WINC is never touched on connect for those users.
        if (!_isDebugModeEnabled())
        {
            return;
        }

        // Hard stop before touching any device: never probe while a flash is running. The probe sends
        // SCPI (POWer:STATe 1 / GETChipInfo?); a byte landing on a WINC that is bridging for a flash
        // corrupts the program and bricks the module. (The device only reconnects after it has rebooted
        // out of bridge mode, so a post-flash reconnect is already a safe moment to probe.)
        if (_isFirmwareUploading())
        {
            return;
        }

        // Fresh cancellation source for this probe pass; Cancel() (called when a
        // firmware flash starts) aborts the in-flight SCPI exchange so it can never overlap the flash.
        // Cancel (not just dispose) the prior source first.
        _cts?.Cancel();
        // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.Dispose
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var wifiCheckToken = _cts.Token;

        // Snapshot the UI-owned ConnectedDevices list on the dispatcher: this probe is fire-and-forget
        // and can resume on a thread-pool thread, while the list is mutated on the UI thread. One
        // snapshot is reused for both the prune below and the loop, so we never enumerate the live list.
        var connectedDevices = !_checkUiThreadAccess()
            ? await Dispatcher.UIThread.InvokeAsync(() => _connectionManager.ConnectedDevices.ToList())
            : _connectionManager.ConnectedDevices.ToList();

        // Prune devices that have disconnected so a reconnect re-probes them. Case-insensitive to
        // match _checkedDevices and serial handling elsewhere.
        var connectedKeys = connectedDevices
            .Select(GetKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _checkedDevices.RemoveWhere(k => !connectedKeys.Contains(k));

        foreach (var device in connectedDevices)
        {
            // WiFi firmware can only be probed/flashed over USB on a serial device, and only on
            // the Nyquist family (WINC1500 module). ESP32-based / unrecognized devices integrate
            // WiFi into the SoC — GETChipInfo? returns non-version data — so skip them entirely.
            if (device.ConnectionType != ConnectionType.Usb ||
                !device.HasWincWifiModule ||
                device is not SerialStreamingDevice serialStreamingDevice ||
                serialStreamingDevice is not IWifiChipInfoProvider lanChipProvider)
            {
                continue;
            }

            // Only probe a device that is still fully connected (it may have dropped during the settle
            // wait), and never one that is mid firmware-update or the device currently being updated.
            // Re-checked per-device because these can flip during the loop's awaits.
            var deviceBeingUpdated = _connectionManager.DeviceBeingUpdated;
            if (!device.IsConnected
                || _isFirmwareUploading()
                || wifiCheckToken.IsCancellationRequested
                || (deviceBeingUpdated != null && ReferenceEquals(deviceBeingUpdated, device)))
            {
                continue;
            }

            var key = GetKey(device);
            // Add() returns false if already present, so the probe runs once per connection.
            // The synchronous Add before the first await guards against re-entrant UI refreshes.
            if (string.IsNullOrWhiteSpace(key) || !_checkedDevices.Add(key))
            {
                continue;
            }

            try
            {
                _appLogger.Information($"Checking WiFi module firmware for {key}.");

                // SYSTem:POWer:STATe 1 — power on the WiFi module before GETChipInfo?.
                serialStreamingDevice.PowerOnWifiModule();

                // Core owns the retry loop; the budget is the coordinator's, shared so the
                // connect-time probe and the during-a-flash probe can never disagree about how
                // hard to try — the same reason WifiFirmwareNeedsFlash is shared below.
                // Keep the whole probe result, not just .ChipInfo: when nothing was read, the
                // result is the only record of WHY, and the outcome line below is the only one
                // that survives the app's Information+ log floor (see DescribeUnreadableModule).
                var probe = await lanChipProvider.GetWifiChipInfoWithRetryAsync(
                    FirmwareUpdateCoordinator.WifiChipInfoRetryOptions,
                    _firmwareLogger,
                    wifiCheckToken);
                var chipInfo = probe.ChipInfo;
                var needsFlash = FirmwareUpdateCoordinator.WifiFirmwareNeedsFlash(chipInfo, out var reportedVersion);

                // These mutate UI-bound state (device properties + the NotificationList collection),
                // so marshal them onto the UI thread — the probe can resume on a thread-pool thread
                // when the ConnectedDevices change that started it fired off the UI thread.
                void ApplyResult()
                {
                    device.WifiFirmwareVersion = reportedVersion;
                    device.IsWifiFirmwareOutdated = needsFlash;
                    _probeResultApplied();

                    if (needsFlash && !string.IsNullOrWhiteSpace(device.DeviceSerialNo))
                    {
                        AddNotification(device, reportedVersion);
                    }
                    else if (!needsFlash)
                    {
                        RemoveNotification(device);
                    }
                }

                if (!_checkUiThreadAccess())
                {
                    // InvokeAsync (awaited) rather than a blocking Invoke — this probe runs on a
                    // thread-pool thread and shouldn't block it waiting on the UI thread. Avalonia's
                    // InvokeAsync has no CancellationToken overload (WPF passed wifiCheckToken); the
                    // loop re-checks the token before and after each device instead.
                    await Dispatcher.UIThread.InvokeAsync(ApplyResult, DispatcherPriority.Normal);
                }
                else
                {
                    ApplyResult();
                }

                _appLogger.Information(needsFlash
                    ? $"WiFi firmware for {key} needs a flash (reported: {reportedVersion}, minimum: {FirmwareUpdateServiceOptions.DefaultMinimumSupportedWifiFirmwareVersion}){FirmwareUpdateCoordinator.DescribeUnreadableModule(probe)}."
                    : $"WiFi firmware for {key} is up to date ({reportedVersion}).");
            }
            catch (OperationCanceledException)
            {
                // A firmware flash started and cancelled the probe — expected. Drop the key so the
                // device is re-probed once it reconnects after the flash.
                _appLogger.Information($"WiFi firmware check for {key} cancelled (firmware update in progress).");
                _checkedDevices.Remove(key);
                return;
            }
            catch (Exception ex)
            {
                _appLogger.Warning($"WiFi firmware check failed for {key}: {ex.Message}");
                // Allow a retry on a later UI refresh.
                _checkedDevices.Remove(key);
            }
        }
    }

    /// <summary>
    /// Aborts any in-flight WiFi firmware probe. Called when a firmware flash begins so the
    /// probe's SCPI exchange can never overlap the flash and corrupt the bootloader handshake.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.CancelWifiFirmwareCheck
    public void Cancel()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed — nothing in flight.
        }
    }

    /// <summary>
    /// Cancels any in-flight probe AND waits for it to fully unwind before a flash proceeds.
    /// Cancelling the token alone does not abort an SCPI exchange already on the wire, so the
    /// coordinator awaits this before the device enters WiFi update mode — otherwise a stray
    /// <c>POWer:STATe 1</c> / <c>GETChipInfo?</c> can land while the WINC is bridging and brick it.
    /// </summary>
    public async Task QuiesceAsync(CancellationToken cancellationToken = default)
    {
        Cancel();

        var inflight = _probeTask;
        if (inflight != null)
        {
            // CheckAsync already swallows cancellation/probe faults; this await just blocks
            // until the probe's last SCPI exchange has returned (or been cancelled) so nothing overlaps.
            // Honor the caller's token (the firmware-upload CTS) so a user CancelUpload() can interrupt
            // this wait instead of being stuck behind a slow probe unwind.
            try { await inflight.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { /* probe outcome is irrelevant here; we only need it to have stopped touching the device */ }
            _probeTask = null;
        }
    }

    /// <summary>
    /// After a WiFi-only flash: drops the device's notice and forgets that it was probed, so the
    /// next connection probes it fresh.
    /// </summary>
    public void Forget(IStreamingDevice device)
    {
        RemoveNotification(device);
        var key = GetKey(device);
        if (!string.IsNullOrWhiteSpace(key))
        {
            _checkedDevices.Remove(key);
        }
    }

    /// <summary>
    /// When debug mode turns off: drops the notices of <paramref name="devices"/> and forgets every
    /// probed device, so turning debug mode on again probes them fresh.
    /// </summary>
    public void Reset(IEnumerable<IStreamingDevice> devices)
    {
        foreach (var device in devices)
        {
            RemoveNotification(device);
        }
        _checkedDevices.Clear();
    }

    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.GetWifiCheckKey
    private static string? GetKey(IStreamingDevice device)
    {
        if (!string.IsNullOrWhiteSpace(device.DeviceSerialNo))
        {
            return device.DeviceSerialNo;
        }

        return (device as SerialStreamingDevice)?.PortName;
    }

    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.AddWifiNotification
    internal void AddNotification(IStreamingDevice device, string reportedVersion)
    {
        var versionText = string.Equals(reportedVersion, "Unknown", StringComparison.OrdinalIgnoreCase)
            ? "could not be read"
            : $"is out of date ({reportedVersion})";
        // The text shows the serial in its display form (#493); the notice keeps the stored serial
        // below, because de-duplication and the per-device pruning compare that one.
        var message = $"Device {DeviceSerials.ToDisplay(device.DeviceSerialNo)}: WiFi module firmware {versionText} " +
                      $"(minimum {FirmwareUpdateServiceOptions.DefaultMinimumSupportedWifiFirmwareVersion}). Click below to update just the WiFi module.";

        var existingNotification = _notifications.FirstOrDefault(n => n.IsWifiFirmwareUpdate
                                                                      && !string.IsNullOrWhiteSpace(n.DeviceSerialNo)
                                                                      && DeviceSerials.SameDevice(n.DeviceSerialNo, device.DeviceSerialNo));

        // Notifications.Message is init-only, so to refresh stale text (e.g. the reported WiFi
        // version changed on re-probe) replace the existing entry rather than mutating it.
        if (existingNotification != null)
        {
            if (existingNotification.Message == message)
            {
                return;
            }
            _notifications.Remove(existingNotification);
        }

        _notifications.Add(new Notifications
        {
            DeviceSerialNo = device.DeviceSerialNo,
            Message = message,
            IsWifiFirmwareUpdate = true
        });

        _refreshNotificationCount();
    }

    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.RemoveWifiNotification
    private void RemoveNotification(IStreamingDevice deviceToRemove)
    {
        if (deviceToRemove?.DeviceSerialNo == null)
        {
            return;
        }

        var notificationToRemove = _notifications
            .FirstOrDefault(x => x.IsWifiFirmwareUpdate
                                 && !string.IsNullOrWhiteSpace(x.DeviceSerialNo)
                                 && DeviceSerials.SameDevice(x.DeviceSerialNo, deviceToRemove.DeviceSerialNo));

        if (notificationToRemove != null)
        {
            _notifications.Remove(notificationToRemove);
            _refreshNotificationCount();
        }
    }
}
