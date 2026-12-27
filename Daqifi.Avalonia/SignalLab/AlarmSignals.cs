using Daqifi.Avalonia.Services;

namespace Daqifi.SignalLab;

/// <summary>
/// Decides when an alarm makes a sound and when it shows a notification of the system. An alarm can come many
/// times in a second and for hours, so neither of them follows each one.
/// </summary>
/// <param name="nowMs">A clock that only goes forward, in milliseconds.</param>
public sealed class AlarmSignals(IAlarmSignaler signaler, Func<long> nowMs)
{
    /// <summary>The shortest time between two sounds, of all the alarms together.</summary>
    public const long SoundIntervalMs = 5000;

    private readonly Dictionary<object, int> _notified = [];
    private long? _lastSound;
    private int _lastId;

    public bool IsSoundOn { get; set; }

    public bool IsNotificationOn { get; set; }

    /// <summary>A signal went past the limit of <paramref name="alarm"/>.</summary>
    public void Raise(object alarm, string title, string text)
    {
        var hasSound = IsSoundOn && signaler.CanPlaySound && IsSoundDue();
        // In front, the notice of the app is on the screen. A notification for the same thing is only noise.
        var isNew = IsNotificationOn && signaler.CanNotify && !_notified.ContainsKey(alarm) && !signaler.IsAppInFront;
        if (hasSound) { _lastSound = nowMs(); }
        if (isNew)
        {
            _notified[alarm] = ++_lastId;
            signaler.Notify(_lastId, title, text, hasSound);
        }
        else if (hasSound)
        {
            signaler.PlaySound();
        }
    }

    /// <summary>The user closed the notice of the alarm, or the alarm is gone. The next time there is a notification again.</summary>
    public void Close(object alarm)
    {
        if (_notified.Remove(alarm, out var id)) { signaler.Withdraw(id); }
    }

    /// <summary>The app closes, and its notices with it.</summary>
    public void CloseAll()
    {
        foreach (var alarm in _notified.Keys.ToList()) { Close(alarm); }
    }

    /// <summary>Plays the sound now, so the user knows it.</summary>
    public void PlayExample()
    {
        _lastSound = nowMs();
        signaler.PlaySound();
    }

    private bool IsSoundDue() => _lastSound is not { } last || nowMs() - last >= SoundIntervalMs;
}
