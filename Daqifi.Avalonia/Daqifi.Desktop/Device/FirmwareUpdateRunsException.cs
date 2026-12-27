namespace Daqifi.Desktop.Device;

/// <summary>
/// Thrown by <see cref="LoggingFleet.Start"/> for the device whose firmware is being updated. A type
/// of its own, because the run must remember which devices it left out for this reason.
/// </summary>
internal sealed class FirmwareUpdateRunsException()
    : CaptureStartBlockedException(LoggingFleet.FirmwareUpdateRunsMessage);
