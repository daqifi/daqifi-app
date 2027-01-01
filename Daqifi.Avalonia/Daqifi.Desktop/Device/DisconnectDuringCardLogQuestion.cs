namespace Daqifi.Desktop.Device;

/// <summary>The question before a disconnect from a device that records to its SD card, on the desktop and on the phone.</summary>
/// <remarks>
/// Without the question, the disconnect ended the recording and said nothing. But a log on the card needs no app
/// (INV-SD-5), and the person can want to carry the device away while it records.
/// </remarks>
// Downstream-only: no upstream counterpart.
public static class DisconnectDuringCardLogQuestion
{
    /// <summary>The title.</summary>
    public const string Title = "The device is recording";

    /// <summary>The device goes on alone.</summary>
    public const string Keep = "Keep recording";

    /// <summary>The recording ends, then the connection.</summary>
    public const string Stop = "Stop and disconnect";

    /// <summary>What each answer leads to.</summary>
    public static string Text(string device) =>
        $"{device} is recording to its SD card. It can go on without the app, if it has a battery or its own power supply. " +
        "Without one, it stops when you unplug it.\n\nTo stop the recording later, connect again and take over.";

    /// <summary>The title of <see cref="KeptStatus"/> on the desktop.</summary>
    public const string KeptTitle = "Still recording";

    /// <summary>The title on the desktop when the log that <see cref="Stop"/> ended is, or can be, not complete.</summary>
    public const string FaultTitle = "Check the recording";

    /// <summary>
    /// What the app says after <see cref="Keep"/>: the phone in its status line, the desktop in a message, because the
    /// tab with the devices has no place for a notice.
    /// </summary>
    public static string KeptStatus(string device) => $"Disconnected from {device}. It continues to record to its SD card.";
}
