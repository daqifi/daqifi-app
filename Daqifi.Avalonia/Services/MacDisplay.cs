using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Waits at the start of the app until a display is on (#1458). Avalonia's macOS backend starts its
/// render timer from a CoreVideo display link, and with no active display (all asleep, or none
/// connected) that fails with -6661 and the app stopped with a crash, before any code of ours could
/// catch it and try again: an AppBuilder can be set up only once.
/// </summary>
public static class MacDisplay
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    [SupportedOSPlatform("macos")]
    public static void WaitUntilOn() => WaitUntilOn(IsOn, () => Thread.Sleep(Interval), Console.Error.WriteLine);

    /// <summary>Says so once and waits while <paramref name="isOn"/> is false. No limit: the window
    /// has nowhere to open until then.</summary>
    internal static void WaitUntilOn(Func<bool> isOn, Action wait, Action<string> say)
    {
        if (isOn()) { return; }

        say("DAQiFi: no display is on. The app starts when a display is on.");
        do { wait(); } while (!isOn());
    }

    /// <summary>The call Avalonia makes. True also when it cannot be made, so that this check alone
    /// never keeps the app from starting.</summary>
    [SupportedOSPlatform("macos")]
    private static bool IsOn()
    {
        try
        {
            var error = CVDisplayLinkCreateWithActiveCGDisplays(out var link);
            if (link != IntPtr.Zero) { CVDisplayLinkRelease(link); }
            return error == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return true;
        }
    }

    private const string CORE_VIDEO = "/System/Library/Frameworks/CoreVideo.framework/CoreVideo";

    [DllImport(CORE_VIDEO)]
    [SupportedOSPlatform("macos")]
    private static extern int CVDisplayLinkCreateWithActiveCGDisplays(out IntPtr link);

    [DllImport(CORE_VIDEO)]
    [SupportedOSPlatform("macos")]
    private static extern void CVDisplayLinkRelease(IntPtr link);
}
