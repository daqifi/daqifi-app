namespace Daqifi.Avalonia.Services;

/// <summary>
/// Platform hook that makes the sound of a signal lab alarm and shows its notification of the operating
/// system. It does what it is told: <see cref="Daqifi.SignalLab.AlarmSignals"/> decides when.
/// </summary>
/// <remarks>
/// Each head registers its own on <see cref="AlarmSignaler.Current"/> before it builds the views, as it does
/// for <see cref="IFileSharer"/>. All calls come on the UI thread, during a stream, so none of them may block.
/// </remarks>
public interface IAlarmSignaler
{
    /// <summary>Whether this computer can play the sound. The switch shows only then.</summary>
    bool CanPlaySound { get; }

    /// <summary>Whether this computer can show a notification. The switch shows only then.</summary>
    bool CanNotify { get; }

    /// <summary>The user looks at the app, which shows its own notice.</summary>
    bool IsAppInFront { get; }

    /// <summary>When a notification comes, for the user.</summary>
    string NotificationHint { get; }

    /// <summary>Where the user allows the notifications after the system refused them.</summary>
    string RefusedText { get; }

    /// <summary>Opens the page of the system for <see cref="RefusedText"/>. Null where the app can't; then no button shows.</summary>
    Action? OpenSettings => null;

    void PlaySound();

    /// <summary>
    /// Asks the system for the permission, if it needs one. The answer can take as long as the user does.
    /// </summary>
    /// <returns>False when the system does not let the app show notifications.</returns>
    Task<bool> AskToNotifyAsync();

    /// <summary>Shows a notification.</summary>
    /// <param name="id">For <see cref="Withdraw"/>.</param>
    /// <param name="title">Has the name of a channel, so it can have any characters.</param>
    /// <param name="text">The second line. Never a text of the user.</param>
    /// <param name="withSound">The sound is due too. <see cref="PlaySound"/> is not called for it.</param>
    void Notify(int id, string title, string text, bool withSound);

    /// <summary>Takes the notification away, if the system can do that.</summary>
    void Withdraw(int id);
}

/// <summary>The registration point of <see cref="IAlarmSignaler"/>. With none, an alarm shows only in the app.</summary>
public static class AlarmSignaler
{
    public static IAlarmSignaler? Current { get; set; }
}
