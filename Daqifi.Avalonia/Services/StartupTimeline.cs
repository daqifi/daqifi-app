using System.Diagnostics;
using System.Text;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Cold-start timing marks on the phone heads (#844).
/// </summary>
/// <remarks>
/// Each mark goes to standard output at once. On Android that is logcat, tag <c>DOTNET</c>, so
/// <c>adb logcat -s DOTNET</c> shows where a cold start spends its time, next to the system's own
/// <c>Displayed</c> line. At the first frame all marks also go to the app log as one entry. The
/// app log is not written at each mark, because the logger itself starts during these marks.
/// Desktop does nothing here: it has its own splash and its start-up was never the problem.
/// </remarks>
public static class StartupTimeline
{
    private static readonly bool Enabled = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly StringBuilder Marks = new();
    private static bool _firstFrameSeen;

    /// <summary>Records that start-up reached <paramref name="phase"/>.</summary>
    public static void Mark(string phase)
    {
        if (!Enabled) { return; }

        var line = $"+{Clock.ElapsedMilliseconds} ms [thread {Environment.CurrentManagedThreadId}] {phase}";
        lock (Marks) { Marks.AppendLine(line); }
        Console.WriteLine($"DAQIFI-STARTUP {line}");
    }

    /// <summary>
    /// Records the first frame, and writes all marks so far to the app log. Only the first call
    /// does anything.
    /// </summary>
    public static void FirstFrame()
    {
        if (!Enabled) { return; }

        string marks;
        lock (Marks)
        {
            if (_firstFrameSeen) { return; }
            _firstFrameSeen = true;
        }
        Mark("first frame");
        lock (Marks) { marks = Marks.ToString(); }
        // Off the UI thread: the logger can still be starting, and its first use waits for that.
        Task.Run(() => AppLogger.Instance.Information($"Cold start timeline (#844):{Environment.NewLine}{marks}"));
    }
}
