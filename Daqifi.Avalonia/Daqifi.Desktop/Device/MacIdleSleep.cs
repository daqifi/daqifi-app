using System.Runtime.InteropServices;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Asks macOS not to go to sleep by itself while a device streams (<c>PreventUserIdleSystemSleep</c>).
/// </summary>
/// <remarks>
/// The display can still turn off, and the Mac still sleeps when the user closes the lid, selects
/// Sleep, or the battery is low. No system setting changes, and macOS ends the request with the
/// process, so a crash does not keep the Mac awake. <c>pmset -g assertions</c> shows the request.
/// Only <see cref="KeepAwakeOwner"/> calls this, from its one thread.
/// </remarks>
/// <param name="reason">What <c>pmset</c> and Activity Monitor show as the reason, in ASCII.</param>
internal sealed partial class MacIdleSleep(string reason)
{
    private const string IoKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100;
    private const uint LevelOn = 255;

    // 0 is kIOPMNullAssertionID: no request.
    private uint _assertion;

    public void Set(bool keepAwake)
    {
        if (keepAwake) { Prevent(); } else { Allow(); }
    }

    private void Prevent()
    {
        var type = CFStringCreateWithCString(0, "PreventUserIdleSystemSleep", Utf8);
        var name = CFStringCreateWithCString(0, reason, Utf8);
        var result = IOPMAssertionCreateWithName(type, LevelOn, name, out _assertion);
        CFRelease(type);
        CFRelease(name);

        if (result != 0)
        {
            _assertion = 0;
            AppLogger.Instance.Warning($"Could not keep the Mac awake while streaming (IOKit error 0x{result:X8}).");
            return;
        }

        AppLogger.Instance.Information("Preventing idle sleep of the Mac during streaming.");
    }

    private void Allow()
    {
        if (_assertion == 0) { return; }

        var result = IOPMAssertionRelease(_assertion);
        _assertion = 0;
        if (result != 0)
        {
            AppLogger.Instance.Warning($"Could not let the Mac sleep after streaming (IOKit error 0x{result:X8}).");
            return;
        }

        AppLogger.Instance.Information("Allowing idle sleep of the Mac after streaming.");
    }

    [LibraryImport(IoKit)]
    private static partial uint IOPMAssertionCreateWithName(nint type, uint level, nint name, out uint assertion);

    [LibraryImport(IoKit)]
    private static partial uint IOPMAssertionRelease(uint assertion);

    [LibraryImport(CoreFoundation, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CFStringCreateWithCString(nint allocator, string text, uint encoding);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(nint reference);
}
