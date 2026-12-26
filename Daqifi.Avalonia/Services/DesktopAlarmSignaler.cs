using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Avalonia.Services;

/// <summary>What the signalers of macOS, Windows and Linux share.</summary>
public abstract class DesktopAlarmSignaler : IAlarmSignaler
{
    private Task _last = Task.CompletedTask;

    /// <summary>The one for this computer, or null when there is none.</summary>
    public static IAlarmSignaler? Create() =>
        OperatingSystem.IsMacOS() ? new MacAlarmSignaler()
        : OperatingSystem.IsWindows() ? new WindowsAlarmSignaler()
        : OperatingSystem.IsLinux() ? new LinuxAlarmSignaler()
        : null;

    public abstract bool CanPlaySound { get; }

    public abstract bool CanNotify { get; }

    public bool IsAppInFront =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.Windows.Any(w => w.IsActive);

    public string NotificationHint => "It comes while another app is in front";

    public virtual string RefusedText => string.Empty;

    public abstract void PlaySound();

    public virtual Task<bool> AskToNotifyAsync() => Task.FromResult(true);

    public abstract void Notify(int id, string title, string text, bool withSound);

    public virtual void Withdraw(int id)
    {
    }

    /// <summary>
    /// Runs <paramref name="action"/> after the ones before it, on another thread: to start a program or to
    /// call the desktop can take long, and the UI thread draws a stream.
    /// </summary>
    protected void Queue(Action action) => _last = _last.ContinueWith(_ =>
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not make the sound or the notification of an alarm.");
        }
    }, TaskScheduler.Default);

    /// <summary>A program with its arguments as a list. No shell reads them.</summary>
    protected static ProcessStartInfo Program(string path, params string[] arguments) =>
        new(path, arguments) { UseShellExecute = false, CreateNoWindow = true };

    protected static void Start(ProcessStartInfo program) => ExternalLaunch.Start(program)?.Dispose();
}
