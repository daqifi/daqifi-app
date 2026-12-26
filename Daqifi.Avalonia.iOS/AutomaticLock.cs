using CoreFoundation;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common.Loggers;
using UIKit;

namespace Daqifi.Avalonia.iOS;

// NOTE: see Program.cs — `Avalonia.*`-qualified names must not be written inside
// this namespace; the usings above are the safe path.

/// <summary>
/// Turns off the automatic screen lock while a device streams or the app reads or writes data.
/// </summary>
/// <remarks>
/// iOS locks the screen when nobody touches it, 30 s after the last touch at the shortest setting.
/// A lock sends the app to the background, and there iOS suspends it when the time from
/// <see cref="StreamingBackgroundTime"/> ends: a phone that only lay on the bench got no more
/// samples. An SD card import or an export gets no time in the background at all. The side button
/// still locks the phone, and iOS has no switch for that.
/// </remarks>
internal static class AutomaticLock
{
    /// <summary>Starts to follow the requests. Call once.</summary>
    public static void Attach() =>
        // The caller is the keep-awake thread, and UIKit belongs to the main thread. The main queue
        // keeps the order of the calls.
        PlatformKeepAwake.Current = keepAwake => DispatchQueue.MainQueue.DispatchAsync(() => Set(keepAwake));

    private static void Set(bool keepAwake)
    {
        UIApplication.SharedApplication.IdleTimerDisabled = keepAwake;
        AppLogger.Instance.Information(keepAwake
            ? "The automatic screen lock is off: a device streams, or the app reads or writes data."
            : "The automatic screen lock is on again.");
    }
}
