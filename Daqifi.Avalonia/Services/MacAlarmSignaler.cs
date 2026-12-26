using System.Diagnostics;

namespace Daqifi.Avalonia.Services;

/// <summary>A sound of macOS, and a notification of the notification center (<see cref="MacNotifications"/>).</summary>
internal sealed class MacAlarmSignaler(Action<ProcessStartInfo>? start = null) : DesktopAlarmSignaler
{
    internal const string Player = "/usr/bin/afplay";
    internal const string SoundFile = "/System/Library/Sounds/Glass.aiff";

    private readonly Action<ProcessStartInfo> _start = start ?? Start;

    public override bool CanPlaySound { get; } = File.Exists(Player) && File.Exists(SoundFile);

    public override bool CanNotify => MacNotifications.IsAvailable;

    public override string RefusedText => "Allow notifications for DAQiFi in System Settings > Notifications. Then turn this on again.";

    public override void PlaySound() => Queue(() => _start(Program(Player, SoundFile)));

    public override Task<bool> AskToNotifyAsync() => MacNotifications.AskAsync();

    public override void Notify(int id, string title, string text, bool withSound)
    {
        if (withSound) { PlaySound(); }
        Queue(() => MacNotifications.Show(NameOf(id), title, text));
    }

    public override void Withdraw(int id) => Queue(() => MacNotifications.Remove(NameOf(id)));

    private static string NameOf(int id) => $"alarm-{id}";
}
