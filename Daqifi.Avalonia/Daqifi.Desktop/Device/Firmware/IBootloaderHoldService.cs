namespace Daqifi.Desktop.Device.Firmware;

/// <summary>
/// Grabs and holds a sitting PIC32 HID bootloader's USB handle so it cannot be wedged by Windows USB
/// selective-suspend before the user flashes it (daqifi-nyquist-firmware#568).
/// <para>
/// The wedge happens when the host lets an idle bootloader go to selective-suspend and then reopens it:
/// the reopen is a bus RESET with no follow-up SET_CONFIGURATION, so the device never reaches
/// <c>USB_DEVICE_EVENT_CONFIGURED</c>, its data endpoints stay dark, and the version handshake times
/// out. The cure is to never let it suspend in the first place: hold the handle open with an
/// interrupt-IN read continuously pending (an <em>idle</em> open handle alone does not stop suspend — a
/// pending read IRP does). Reads carry no payload to the device, so unlike a write they can never be
/// mis-parsed as a stray command — they are the one form of I/O safe to direct at a sitting bootloader.
/// </para>
/// <para>
/// Each hold owns its <em>own</em> exclusive <c>IHidTransport</c>, not the flasher's DI singleton, so
/// holding N bootloaders never makes them contend with the flasher or with each other. Because that
/// handle is exclusive it must be CLOSED before a flash, or it locks the flasher out of the very device
/// it was asked to flash — which is why the hand-off is <see cref="ReleaseAsync"/>:
/// <c>BootloaderWatcher.PrepareFlashAsync</c> releases the target hold, the flasher opens the path with
/// its own transport, and the watcher's flash lease re-grabs the device afterwards with
/// <see cref="BeginHoldAsync"/>. The other holds are left untouched and stay wedge-proof throughout.
/// </para>
/// </summary>
public interface IBootloaderHoldService : IDisposable
{
    /// <summary>Whether a hold is currently active (handle open, keep-alive read pending).</summary>
    bool IsHolding { get; }

    /// <summary>
    /// The OS HID device path this hold targets, or null when the hold connects by VID/PID first-match
    /// (the single-device case). The watcher uses the path to address one specific bootloader among
    /// several identical ones (same VID/PID, no serial), and to re-grab the exact device after a flash.
    /// </summary>
    string? DevicePath { get; }

    /// <summary>Friendly name for the held device, surfaced in the UI. Null when unknown.</summary>
    string? DeviceName { get; }

    /// <summary>
    /// Raised when the keep-alive loop ends because the device went away (I/O error / surprise removal),
    /// not because of a requested <see cref="ReleaseAsync"/>. The watcher
    /// subscribes to drop the device from its held-bootloader list. Raised off the keep-alive task thread
    /// so a handler may safely dispose this hold.
    /// </summary>
    event EventHandler? HoldDropped;

    /// <summary>
    /// Opens the bootloader's HID handle and starts the keep-alive read loop. Best-effort and
    /// idempotent: if no bootloader is present (e.g. a just-flashed device now in application mode) the
    /// open fails and the call returns without holding and without throwing. A no-op if already holding.
    /// </summary>
    Task BeginHoldAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the keep-alive read and closes the handle. This is the hand-off to the flasher — the
    /// exclusive handle has to be gone before another transport can open the path — and it is also how a
    /// hold is given up when the device is no longer being managed, so the bootloader is never left held.
    /// </summary>
    Task ReleaseAsync();
}
