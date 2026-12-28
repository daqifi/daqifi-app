namespace Daqifi.Desktop.Device;

/// <summary>
/// Thrown by <see cref="AbstractStreamingDevice"/> when a stream or an SD log cannot start now,
/// because an SD card operation, another start or a hidden reconnect is still running. An ordinary condition, not a
/// defect: a user can leave Device Logs and tap Start before its listing has finished (#1077).
/// </summary>
/// <remarks>
/// The message is written for a person and says what to do. It needs a TYPE so that the phone
/// shows the message and logs a warning, and does not show "an unexpected error occurred" and
/// report an error (review of PR #1191). Derives from <see cref="InvalidOperationException"/>,
/// the type the guard threw before, so a caller that catches that type is not changed.
/// </remarks>
public class CaptureStartBlockedException(string message, Exception? cause = null) : InvalidOperationException(message, cause);
