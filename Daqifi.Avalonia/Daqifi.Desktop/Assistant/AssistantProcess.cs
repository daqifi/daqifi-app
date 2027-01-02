namespace Daqifi.Desktop.Assistant;

/// <summary>
/// Tells the program that an assistant started from a window of the app. Both have the same file and the same name, but
/// this one has no window, no board and no data. It must not hold up an update, and nobody can close it as a window.
/// </summary>
/// <remarks>
/// It holds a named object of the system with its process id. The system removes the object when the process ends, and shows
/// it to other users too, who can't read the command line of the process.
/// </remarks>
public static class AssistantProcess
{
    private static string NameOf(int processId) => $@"Global\DAQiFi-assistant-{processId}";

    /// <summary>Says that this process is the program of an assistant, until it ends or the result is disposed.</summary>
    public static IDisposable? Announce()
    {
        try
        {
            return new Mutex(false, NameOf(Environment.ProcessId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException or PlatformNotSupportedException)
        {
            // The assistant works without it. Only an update then waits until it is closed.
            return null;
        }
    }

    /// <summary>True when this process is the program of an assistant. False when that is not known.</summary>
    public static bool Is(int processId)
    {
        try
        {
            if (!Mutex.TryOpenExisting(NameOf(processId), out var held)) { return false; }
            held.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // It is there, and another user has it.
            return OperatingSystem.IsWindows();
        }
        catch (Exception ex) when (ex is IOException or WaitHandleCannotBeOpenedException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
