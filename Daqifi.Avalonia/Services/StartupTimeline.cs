using System.Diagnostics;
using System.Runtime;
using System.Text;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Cold-start timing marks on the phone heads (#844).
/// </summary>
/// <remarks>
/// Each mark goes to standard output at once. On Android that is logcat, tag <c>DOTNET</c>, so
/// <c>adb logcat -s DOTNET</c> shows where a cold start spends its time, next to the system's own
/// <c>Displayed</c> line. When the logger has started, the marks so far also go to the app log as
/// one entry. The app log is not written at each mark, because the logger itself starts after them.
/// Each mark also has the number of methods that the phone compiled until then. A method that
/// startup.aotprofile names is not in that number, so a larger number shows an old profile.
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

        var line = $"+{Clock.ElapsedMilliseconds} ms [thread {Environment.CurrentManagedThreadId}] {phase}" +
            $" ({JitInfo.GetCompiledMethodCount()} methods compiled)";
        lock (Marks) { Marks.AppendLine(line); }
        Console.WriteLine($"DAQIFI-STARTUP {line}");
    }

    /// <summary>Records the first animation-frame callback. Only the first call does anything.</summary>
    /// <remarks>
    /// The callback comes when Avalonia prepares the first frame, before its layout and render. It
    /// does not prove that the frame was shown. Compare builds with Android's own
    /// <c>Displayed</c> line or <c>am start -W</c>, not with this mark.
    /// </remarks>
    public static void FirstFrame()
    {
        if (!Enabled) { return; }

        lock (Marks)
        {
            if (_firstFrameSeen) { return; }
            _firstFrameSeen = true;
        }
        Mark("first frame: animation callback (before layout and render; not proof of display)");
    }

    /// <summary>
    /// Writes all marks so far to the app log as one entry. Called once the logger has started:
    /// using <see cref="AppLogger.Instance"/> from here earlier would start the logger and Sentry
    /// before the first frame, which is what the marks exist to show.
    /// </summary>
    public static void WriteToAppLog()
    {
        if (!Enabled) { return; }

        string marks;
        lock (Marks) { marks = Marks.ToString(); }
        AppLogger.Instance.Information($"Cold start timeline (#844):{Environment.NewLine}{marks}");
    }
}
