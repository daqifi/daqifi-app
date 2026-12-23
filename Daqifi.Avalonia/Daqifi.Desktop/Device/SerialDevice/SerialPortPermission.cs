using System.IO;

namespace Daqifi.Desktop.Device.SerialDevice;

/// <summary>
/// What to tell a user who may not open a serial port (#1240). Core says when that is the cause
/// (<see cref="Daqifi.Core.Device.Discovery.BusySerialPortReason.AccessDenied"/>).
/// </summary>
/// <remarks>
/// On Linux a USB serial port is <c>crw-rw---- root dialout</c> (<c>uucp</c> on Arch). A new user is
/// not in that group, so every open fails. After <c>usermod -aG</c> the groups change only for a new
/// login.
/// </remarks>
internal static class SerialPortPermission
{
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
    /// What the user must do to open <paramref name="portName"/>: the one command that adds them to
    /// the serial group, and the new login that the command needs. macOS has no such group: all users
    /// may open a serial port, unless somebody changed its permissions.
    /// </summary>
    internal static string Describe(string portName) => OperatingSystem.IsLinux()
        ? Describe(portName, GroupValue.Value)
        : $"This user has no permission to open {portName}.";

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
}
