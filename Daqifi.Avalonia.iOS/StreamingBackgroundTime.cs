using Daqifi.Avalonia.Services;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Common.Loggers;
using UIKit;

namespace Daqifi.Avalonia.iOS;

// NOTE: see Program.cs — `Avalonia.*`-qualified names must not be written inside
// this namespace; the usings above are the safe path.

/// <summary>
/// Asks iOS for background time while a device streams, so that a short switch to another app
/// does not suspend the stream (#981).
/// </summary>
/// <remarks>
/// <para>
/// iOS suspends an app a few seconds after it goes to the background. No thread runs then: the
/// socket stays open, but the samples wait in it, and a recording gets none of them until the
/// app comes back. iOS has no background mode for a TCP data stream (Android keeps the stream
/// with a foreground service). A background task is what iOS allows: it lets the app run for
/// about 30 s more. When that time ends, the task ends and iOS suspends the app; the silent-stream
/// watchdog does not count the suspended time as silence, so the stream continues on return.
/// </para>
/// <para>
/// Only while a device streams: an app with nothing to receive has no work to finish.
/// </para>
/// </remarks>
internal static class StreamingBackgroundTime
{
    /// <summary>Much less than the few seconds that iOS gives the expiration handler.</summary>
    private static readonly TimeSpan CommandTime = TimeSpan.FromMilliseconds(200);

    private static nint _task = UIApplication.BackgroundTaskInvalid;

    /// <summary>Starts to follow the app's background and foreground changes. Call once.</summary>
    public static void Attach()
    {
        UIApplication.Notifications.ObserveDidEnterBackground((_, _) => Begin());
        UIApplication.Notifications.ObserveWillEnterForeground((_, _) =>
        {
            End();
            AppSuspension.Resume();
        });
    }

    private static void Begin()
    {
        if (_task != UIApplication.BackgroundTaskInvalid || !AnyDeviceStreams()) { return; }

        // The expiration handler must end the task, or iOS ends the app.
        _task = UIApplication.SharedApplication.BeginBackgroundTask("DAQiFi stream", Expire);
        AppLogger.Instance.Information("Streaming in the background: asked iOS for background time.");
    }

    /// <summary>
    /// The time is over, so the outputs that an alarm switched get their level for a stop. The short wait lets the
    /// commands leave: iOS can stop each thread as soon as the task ends.
    /// </summary>
    private static void Expire()
    {
        if (AppSuspension.Suspend()) { Thread.Sleep(CommandTime); }
        End();
    }

    // The notifications and the expiration handler all come on the main thread.
    private static void End()
    {
        if (_task == UIApplication.BackgroundTaskInvalid) { return; }

        UIApplication.SharedApplication.EndBackgroundTask(_task);
        _task = UIApplication.BackgroundTaskInvalid;
    }

    private static bool AnyDeviceStreams() =>
        ConnectionManager.Instance.ConnectedDevices.ToArray().Any(d => d is AbstractStreamingDevice { IsStreaming: true });
}
