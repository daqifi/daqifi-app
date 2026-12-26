using System.Runtime.InteropServices;

namespace Daqifi.Desktop.Device;

/// <summary>
/// A clock whose time stamps also count the time that the computer sleeps, as a device does that
/// logs to its SD card. Nobody can set it, so a change of the system time does not move it.
/// </summary>
/// <remarks>
/// The time stamps of <see cref="TimeProvider.System"/> count the sleep on Windows only. On macOS,
/// iOS, Linux and Android they stand still.
/// </remarks>
// Downstream-only: no upstream counterpart.
internal sealed partial class ClockThroughSleep : TimeProvider
{
    private const long NanosecondsPerSecond = 1_000_000_000;

    /// <summary>CLOCK_MONOTONIC_RAW of macOS and iOS, and CLOCK_BOOTTIME of Linux and Android.</summary>
    private const int AppleClock = 4, LinuxClock = 7;

    private static readonly TimeProvider Shared = new ClockThroughSleep();

    /// <summary>This clock, or the usual one where the system does not have it.</summary>
    internal static TimeProvider Default { get; } = Works() ? Shared : System;

    private ClockThroughSleep() { }

    public override long TimestampFrequency => NanosecondsPerSecond;

    public override long GetTimestamp()
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
        {
            return (long)AppleNanoseconds(AppleClock);
        }

        return LinuxTime(LinuxClock, out var time) == 0
            ? time.Seconds * NanosecondsPerSecond + time.Nanoseconds
            : throw new PlatformNotSupportedException();
    }

    private static bool Works()
    {
        if (OperatingSystem.IsWindows()) { return false; }
        try
        {
            return Shared.GetTimestamp() > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeSpec
    {
        internal nint Seconds;
        internal nint Nanoseconds;
    }

    [LibraryImport("libSystem.dylib", EntryPoint = "clock_gettime_nsec_np")]
    private static partial ulong AppleNanoseconds(int clock);

    [LibraryImport("libc", EntryPoint = "clock_gettime")]
    private static partial int LinuxTime(int clock, out TimeSpec time);
}
