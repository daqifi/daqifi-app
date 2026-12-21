using Android.App;
using Android.Content;
using Android.Util;

namespace Daqifi.Avalonia.Android;

// NOTE: never write `Android.*`-qualified names inside this namespace — the enclosing
// `Daqifi.Avalonia.Android` namespace shadows the `Android` root namespace; unqualified
// names resolved via the usings above are safe.

/// <summary>
/// The notification that a recording stopped while the app is not on screen, and the user did not
/// stop it (#1283). The connection notification goes away with the device, so without this the user
/// has no sign that the recording ended.
/// </summary>
/// <remarks>
/// It asks for no permission. The app asks for POST_NOTIFICATIONS at its start (see
/// <see cref="MainActivity"/>); without it, Android drops this notification.
/// </remarks>
internal static class RecordingAlert
{
    // Not the connection channel: that one is silent, and an app cannot make a channel louder later.
    private const string ChannelId = "daqifi_recording_stopped";
    private const int NotificationId = 1002;

    /// <summary>
    /// Shows <paramref name="text"/>. A second call replaces the first one with no second sound: the
    /// first says that the app saves the recording, and the second says what is saved.
    /// </summary>
    public static void Show(Context? context, string text)
    {
        if (context?.GetSystemService(Context.NotificationService) is not NotificationManager manager) { return; }

        try
        {
            var channel = new NotificationChannel(ChannelId, "Recording stopped", NotificationImportance.Default)
            {
                Description = "Tells you when a recording stops and you did not stop it, for example because the connection was lost."
            };
            channel.EnableVibration(true);
            manager.CreateNotificationChannel(channel);

            manager.Notify(NotificationId, new Notification.Builder(context, ChannelId)
                .SetSmallIcon(Resource.Drawable.ic_stat_daqifi)
                .SetContentTitle("Recording stopped")
                .SetContentText(text)
                // The whole text when the user expands the notification.
                .SetStyle(new Notification.BigTextStyle().BigText(text))
                .SetContentIntent(StreamingForegroundService.OpenAppIntent(context))
                // When the recording stopped: the user can see the alert much later.
                .SetShowWhen(true)
                .SetAutoCancel(true)
                .SetOnlyAlertOnce(true)
                .Build());
        }
        catch (global::System.Exception ex)
        {
            // The recording is saved with or without this notification.
            Log.Warn("DaqifiAlert", $"The recording alert did not show: {ex.Message}");
        }
    }

    /// <summary>Removes the notification: the user opened the app, which shows the same text.</summary>
    public static void Cancel(Context context) =>
        (context.GetSystemService(Context.NotificationService) as NotificationManager)?.Cancel(NotificationId);
}
