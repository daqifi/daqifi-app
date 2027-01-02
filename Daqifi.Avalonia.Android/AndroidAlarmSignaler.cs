using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Media;
using Android.Util;
using Daqifi.Avalonia.Services;

namespace Daqifi.Avalonia.Android;

// NOTE: never write `Android.*`-qualified names inside this namespace — the enclosing
// `Daqifi.Avalonia.Android` namespace shadows the `Android` root namespace; unqualified
// names resolved via the usings above are safe.

/// <summary>
/// An alarm of the signal lab as the notification sound of the phone and as a notification. The stream goes on
/// while the app is not on screen (<see cref="StreamingForegroundService"/>), and the alarms with it.
/// </summary>
/// <remarks>
/// The channel has no sound: the user turns the sound on and off in the app, and Android does not let an app
/// change the sound of a channel later. So the app plays the sound itself, with the volume of the notifications.
/// </remarks>
internal sealed class AndroidAlarmSignaler(Context context) : IAlarmSignaler
{
    private const string ChannelId = "daqifi_alarms";

    // Apart from the numbers of the other notifications.
    private const string Tag = "alarm";

    // A ringtone that nothing holds can stop before its end.
    private Ringtone? _sound;

    public bool CanPlaySound => true;

    public bool CanNotify => true;

    public bool IsAppInFront => MainActivity.IsOnScreen;

    public string NotificationHint => "The notification comes while the app is not on the screen.";

    public string RefusedText => "Allow the notifications of DAQiFi, and its category \"Alarms\", in the Android settings. Then turn this on again.";

    // NEW_TASK, because the application context has no task of its own to start it in.
    public Action? OpenSettings => () => context.StartActivity(
        new Intent(global::Android.Provider.Settings.ActionAppNotificationSettings)
            .PutExtra(global::Android.Provider.Settings.ExtraAppPackage, context.PackageName)
            .AddFlags(ActivityFlags.NewTask));

    private NotificationManager? Manager => context.GetSystemService(Context.NotificationService) as NotificationManager;

    /// <summary>Not on the UI thread: it opens the file of the sound.</summary>
    public void PlaySound() => _ = Task.Run(() =>
    {
        try
        {
            // Each time again, because the user can choose another sound in the Android settings.
            var sound = RingtoneManager.GetRingtone(context, RingtoneManager.GetDefaultUri(RingtoneType.Notification));
            if (sound is null) { return; }
            sound.AudioAttributes = new AudioAttributes.Builder().SetUsage(AudioUsageKind.Notification)!
                .SetContentType(AudioContentType.Sonification)!.Build();
            sound.Play();
            _sound = sound;
        }
        catch (global::System.Exception ex)
        {
            Log.Warn("DaqifiAlert", $"The sound of an alarm did not play: {ex.Message}");
        }
    });

    /// <summary>Asks nothing: <see cref="MainActivity"/> asks for the permission at the start of the app. This looks at the answer.</summary>
    public Task<bool> AskToNotifyAsync()
    {
        if (Manager is not { } manager) { return Task.FromResult(false); }
        CreateChannel(manager);
        return Task.FromResult(manager.AreNotificationsEnabled()
            && manager.GetNotificationChannel(ChannelId)?.Importance != NotificationImportance.None);
    }

    public void Notify(int id, string title, string text, bool withSound)
    {
        if (withSound) { PlaySound(); }
        if (Manager is not { } manager) { return; }
        CreateChannel(manager);
        manager.Notify(Tag, id, new Notification.Builder(context, ChannelId)
            .SetSmallIcon(Resource.Drawable.ic_stat_daqifi)
            .SetContentTitle(title)
            .SetContentText(text)
            .SetCategory(Notification.CategoryAlarm)
            .SetContentIntent(StreamingForegroundService.OpenAppIntent(context))
            .SetShowWhen(true)
            .SetAutoCancel(true)
            .Build());
    }

    public void Withdraw(int id) => Manager?.Cancel(Tag, id);

    private static void CreateChannel(NotificationManager manager)
    {
        // High: it shows over the app that is in front.
        var channel = new NotificationChannel(ChannelId, "Alarms", NotificationImportance.High)
        {
            Description = "Tells you when a signal goes past the level of an alarm. The sound has its own switch in the app."
        };
        channel.SetSound(null, null);
        manager.CreateNotificationChannel(channel);
    }
}
