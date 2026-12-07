using System.Diagnostics;
using System.IO;
using Daqifi.Core.Communication.Transport;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device.SerialDevice;

/// <summary>A process that has a serial device node open.</summary>
/// <param name="ProcessId">The process ID.</param>
/// <param name="ProcessName">The command name, as the operating system reports it.</param>
internal readonly record struct SerialPortHolder(int ProcessId, string ProcessName);

/// <summary>
/// Finds the other programs that have a serial port open, so that a USB connect can stop before it
/// shares the port with them (#885).
/// </summary>
/// <remarks>
/// <para>
/// On Windows the open itself fails with <see cref="UnauthorizedAccessException"/> when another
/// process has the port. On macOS and Linux it fails only when the first program asked for exclusive
/// use (TIOCEXCL). <c>cat</c>, <c>screen</c> and most serial monitors do not, so the open succeeds,
/// both programs read the port, and each one gets only part of every frame. The app then loses most
/// of its samples, or its connect times out after many seconds, and nothing names the cause.
/// </para>
/// <para>
/// The check fails open: when <c>lsof</c> is missing, fails or takes too long, the connect goes on as
/// it did before this check existed.
/// </para>
/// </remarks>
internal static class SerialPortHolderCheck
{
    /// <summary>How long <c>lsof</c> may run. It takes about 0.2 s on a Mac.</summary>
    private const int LsofTimeoutMs = 2000;

    private static readonly string[] LsofPaths = ["/usr/sbin/lsof", "/usr/bin/lsof", "/sbin/lsof", "/bin/lsof"];

    /// <summary>
    /// The names of the other programs that have <paramref name="portName"/> open. Empty when there
    /// are none, on Windows and mobile, and when the check itself fails.
    /// </summary>
    /// <remarks>Starts a process and waits for it, so do not call this on the UI thread.</remarks>
    internal static IReadOnlyList<string> FindOtherHolders(string portName) =>
        OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()
            ? FindOtherHolders(portName, ListHoldersWithLsof, Environment.ProcessId)
            : [];

    /// <summary>
    /// The decision behind <see cref="FindOtherHolders(string)"/>, with the process lister and this
    /// process's ID given, so that a test can supply both.
    /// </summary>
    /// <param name="portName">The port the app is about to open.</param>
    /// <param name="listHolders">Lists the processes that have any of the given device nodes open.</param>
    /// <param name="ownProcessId">This process. It never blocks its own connect.</param>
    internal static IReadOnlyList<string> FindOtherHolders(
        string portName,
        Func<IReadOnlyList<string>, IReadOnlyList<SerialPortHolder>> listHolders,
        int ownProcessId)
    {
        IReadOnlyList<SerialPortHolder> holders;
        try
        {
            holders = listHolders(DeviceNodesOf(portName));
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(
                ex, $"Could not check whether another program has {portName} open; connecting anyway");
            return [];
        }

        return holders
            .Where(holder => holder.ProcessId != ownProcessId)
            .Select(holder => holder.ProcessName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// A hint for the USB tab of the connection dialog while its search finds no device: the first
    /// USB modem port that another program has open, and that program. Null when there is none, on
    /// Windows and mobile, and when <c>lsof</c> is not installed (#885).
    /// </summary>
    /// <remarks>
    /// The search opens each port and asks the device who it is. On macOS and Linux that open does not
    /// fail when another program has the port, so the two programs share the reply, and the search
    /// finds the device only some of the time. Without this hint, the tab shows "Scanning…" and
    /// nothing else. Starts a process for each USB modem port, so do not call this on the UI thread.
    /// </remarks>
    internal static string? DescribeBusyUsbModemPorts()
    {
        if (!CanListHolders())
        {
            return null;
        }

        string[] portNames;
        try
        {
            portNames = SerialStreamTransport.GetAvailablePortNames();
        }
        catch (Exception)
        {
            // The search enumerates the same ports, and reports its own failure.
            return null;
        }

        return DescribeBusyUsbModemPorts(portNames, FindOtherHolders);
    }

    /// <summary>
    /// The decision behind <see cref="DescribeBusyUsbModemPorts()"/>, with the port list and the
    /// holder lookup given, so that a test can supply both.
    /// </summary>
    internal static string? DescribeBusyUsbModemPorts(
        IReadOnlyList<string> portNames,
        Func<string, IReadOnlyList<string>> findOtherHolders)
    {
        foreach (var port in UsbModemPortsOf(portNames))
        {
            var holders = findOtherHolders(port);
            if (holders.Count > 0)
            {
                return $"{HaveOpen(holders, port)} " +
                       $"If your DAQiFi device is on this port, close {JoinNames(holders)} to find the device.";
            }
        }

        return null;
    }

    /// <summary>
    /// A hint for a device row that the USB tab already lists: the programs that opened its port
    /// after the search found the device. Null when there are none, on Windows and mobile, and when
    /// <c>lsof</c> is not installed (#902).
    /// </summary>
    /// <remarks>Starts a process, so do not call this on the UI thread.</remarks>
    internal static string? DescribeListedPortHolders(string portName) =>
        CanListHolders() ? DescribeListedPortHolders(portName, FindOtherHolders) : null;

    /// <summary>
    /// The decision behind <see cref="DescribeListedPortHolders(string)"/>, with the holder lookup
    /// given, so that a test can supply it.
    /// </summary>
    internal static string? DescribeListedPortHolders(
        string portName,
        Func<string, IReadOnlyList<string>> findOtherHolders)
    {
        var holders = findOtherHolders(portName);
        return holders.Count > 0
            ? $"{HaveOpen(holders, portName)} Close {JoinNames(holders)}, then connect."
            : null;
    }

    /// <summary>"cat has /dev/cu.usbmodem1101 open.", "cat and screen have … open."</summary>
    private static string HaveOpen(IReadOnlyList<string> holders, string portName) =>
        $"{JoinNames(holders)} {(holders.Count == 1 ? "has" : "have")} {portName} open.";

    /// <summary>
    /// Whether this machine can name a port's holders. With no <c>lsof</c>, each check would only log
    /// the same warning on every discovery pass.
    /// </summary>
    private static bool CanListHolders() =>
        (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) && LsofPaths.Any(File.Exists);

    /// <summary>
    /// The ports that can be a DAQiFi device: USB CDC ports, which macOS names
    /// <c>/dev/cu.usbmodem*</c> and Linux names <c>/dev/ttyACM*</c>. A <c>/dev/tty.</c> twin is left
    /// out when its <c>/dev/cu.</c> node is listed, because <see cref="DeviceNodesOf"/> checks both.
    /// </summary>
    internal static IEnumerable<string> UsbModemPortsOf(IReadOnlyList<string> portNames) =>
        portNames.Where(port =>
            port.StartsWith("/dev/cu.usbmodem", StringComparison.Ordinal) ||
            port.StartsWith("/dev/ttyACM", StringComparison.Ordinal) ||
            (port.StartsWith("/dev/tty.usbmodem", StringComparison.Ordinal) &&
             !portNames.Contains("/dev/cu." + port["/dev/tty.".Length..], StringComparer.Ordinal)));

    /// <summary>"cat", "cat and screen", "cat, screen and minicom".</summary>
    internal static string JoinNames(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "Another program",
        1 => names[0],
        _ => $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}",
    };

    /// <summary>
    /// The device nodes of <paramref name="portName"/>. macOS gives each serial port two nodes,
    /// <c>/dev/cu.X</c> and <c>/dev/tty.X</c>, and a program on either one shares the same bytes.
    /// </summary>
    internal static IReadOnlyList<string> DeviceNodesOf(string portName)
    {
        const string calloutPrefix = "/dev/cu.";
        const string dialinPrefix = "/dev/tty.";

        if (portName.StartsWith(calloutPrefix, StringComparison.Ordinal))
        {
            return [portName, dialinPrefix + portName[calloutPrefix.Length..]];
        }

        if (portName.StartsWith(dialinPrefix, StringComparison.Ordinal))
        {
            return [portName, calloutPrefix + portName[dialinPrefix.Length..]];
        }

        return [portName];
    }

    /// <summary>
    /// Reads the output of <c>lsof -F pc</c>: a <c>p</c> line with each process ID, then a
    /// <c>c</c> line with its command name. Other lines (such as <c>f</c>, the file descriptor) are
    /// ignored.
    /// </summary>
    internal static IReadOnlyList<SerialPortHolder> ParseLsofFields(string output)
    {
        var holders = new List<SerialPortHolder>();
        int? processId = null;

        foreach (var line in output.Split('\n'))
        {
            if (line.Length < 2) { continue; }

            switch (line[0])
            {
                case 'p':
                    processId = int.TryParse(line.AsSpan(1).TrimEnd('\r'), out var id) ? id : null;
                    break;
                case 'c' when processId is { } pid:
                    holders.Add(new SerialPortHolder(pid, line[1..].TrimEnd('\r')));
                    processId = null;
                    break;
            }
        }

        return holders;
    }

    private static IReadOnlyList<SerialPortHolder> ListHoldersWithLsof(IReadOnlyList<string> deviceNodes)
    {
        var lsof = LsofPaths.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("lsof was not found.");

        var startInfo = new ProcessStartInfo(lsof)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        // -w: no warnings. -F pc: machine-readable process ID and command name. +c 0: the full
        // command name, not the first 9 characters. A node that does not exist (the tty. twin of a
        // port that has none) only makes lsof print an error and exit 1; it still lists the others.
        foreach (var argument in new[] { "-w", "-F", "pc", "+c", "0", "--" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var node in deviceNodes)
        {
            startInfo.ArgumentList.Add(node);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("lsof did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(LsofTimeoutMs))
        {
            try { process.Kill(); } catch (Exception) { /* best effort: it can exit on its own first */ }
            throw new TimeoutException($"lsof did not finish within {LsofTimeoutMs} ms.");
        }

        return ParseLsofFields(output.GetAwaiter().GetResult());
    }
}
