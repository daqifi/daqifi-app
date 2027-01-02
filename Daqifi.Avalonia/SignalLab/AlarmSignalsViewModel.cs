using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.SignalLab;

/// <summary>
/// The two switches for what the alarms do outside of the app: a sound, and a notification of the system.
/// Both are off until the user turns them on.
/// </summary>
/// <param name="signaler">The platform, or null when it can do neither.</param>
/// <param name="nowMs">A clock, for tests.</param>
public sealed partial class AlarmSignalsViewModel(IAlarmSignaler? signaler = null, Func<long>? nowMs = null) : ObservableObject
{
    private readonly AlarmSignals? _signals = signaler is null ? null : new AlarmSignals(signaler, nowMs ?? (() => Environment.TickCount64));
    private int _asks;

    /// <summary>The user changed a switch, or the system refused the notifications.</summary>
    public event Action? Changed;

    public bool CanPlaySound => signaler is { CanPlaySound: true };

    public bool CanNotify => signaler is { CanNotify: true };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SoundToolTip))]
    private bool _isSoundOn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotificationToolTip))]
    private bool _isNotificationOn;

    /// <summary>Why the notifications are off after the user turned them on.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    [NotifyPropertyChangedFor(nameof(CanOpenSettings))]
    private string _problem = string.Empty;

    public bool HasProblem => Problem.Length > 0;

    public bool CanOpenSettings => HasProblem && signaler is { OpenSettings: not null };

    public string NotificationHint => signaler?.NotificationHint ?? string.Empty;

    public string SoundToolTip => IsSoundOn ? "An alarm makes a sound. Click to turn it off" : "Make a sound when an alarm comes";

    public string NotificationToolTip => (IsNotificationOn ? "An alarm shows a system notification. Click to turn it off" : "Show a system notification when an alarm comes")
        + $"\n{NotificationHint}";

    /// <summary>Ends when the system has answered. For tests.</summary>
    internal Task Asking { get; private set; } = Task.CompletedTask;

    public void Load(bool isSoundOn, bool isNotificationOn)
    {
        IsSoundOn = isSoundOn;
        IsNotificationOn = isNotificationOn;
        // The user can have taken the permission away since the last time.
        if (isNotificationOn && CanNotify) { Asking = AskAsync(); }
    }

    internal void Raise(AlarmViewModel alarm)
    {
        if (alarm.IsOn) { Try(s => s.Raise(alarm, $"{alarm.FullName} went {alarm.LimitInText}", $"At {alarm.State.RaisedAt:T}")); }
    }

    internal void Close(AlarmViewModel alarm) => Try(s => s.Close(alarm));

    internal void CloseAll() => Try(s => s.CloseAll());

    [RelayCommand]
    private void ToggleSound()
    {
        IsSoundOn = !IsSoundOn;
        if (IsSoundOn) { Try(s => s.PlayExample()); }
        Changed?.Invoke();
    }

    [RelayCommand]
    private void ToggleNotification()
    {
        Problem = string.Empty;
        IsNotificationOn = !IsNotificationOn;
        Changed?.Invoke();
        if (IsNotificationOn) { Asking = AskAsync(); }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        try
        {
            signaler?.OpenSettings?.Invoke();
        }
        catch (Exception ex)
        {
            // The text above the button still says where the settings are.
            AppLogger.Instance.Warning(ex, "The notification settings did not open.");
        }
    }

    private async Task AskAsync()
    {
        var ask = ++_asks;
        var isAllowed = false;
        try
        {
            isAllowed = await signaler!.AskToNotifyAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not ask the system for notifications.");
        }

        // The user can turn it off while the system still asks.
        if (isAllowed || ask != _asks || !IsNotificationOn) { return; }
        IsNotificationOn = false;
        Problem = signaler!.RefusedText;
        Changed?.Invoke();
    }

    /// <summary>The notice in the app must come, whatever the system says to the sound or the notification.</summary>
    private void Try(Action<AlarmSignals> action)
    {
        if (_signals is null) { return; }
        try
        {
            action(_signals);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not signal an alarm outside of the app.");
        }
    }

    partial void OnIsSoundOnChanged(bool value)
    {
        if (_signals is not null) { _signals.IsSoundOn = value; }
    }

    partial void OnIsNotificationOnChanged(bool value)
    {
        if (_signals is not null) { _signals.IsNotificationOn = value; }
    }
}
