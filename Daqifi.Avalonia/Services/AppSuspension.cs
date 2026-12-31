namespace Daqifi.Avalonia.Services;

/// <summary>
/// Tells the app that the system is about to stop it for a while with a stream running. Only iOS does that:
/// Android keeps the app alive with a foreground service. On the UI thread.
/// </summary>
public static class AppSuspension
{
    public static event Action? Suspending;

    public static event Action? Resumed;

    /// <summary>Returns whether somebody had something to do.</summary>
    public static bool Suspend()
    {
        Suspending?.Invoke();
        return Suspending is not null;
    }

    public static void Resume() => Resumed?.Invoke();
}
