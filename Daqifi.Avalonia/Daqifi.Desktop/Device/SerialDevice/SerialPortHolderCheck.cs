using System.Diagnostics;
using System.IO;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device.SerialDevice;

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
/// <para>
/// The connection dialog's hints do not run <c>lsof</c> here. Core's discovery finds the holders of
/// each port it does not probe and reports them in <see cref="DiscoveryPassReport.BusyPorts"/>
/// (Core 2.1.0, daqifi-core#1098). Core has no such check before a connect, so this one stays.
/// </para>
/// </remarks>
internal static class SerialPortHolderCheck
{
    /// <summary>How long <c>lsof</c> may run. It takes about 0.2 s on a Mac.</summary>
    private const int LsofTimeoutMs = 2000;

    private static readonly Lazy<string> OwnProcessNameValue = new(static () =>
    {
        using var own = Process.GetCurrentProcess();
        return own.ProcessName;
    });

    /// <summary>The process name of this app. A holder with this name is another DAQiFi window.</summary>
    internal static string OwnProcessName => OwnProcessNameValue.Value;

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

        return OtherHolderNames(holders, ownProcessId);
    }

    /// <summary>
    /// The names of the processes in <paramref name="holders"/> other than this one, each name once.
    /// A process with no name is left out.
    /// </summary>
    /// <param name="holders">The processes that have a port open.</param>
    /// <param name="ownProcessId">This process. It never counts as a holder of its own port.</param>
    internal static IReadOnlyList<string> OtherHolderNames(IEnumerable<SerialPortHolder> holders, int ownProcessId) =>
        holders
            .Where(holder => holder.ProcessId != ownProcessId)
            .Select(holder => holder.ProcessName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// A hint for the USB tab of the connection dialog while its search finds no device: the first
    /// port that the pass did not probe because another program has it open, and that program
    /// (#885). Null when there is none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Core does not open a port that another program has open, so the device on it is not found.
    /// Without this hint, the tab shows "Scanning…" and nothing else.
    /// </para>
    /// <para>
    /// On Windows the failed open does not name the holders, so Core reports the port with none.
    /// The hint then names only the port (#1145). It also names another DAQiFi window when one is
    /// open, because a second window is the most likely holder. A port whose holders are known is
    /// named first, because its hint is more specific.
    /// </para>
    /// <para>
    /// On Linux a port that this user may not open is reported busy too, with no holders
    /// (daqifi-core#1210). Its hint says how to get access, not that another program has it open
    /// (#1240). It comes first: while the user has no access, closing a program does not help.
    /// </para>
    /// </remarks>
    /// <param name="busyPorts">The busy ports of the pass (<see cref="DiscoveryPassReport.BusyPorts"/>).</param>
    /// <param name="ownProcessId">This process. A port it has open itself gives no hint.</param>
    /// <param name="ownPorts">
    /// The ports of the devices that this app has connected. They give no hint: when the holders are
    /// not known, the process ID cannot show that the holder is this app.
    /// </param>
    /// <param name="ownProcessName">The process name of this app, to recognize another DAQiFi window.</param>
    /// <param name="anotherWindowIsOpen">True when another DAQiFi window is open (<see cref="IsAnotherWindowOpen"/>).</param>
    /// <param name="deniedPorts">
    /// The busy ports that this user may not open (<see cref="SerialPortPermission.IsDenied"/>).
    /// Always empty on Windows and macOS.
    /// </param>
    internal static string? DescribeBusyPorts(
        IReadOnlyList<BusySerialPort> busyPorts,
        int ownProcessId,
        IReadOnlyCollection<string>? ownPorts = null,
        string? ownProcessName = null,
        bool anotherWindowIsOpen = false,
        IReadOnlyCollection<string>? deniedPorts = null)
    {
        var otherPorts = busyPorts
            .Where(port => ownPorts is null || !ownPorts.Contains(port.PortName, StringComparer.OrdinalIgnoreCase))
            .ToList();

        var denied = otherPorts.FirstOrDefault(port => deniedPorts?.Contains(port.PortName) == true);
        if (denied is not null) { return SerialPortPermission.Describe(denied.PortName); }

        foreach (var port in otherPorts)
        {
            var holders = OtherHolderNames(port.Holders, ownProcessId);
            if (holders.Count > 0)
            {
                return $"{HaveOpen(holders, port.PortName, ownProcessName)} " +
                       $"If your DAQiFi device is on this port, close {CloseNames(holders, ownProcessName)} to find the device.";
            }
        }

        var unnamed = otherPorts.FirstOrDefault(port => port.Holders.Count == 0);
        if (unnamed is null) { return null; }

        return anotherWindowIsOpen
            ? $"Another DAQiFi window or another program has {unnamed.PortName} open. " +
              "If your DAQiFi device is on this port, close the other window or program to find the device."
            : $"Another program has {unnamed.PortName} open. " +
              "If your DAQiFi device is on this port, close that program to find the device.";
    }

    /// <summary>
    /// A hint for a device row that the USB tab already lists: the programs that opened its port
    /// after the search found the device (#902). Null when there are none, and when the holders are
    /// not known.
    /// </summary>
    /// <param name="portName">The port of the row.</param>
    /// <param name="busyPorts">The busy ports of the pass (<see cref="DiscoveryPassReport.BusyPorts"/>).</param>
    /// <param name="ownProcessId">This process. A device it has connected gives no hint.</param>
    /// <param name="ownProcessName">The process name of this app, to recognize another DAQiFi window.</param>
    internal static string? DescribeListedPortHolders(
        string portName,
        IReadOnlyList<BusySerialPort> busyPorts,
        int ownProcessId,
        string? ownProcessName = null)
    {
        var port = busyPorts.FirstOrDefault(p => string.Equals(p.PortName, portName, StringComparison.OrdinalIgnoreCase));
        IReadOnlyList<string> holders = port is null ? [] : OtherHolderNames(port.Holders, ownProcessId);
        return holders.Count > 0
            ? $"{HaveOpen(holders, portName, ownProcessName)} Close {CloseNames(holders, ownProcessName)}, then connect."
            : null;
    }

    /// <summary>
    /// True when another process of this app is running: another DAQiFi window. False when the
    /// check fails.
    /// </summary>
    /// <remarks>Lists the processes of the machine, so do not call this on the UI thread.</remarks>
    internal static bool IsAnotherWindowOpen()
    {
        try
        {
            using var own = Process.GetCurrentProcess();
            var same = Process.GetProcessesByName(own.ProcessName);
            try
            {
                return same.Any(process => process.Id != own.Id);
            }
            finally
            {
                foreach (var process in same) { process.Dispose(); }
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// "cat has /dev/cu.usbmodem1101 open.", "cat and screen have … open.", and "Another DAQiFi
    /// window has … open." when the holder is another process of this app.
    /// </summary>
    private static string HaveOpen(IReadOnlyList<string> holders, string portName, string? ownProcessName)
    {
        const string anotherWindow = "another DAQiFi window";
        var names = JoinNames(holders.Select(name => IsThisApp(name, ownProcessName) ? anotherWindow : name).ToList());
        // A program name keeps its own case ("cat"), but the sentence must not start with "another".
        if (names.StartsWith(anotherWindow, StringComparison.Ordinal)) { names = "A" + names[1..]; }
        return $"{names} {(holders.Count == 1 ? "has" : "have")} {portName} open.";
    }

    /// <summary>The holders as the object of "close": "cat", "the other DAQiFi window".</summary>
    private static string CloseNames(IReadOnlyList<string> holders, string? ownProcessName) =>
        JoinNames(holders.Select(name => IsThisApp(name, ownProcessName) ? "the other DAQiFi window" : name).ToList());

    private static bool IsThisApp(string processName, string? ownProcessName) =>
        !string.IsNullOrEmpty(ownProcessName) &&
        string.Equals(processName, ownProcessName, StringComparison.OrdinalIgnoreCase);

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
                    holders.Add(new SerialPortHolder { ProcessId = pid, ProcessName = line[1..].TrimEnd('\r') });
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
