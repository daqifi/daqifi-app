using System.Diagnostics;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Uses the programs that most Linux desktops have: a player for the sound, and <c>notify-send</c>. It can do
/// only what it finds.
/// </summary>
internal sealed class LinuxAlarmSignaler : DesktopAlarmSignaler
{
    // Of the freedesktop sound theme.
    private const string SoundFile = "/usr/share/sounds/freedesktop/stereo/dialog-warning.oga";

    private readonly Action<ProcessStartInfo> _start;
    private readonly ProcessStartInfo? _sound;
    private readonly string? _notifySend;

    public LinuxAlarmSignaler() : this(FindInPath, File.Exists, Start)
    {
    }

    internal LinuxAlarmSignaler(Func<string, string?> find, Func<string, bool> fileExists, Action<ProcessStartInfo> start)
    {
        _start = start;
        _notifySend = find("notify-send");
        _sound = fileExists(SoundFile) && (find("paplay") ?? find("pw-play")) is { } player ? Program(player, SoundFile)
            : find("canberra-gtk-play") is { } canberra ? Program(canberra, "--id=dialog-warning")
            : null;
    }

    public override bool CanPlaySound => _sound is not null;

    public override bool CanNotify => _notifySend is not null;

    public override void PlaySound()
    {
        if (_sound is { } sound) { Queue(() => _start(sound)); }
    }

    public override void Notify(int id, string title, string text, bool withSound)
    {
        if (withSound) { PlaySound(); }
        if (_notifySend is { } path) { Queue(() => _start(NotifySend(path, title, text))); }
    }

    /// <summary>
    /// The title is plain text for every desktop, but the text can have markup, so only the title has the name of
    /// a channel. After <c>--</c> a name that begins with <c>-</c> is not an option.
    /// </summary>
    private static ProcessStartInfo NotifySend(string path, string title, string text) =>
        Program(path, "--app-name=DAQiFi", "--icon=dialog-warning", "--", title, text);

    private static string? FindInPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(folder => Path.Combine(folder, program)).FirstOrDefault(File.Exists);
}
