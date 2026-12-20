using System.IO;
using System.Runtime.InteropServices;

namespace Daqifi.Desktop.Device.SerialDevice;

/// <summary>
/// Linux only: whether this user may open a serial port, and what to tell a user who may not
/// (#1240).
/// </summary>
/// <remarks>
/// <para>
/// On Linux a USB serial port is <c>crw-rw---- root dialout</c> (<c>uucp</c> on Arch). A new user is
/// not in that group, so every open fails. .NET reports that with the same
/// <see cref="UnauthorizedAccessException"/> as a port that another program holds, and Core reports
/// such a port as busy (daqifi-core#1210). Without this check the app tells the user to close a
/// program that does not exist.
/// </para>
/// <para>
/// <c>access(2)</c> answers the question for this process, with the groups it really has. That is
/// the correct test: after <c>usermod -aG</c> the groups change only for a new login.
/// </para>
/// </remarks>
internal static partial class SerialPortPermission
{
    private const int ReadOk = 4;
    private const int WriteOk = 2;

    /// <summary>"Permission denied" on Linux.</summary>
    private const int EACCES = 13;

    private static readonly Lazy<string> GroupValue = new(static () =>
    {
        try
        {
            return SerialGroupFrom(File.ReadAllText("/etc/group"));
        }
        catch (Exception)
        {
            return SerialGroupFrom(null);
        }
    });

    /// <summary>
    /// True when this process may not open <paramref name="portName"/> for reading and writing
    /// because of its permissions. False on every OS other than Linux, when the port does not
    /// exist, and when the check itself fails, so that the hints stay as they were.
    /// </summary>
    internal static bool IsDenied(string portName)
    {
        if (!OperatingSystem.IsLinux()) { return false; }

        try
        {
            return Access(portName, ReadOk | WriteOk) != 0 && Marshal.GetLastPInvokeError() == EACCES;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// What the user must do to open <paramref name="portName"/>: the one command that adds them to
    /// the serial group, and the new login that the command needs.
    /// </summary>
    internal static string Describe(string portName) => Describe(portName, GroupValue.Value);

    /// <inheritdoc cref="Describe(string)"/>
    /// <param name="portName">The port that the user may not open.</param>
    /// <param name="group">The group that owns serial ports on this system.</param>
    internal static string Describe(string portName, string group) =>
        $"Linux does not let this user open {portName}. " +
        $"To get access, run \"sudo usermod -aG {group} $USER\" in a terminal, " +
        "then log out of all sessions or restart the computer.";

    /// <summary>
    /// The group that owns serial ports, from the text of <c>/etc/group</c>: <c>dialout</c> (Debian,
    /// Ubuntu, Fedora, openSUSE) when it exists, otherwise <c>uucp</c> (Arch) when that exists,
    /// otherwise <c>dialout</c>. Debian has both groups, and there <c>dialout</c> owns the ports.
    /// </summary>
    internal static string SerialGroupFrom(string? etcGroup)
    {
        const string dialout = "dialout";
        const string uucp = "uucp";

        var names = (etcGroup ?? string.Empty)
            .Split('\n')
            .Select(line => line.Split(':')[0].Trim())
            .ToHashSet(StringComparer.Ordinal);

        return names.Contains(dialout) || !names.Contains(uucp) ? dialout : uucp;
    }

    [LibraryImport("libc", EntryPoint = "access", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string path, int mode);
}
