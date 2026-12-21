using System.Linq;
using System.ComponentModel;
using Android.Content;
using Android.App;
using Android.OS;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;

namespace Daqifi.Avalonia.Android;

// NOTE: never write `Android.*`-qualified names inside this namespace — the enclosing
// `Daqifi.Avalonia.Android` namespace shadows the `Android` root namespace; unqualified
// names resolved via the usings above are safe.

/// <summary>
/// Runs <see cref="StreamingForegroundService"/> for exactly as long as at least one device
/// is connected, and keeps its notification in step with what the phone does (#1018).
/// </summary>
/// <remarks>
/// Driven off <see cref="ConnectionManager"/>'s change notification rather than from the
/// connect/disconnect call sites, so a new way to connect cannot forget to keep the
/// foreground state in step. This lives in the Android head because the shared library is
/// platform-neutral and must not learn about Android services.
/// </remarks>
internal static class ForegroundServiceCoordinator
{
    private static Context? _context;
    private static bool _attached;
    private static bool _serviceRunning;

    // Every Sync runs on the main thread, so a notification update can never land after the
    // service stopped: that would leave an ongoing notification with no service behind it.
    private static readonly Handler MainThread = new(Looper.MainLooper!);
    private static readonly object Gate = new();
    private static bool _syncPosted;

    // At most one notification update a second (#1018). A change inside the second waits, and
    // the latest state then goes out once.
    private static readonly UpdateThrottle Throttle = new(TimeSpan.FromSeconds(1));
    private static bool _updateScheduled;

    /// <summary>What the notification shows now. The service builds its first notification from it.</summary>
    internal static BackgroundActivity Shown { get; private set; } = BackgroundActivity.None;

    /// <summary>The device count, for the fallback text when the shell published no state.</summary>
    internal static int ConnectedCount { get; private set; }

    /// <summary>
    /// Begins tracking connection state. Safe to call more than once.
    /// </summary>
    public static void Attach(Context context)
    {
        if (_attached) { return; }

        // ApplicationContext, not the activity: the subscription below outlives any single
        // activity, and holding the activity would pin a destroyed one.
        _context = context.ApplicationContext ?? context;
        ConnectionManager.Instance.PropertyChanged += OnConnectionManagerPropertyChanged;
        BackgroundActivityStatus.Changed += PostSync;
        BackgroundActivityStatus.RecordingEndedEarly += end => MainThread.Post(() =>
        {
            // On screen, the app itself shows it. A late save must not say "Recording stopped" while
            // a new recording runs, so both are read here, when the alert goes out.
            if (!MainActivity.IsOnScreen && end.IsLatestRun) { RecordingAlert.Show(_context, end.Text); }
        });
        _attached = true;
    }

    private static void OnConnectionManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ConnectionManager.ConnectedDevices)) { return; }

        PostSync();
    }

    /// <summary>
    /// Runs <see cref="Sync"/> on the main thread. The connection events come on whichever thread
    /// drives a connect; a burst of them makes one pass.
    /// </summary>
    private static void PostSync()
    {
        lock (Gate)
        {
            if (_syncPosted) { return; }
            _syncPosted = true;
        }

        MainThread.Post(() =>
        {
            lock (Gate) { _syncPosted = false; }
            Sync();
        });
    }

    /// <summary>
    /// Re-syncs when a device's own <c>IsConnected</c> flips.
    /// </summary>
    /// <remarks>
    /// The list-change subscription alone is not enough. <see cref="Sync"/> decides from each
    /// device's <c>IsConnected</c>, but <c>ConnectedDevices</c> only notifies on add/remove — so a
    /// device that drops while still listed (Core reports <c>DeviceState.Lost</c>, and the
    /// owner has not torn it down yet, or never does) changed nothing this class was watching.
    /// The service and its Wi-Fi lock would then stay up indefinitely with no device attached:
    /// a battery drain plus an ongoing notification the user cannot dismiss.
    /// </remarks>
    private static void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IStreamingDevice.IsConnected)) { return; }

        PostSync();
    }

    private static void Sync()
    {
        var context = _context;
        if (context is null) { return; }

        // Snapshot before iterating. ConnectedDevices is a plain List<> that ConnectionManager
        // mutates on whatever thread drives connect/disconnect, so enumerating it live can throw
        // "Collection was modified" mid-loop. The window was always there; driving Sync off each
        // device's IsConnected makes it run far more often, which widens it enough to close now.
        var devices = ConnectionManager.Instance.ConnectedDevices.ToArray();

        // Count what is actually connected rather than merely listed: a device mid-teardown can
        // still be in the collection. Re-subscribing per pass (rather than only on add) keeps the
        // per-device hooks in step with the current list without tracking membership separately:
        // -= on a handler that is not attached is a documented no-op, so the pair cannot
        // double-subscribe.
        var connected = 0;
        foreach (var device in devices)
        {
            if (device is null) { continue; }
            device.PropertyChanged -= OnDevicePropertyChanged;
            device.PropertyChanged += OnDevicePropertyChanged;
            if (device.IsConnected) { connected++; }
        }

        if (connected == 0)
        {
            Stop(context);
            return;
        }

        // The connection count gates the service and is always current. The text comes from the
        // mobile shell, which owns the stream and recording state (#1018); the device's own
        // IsStreaming raises no notification that reaches this class, so reading it here would go
        // stale the moment a stream stopped (#99).
        var activity = BackgroundActivityStatus.Current;
        if (!_serviceRunning)
        {
            Start(context, activity, connected);
            return;
        }

        if (activity == Shown && connected == ConnectedCount) { return; }
        ScheduleUpdate(context, activity, connected);
    }

    /// <summary>
    /// Replaces the notification of the running service, at most once a second. Through the
    /// notification manager, not another StartForegroundService: from Android 12 that call throws
    /// while the app is in the background, and a state change in the background (a lost device,
    /// Stop in the notification) is normal.
    /// </summary>
    private static void ScheduleUpdate(Context context, BackgroundActivity activity, int connected)
    {
        if (_updateScheduled) { return; }

        var delay = Throttle.DelayAt(DateTimeOffset.UtcNow);
        if (delay > TimeSpan.Zero)
        {
            _updateScheduled = true;
            MainThread.PostDelayed(() =>
            {
                _updateScheduled = false;
                Sync();
            }, (long)Math.Ceiling(delay.TotalMilliseconds));
            return;
        }

        Shown = activity;
        ConnectedCount = connected;
        Throttle.MarkSent(DateTimeOffset.UtcNow);
        try
        {
            if (context.GetSystemService(Context.NotificationService) is NotificationManager manager)
            {
                manager.Notify(
                    StreamingForegroundService.NotificationId,
                    StreamingForegroundService.BuildNotification(context, Shown, ConnectedCount));
            }
        }
        catch (global::System.Exception)
        {
            // A notification that did not update must not break the acquisition; the next
            // change tries again.
        }
    }

    private static void Start(Context context, BackgroundActivity activity, int connected)
    {
        Shown = activity;
        ConnectedCount = connected;
        Throttle.MarkSent(DateTimeOffset.UtcNow);
        var intent = new Intent(context, typeof(StreamingForegroundService));

        try
        {
            context.StartForegroundService(intent);
            _serviceRunning = true;
        }
        catch (global::System.Exception)
        {
            // From Android 12 a foreground service cannot be started while the app is in the
            // background. Connecting is a user action taken on screen, so the normal path is
            // allowed; a background reconnect is not, and throwing here would fail the
            // reconnect itself. The connection still works — it just loses the exemption.
            _serviceRunning = false;
        }
    }

    private static void Stop(Context context)
    {
        if (!_serviceRunning) { return; }

        try
        {
            context.StopService(new Intent(context, typeof(StreamingForegroundService)));
        }
        catch (global::System.Exception)
        {
            // Nothing useful to do if teardown fails; the service stops with the process.
        }

        _serviceRunning = false;
        Shown = BackgroundActivity.None;
        Throttle.Reset();
    }
}
