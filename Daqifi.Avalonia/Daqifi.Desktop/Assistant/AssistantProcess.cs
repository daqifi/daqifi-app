using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Daqifi.Desktop.Assistant;

/// <summary>
/// Tells the program that an assistant started from a window of the app. Both have the same file and the same name, but
/// this one has no window, no board and no data. It must not hold up an update, and nobody can close it as a window.
/// </summary>
/// <remarks>
/// The system says with which arguments a process runs, so no other program can make a window look like an assistant.
/// Another user's process does not show them on Windows. It counts as a window then: it can have a recording.
/// </remarks>
public static class AssistantProcess
{
    private const uint QueryLimitedInformation = 0x1000;
    private const int CommandLineInformation = 60;

    // CTL_KERN and KERN_PROCARGS2 of sys/sysctl.h, and the most that macOS lets a program have (ARG_MAX).
    private const int ControlKernel = 1;
    private const int KernelProcessArguments = 49;
    private const int MacArgumentsLimit = 1 << 20;

    /// <summary>True only when the system says that this process of DAQiFi was started as the program of an assistant.</summary>
    public static bool Is(int processId)
    {
        try
        {
            var arguments = OperatingSystem.IsWindows() ? OnWindows(processId)
                : OperatingSystem.IsLinux() ? File.ReadAllText($"/proc/{processId}/cmdline").Split('\0')
                : OperatingSystem.IsMacOS() ? OnMac(processId)
                : null;
            return arguments?.Contains(AssistantEndpoint.Argument, StringComparer.Ordinal) == true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>"ps" would put all arguments in one line, and one argument with spaces would look like several.</summary>
    [SupportedOSPlatform("macos")]
    private static string[]? OnMac(int processId)
    {
        var answer = new byte[MacArgumentsLimit];
        nint size = answer.Length;
        return sysctl([ControlKernel, KernelProcessArguments, processId], 3, answer, ref size, IntPtr.Zero, 0) == 0
            ? ArgumentsInMacAnswer(answer.AsSpan(0, (int)size))
            : null;
    }

    /// <summary>
    /// The arguments without the program. The answer is the number of arguments (4 bytes), the path of the program, zeros, and
    /// then each argument with a zero at its end, the program first. The environment follows, and is not read.
    /// </summary>
    internal static string[]? ArgumentsInMacAnswer(ReadOnlySpan<byte> answer)
    {
        if (answer.Length < sizeof(int)) { return null; }
        var count = BitConverter.ToInt32(answer);
        var rest = answer[sizeof(int)..];
        var end = rest.IndexOf((byte)0);
        if (end < 0) { return null; }
        rest = rest[end..].TrimStart((byte)0);

        var arguments = new List<string>();
        for (var i = 0; i < count; i++)
        {
            end = rest.IndexOf((byte)0);
            if (end < 0) { return null; }
            if (i > 0) { arguments.Add(Encoding.UTF8.GetString(rest[..end])); }
            rest = rest[(end + 1)..];
        }

        return [.. arguments];
    }

    [SupportedOSPlatform("windows")]
    private static string[]? OnWindows(int processId)
    {
        var process = OpenProcess(QueryLimitedInformation, false, (uint)processId);
        if (process == IntPtr.Zero) { return null; }
        var buffer = IntPtr.Zero;
        try
        {
            // The answer is a UNICODE_STRING (its length in bytes, and where it is), and the text after it in the same buffer.
            _ = NtQueryInformationProcess(process, CommandLineInformation, IntPtr.Zero, 0, out var size);
            if (size is <= 0 or > 1 << 20) { return null; }
            buffer = Marshal.AllocHGlobal(size);
            if (NtQueryInformationProcess(process, CommandLineInformation, buffer, size, out _) != 0) { return null; }
            var text = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size), (ushort)Marshal.ReadInt16(buffer) / 2);
            return Split(text);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            CloseHandle(process);
        }
    }

    /// <summary>The arguments without the program, as Windows splits them.</summary>
    [SupportedOSPlatform("windows")]
    private static string[]? Split(string commandLine)
    {
        if (commandLine.Length == 0) { return null; }
        var list = CommandLineToArgvW(commandLine, out var count);
        if (list == IntPtr.Zero) { return null; }
        try
        {
            return [.. Enumerable.Range(1, Math.Max(0, count - 1)).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(list, i * IntPtr.Size)) ?? "")];
        }
        finally
        {
            LocalFree(list);
        }
    }

    [DllImport("libc")]
    private static extern int sysctl(int[] name, uint nameLength, byte[] answer, ref nint size, IntPtr newValue, nint newSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int kind, IntPtr buffer, int size, out int needed);

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
