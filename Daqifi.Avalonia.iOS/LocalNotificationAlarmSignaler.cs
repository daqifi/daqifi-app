using System.Threading.Tasks;
using AudioToolbox;
using Daqifi.Avalonia.Services;
using Foundation;
using UIKit;
using UserNotifications;

namespace Daqifi.Avalonia.iOS;

// NOTE: see Program.cs — `Avalonia.*`-qualified names must not be written inside
// this namespace; the usings above are the safe path.

/// <summary>An alarm of the signal lab as a sound of iOS and as a local notification.</summary>
/// <remarks>
/// <para>
/// While the app is in front there is no notification, on purpose: the notice over the graph says the same, and
/// the sound is there for a user who looks away. So the notification center has no delegate here; without one,
/// iOS shows nothing over an app that is in front.
/// </para>
/// <para>
/// iOS suspends the app about 30 s after it goes to the background (<see cref="StreamingBackgroundTime"/>), and
/// the stream and its alarms with it. <see cref="NotificationHint"/> tells the user.
/// </para>
/// </remarks>
internal sealed class LocalNotificationAlarmSignaler : IAlarmSignaler
{
    // The short tone that iOS has for a message. The silent switch mutes it.
    private readonly SystemSound _sound = new(1007);

    public bool CanPlaySound => true;

    public bool CanNotify => true;

    public bool IsAppInFront => UIApplication.SharedApplication.ApplicationState == UIApplicationState.Active;

    public string NotificationHint => "The notification comes while the app is not on the screen. iOS stops the stream about 30 s after you leave the app, and then no alarm comes.";

    public string RefusedText => "Allow notifications in Settings > Notifications > DAQiFi. Then turn this on again.";

    /// <summary>The page of the app, which has its notifications. The direct page needs iOS 16.</summary>
    public Action? OpenSettings => static () => UIApplication.SharedApplication.OpenUrl(
        new NSUrl(UIApplication.OpenSettingsUrlString), new UIApplicationOpenUrlOptions(), null);

    public void PlaySound() => _sound.PlaySystemSound();

    public async Task<bool> AskToNotifyAsync() =>
        (await UNUserNotificationCenter.Current.RequestAuthorizationAsync(UNAuthorizationOptions.Alert | UNAuthorizationOptions.Sound)).Item1;

    public void Notify(int id, string title, string text, bool withSound)
    {
        // The notification brings the sound: iOS plays no system sound for an app in the background.
        var content = new UNMutableNotificationContent { Title = title, Body = text, Sound = withSound ? UNNotificationSound.Default : null };
        UNUserNotificationCenter.Current.AddNotificationRequest(UNNotificationRequest.FromIdentifier(NameOf(id), content, null), null);
    }

    public void Withdraw(int id)
    {
        UNUserNotificationCenter.Current.RemovePendingNotificationRequests([NameOf(id)]);
        UNUserNotificationCenter.Current.RemoveDeliveredNotifications([NameOf(id)]);
    }

    private static string NameOf(int id) => $"alarm-{id}";
}
