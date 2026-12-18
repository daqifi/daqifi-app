using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Device.SerialDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Pins the USB connect's check for other programs that have the port open (#885).
/// </summary>
/// <remarks>
/// On macOS and Linux the serial open succeeds when a program such as <c>cat</c> or <c>screen</c>
/// already has the port, and the two programs then split the board's bytes. The check runs
/// <c>lsof</c> before the open. These rows never start <c>lsof</c>: the process lister is a seam,
/// and the parser is fed captured <c>lsof -F pc</c> output. The connection dialog's hints are made
/// from the busy ports in Core's pass report, so their rows build that report's records.
/// </remarks>
public class SerialPortHolderCheckTests
{
    private const int OwnProcessId = 4242;
    private const string Port = "/dev/cu.usbmodem1101";

    [Fact]
    public void Another_process_on_the_port_is_named()
    {
        var holders = SerialPortHolderCheck.FindOtherHolders(
            Port, _ => [Holder(77703, "cat")], OwnProcessId);

        Assert.Equal(["cat"], holders);
    }

    [Fact]
    public void Nothing_on_the_port_lets_the_connect_go_on()
    {
        var holders = SerialPortHolderCheck.FindOtherHolders(Port, _ => [], OwnProcessId);

        Assert.Empty(holders);
    }

    [Fact]
    public void This_process_never_blocks_its_own_connect()
    {
        var holders = SerialPortHolderCheck.FindOtherHolders(
            Port,
            _ => [Holder(OwnProcessId, "Daqifi.Avalonia.Desktop"), Holder(9, "screen")],
            OwnProcessId);

        Assert.Equal(["screen"], holders);
    }

    /// <summary>A missing <c>lsof</c>, a timeout or any other fault must not stop a connect.</summary>
    [Fact]
    public void The_check_fails_open_when_the_lister_fails()
    {
        var holders = SerialPortHolderCheck.FindOtherHolders(
            Port, _ => throw new TimeoutException("lsof did not finish"), OwnProcessId);

        Assert.Empty(holders);
    }

    /// <summary>
    /// A program on the <c>tty.</c> node of a Mac port shares the same bytes as one on its
    /// <c>cu.</c> node, so both are asked about, and one program on both is named once.
    /// </summary>
    [Fact]
    public void Both_mac_device_nodes_are_checked_and_a_program_on_both_is_named_once()
    {
        IReadOnlyList<string>? asked = null;
        var holders = SerialPortHolderCheck.FindOtherHolders(
            Port,
            nodes =>
            {
                asked = nodes;
                return [Holder(12, "CoolTerm"), Holder(12, "CoolTerm")];
            },
            OwnProcessId);

        Assert.Equal(["/dev/cu.usbmodem1101", "/dev/tty.usbmodem1101"], asked);
        Assert.Equal(["CoolTerm"], holders);
    }

    [Theory]
    [InlineData("/dev/tty.usbmodem1101", "/dev/tty.usbmodem1101", "/dev/cu.usbmodem1101")]
    [InlineData("/dev/ttyACM0", "/dev/ttyACM0", null)]
    public void Device_nodes_of_a_port(string port, string first, string? second)
    {
        var nodes = SerialPortHolderCheck.DeviceNodesOf(port);

        Assert.Equal(second is null ? [first] : [first, second], nodes);
    }

    /// <summary>
    /// The shape <c>lsof -w -F pc +c 0</c> prints on macOS (p, c, then f lines), with a second
    /// process whose name has spaces and a CRLF line end.
    /// </summary>
    [Fact]
    public void Lsof_field_output_is_read_as_process_id_and_command_name()
    {
        const string output = "p77703\nccat\nf3\np812\ncArduino IDE Helper\r\nf5\nf6\n";

        var holders = SerialPortHolderCheck.ParseLsofFields(output);

        Assert.Equal(
            [Holder(77703, "cat"), Holder(812, "Arduino IDE Helper")],
            holders);
    }

    [Theory]
    [InlineData("")]
    [InlineData("pnot-a-number\ncghost\n")]
    [InlineData("cno-process-line\n")]
    public void Lsof_output_with_no_usable_process_lists_nothing(string output)
    {
        Assert.Empty(SerialPortHolderCheck.ParseLsofFields(output));
    }

    [Fact]
    public void The_message_names_the_program_and_says_what_to_do()
    {
        Assert.Equal(
            "cat has this port open. Close it, then connect again.",
            new SerialPortInUseException(Port, ["cat"]).Message);
        Assert.Equal(
            "cat, screen and CoolTerm have this port open. Close them, then connect again.",
            new SerialPortInUseException(Port, ["cat", "screen", "CoolTerm"]).Message);
    }

    /// <summary>
    /// The connect stops before it opens the port. The port here does not exist, so a connect that
    /// went on to the open would fail with a different exception.
    /// </summary>
    [Fact]
    public void A_held_port_stops_the_connect_with_the_holders_name()
    {
        string? askedAbout = null;
        var device = new SerialStreamingDevice("/dev/cu.daqifi-test-885")
        {
            FindOtherPortHolders = port =>
            {
                askedAbout = port;
                return ["cat"];
            },
        };

        Assert.False(device.Connect());

        Assert.Equal("/dev/cu.daqifi-test-885", askedAbout);
        var inUse = Assert.IsType<SerialPortInUseException>(device.LastConnectError);
        Assert.Equal("cat has this port open. Close it, then connect again.", inUse.Message);
        Assert.Equal("/dev/cu.daqifi-test-885", inUse.PortName);
    }

    /// <summary>The other half of the guard: no holder, no refusal.</summary>
    [Fact]
    public void A_port_nobody_holds_goes_on_to_the_open()
    {
        var device = new SerialStreamingDevice("/dev/cu.daqifi-test-885") { FindOtherPortHolders = _ => [] };

        Assert.False(device.Connect());

        Assert.NotNull(device.LastConnectError);
        Assert.IsNotType<SerialPortInUseException>(device.LastConnectError);
    }

    private static SerialPortHolder Holder(int processId, string processName) =>
        new() { ProcessId = processId, ProcessName = processName };

    private static BusySerialPort Busy(string portName, params SerialPortHolder[] holders) =>
        new() { PortName = portName, Holders = holders };

    /// <summary>
    /// The USB tab's hint while its search finds nothing (#885): it names the program and the port,
    /// and says what to do. The busy ports come from Core's pass report.
    /// </summary>
    [Fact]
    public void The_discovery_hint_names_the_program_and_the_port()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts([Busy(Port, Holder(77703, "cat"))], OwnProcessId);

        Assert.Equal(
            "cat has /dev/cu.usbmodem1101 open. If your DAQiFi device is on this port, close cat to find the device.",
            hint);
    }

    [Fact]
    public void The_discovery_hint_names_every_holder()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts(
            [Busy(Port, Holder(1, "cat"), Holder(2, "screen"))], OwnProcessId);

        Assert.Equal(
            "cat and screen have /dev/cu.usbmodem1101 open. If your DAQiFi device is on this port, close cat and screen to find the device.",
            hint);
    }

    [Fact]
    public void No_busy_port_gives_no_discovery_hint()
    {
        Assert.Null(SerialPortHolderCheck.DescribeBusyPorts([], OwnProcessId));
    }

    /// <summary>
    /// On Windows Core reports a busy port with no holders: the failed open does not name them. The
    /// tab used to scan for ever with no hint (#1145). The hint now names the port.
    /// </summary>
    [Fact]
    public void A_busy_port_with_unknown_holders_names_the_port()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts([Busy("COM5")], OwnProcessId);

        Assert.Equal(
            "Another program has COM5 open. If your DAQiFi device is on this port, close that program to find the device.",
            hint);
    }

    /// <summary>
    /// A second DAQiFi window is the most likely holder on Windows (#1145). When one is open, the
    /// hint says so in plain words.
    /// </summary>
    [Fact]
    public void A_busy_port_with_unknown_holders_names_another_daqifi_window_when_one_is_open()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts(
            [Busy("COM5")], OwnProcessId, anotherWindowIsOpen: true);

        Assert.Equal(
            "Another DAQiFi window or another program has COM5 open. If your DAQiFi device is on this port, close the other window or program to find the device.",
            hint);
    }

    /// <summary>
    /// On Windows the port of a device this app has connected is busy with no holders, so the
    /// process ID cannot leave it out. Its name does (#1145).
    /// </summary>
    [Fact]
    public void A_busy_port_that_this_app_has_connected_gives_no_discovery_hint()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts(
            [Busy("COM5")], OwnProcessId, ownPorts: ["com5"], anotherWindowIsOpen: true);

        Assert.Null(hint);
    }

    /// <summary>A port with named holders is the more specific hint, so it comes first.</summary>
    [Fact]
    public void A_port_with_named_holders_comes_before_a_port_with_unknown_holders()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts(
            [Busy("COM3"), Busy("COM5", Holder(9, "putty"))], OwnProcessId);

        Assert.StartsWith("putty has COM5 open.", hint);
    }

    /// <summary>
    /// On macOS and Linux Core names the holder. When it is another process of this app, the hint
    /// says "another DAQiFi window", not the name of the executable.
    /// </summary>
    [Fact]
    public void Another_process_of_this_app_is_named_as_a_daqifi_window()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts(
            [Busy(Port, Holder(5555, "Daqifi.Avalonia.Desktop"))],
            OwnProcessId,
            ownProcessName: "Daqifi.Avalonia.Desktop");

        Assert.Equal(
            "Another DAQiFi window has /dev/cu.usbmodem1101 open. If your DAQiFi device is on this port, close the other DAQiFi window to find the device.",
            hint);
    }

    [Fact]
    public void Another_daqifi_window_and_a_program_are_both_named()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts(
            [Busy(Port, Holder(1, "cat"), Holder(5555, "Daqifi.Avalonia.Desktop"))],
            OwnProcessId,
            ownProcessName: "Daqifi.Avalonia.Desktop");

        Assert.Equal(
            "cat and another DAQiFi window have /dev/cu.usbmodem1101 open. If your DAQiFi device is on this port, close cat and the other DAQiFi window to find the device.",
            hint);
    }

    [Fact]
    public void The_listed_row_hint_names_another_daqifi_window()
    {
        var hint = SerialPortHolderCheck.DescribeListedPortHolders(
            Port, [Busy(Port, Holder(5555, "Daqifi.Avalonia.Desktop"))], OwnProcessId, "Daqifi.Avalonia.Desktop");

        Assert.Equal(
            "Another DAQiFi window has /dev/cu.usbmodem1101 open. Close the other DAQiFi window, then connect.",
            hint);
    }

    /// <summary>
    /// Core does not leave this process out: the port of a device the app has connected is busy,
    /// held by the app itself. That is not a program the user must close.
    /// </summary>
    [Fact]
    public void A_port_that_only_this_process_holds_gives_no_discovery_hint()
    {
        Assert.Null(SerialPortHolderCheck.DescribeBusyPorts(
            [Busy(Port, Holder(OwnProcessId, "Daqifi.Avalonia.Desktop"))], OwnProcessId));
    }

    [Fact]
    public void The_discovery_hint_names_the_first_port_another_program_holds()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts(
            [
                Busy("/dev/cu.usbmodem0901", Holder(OwnProcessId, "Daqifi.Avalonia.Desktop")),
                Busy(Port, Holder(9, "screen")),
            ],
            OwnProcessId);

        Assert.StartsWith("screen has /dev/cu.usbmodem1101 open.", hint);
    }

    /// <summary>Core merges holders by process ID; two processes with one name are named once.</summary>
    [Fact]
    public void Two_processes_with_the_same_name_are_named_once()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts(
            [Busy(Port, Holder(12, "CoolTerm"), Holder(13, "CoolTerm"), Holder(14, ""))], OwnProcessId);

        Assert.StartsWith("CoolTerm has /dev/cu.usbmodem1101 open.", hint);
    }

    /// <summary>
    /// The hint on a row the USB tab already lists (#902): the device is found, so the text says to
    /// close the program before the connect, in the words of the connect refusal (#889).
    /// </summary>
    [Fact]
    public void The_listed_row_hint_names_the_program_and_the_port()
    {
        var hint = SerialPortHolderCheck.DescribeListedPortHolders(
            Port, [Busy(Port, Holder(77703, "cat"))], OwnProcessId);

        Assert.Equal("cat has /dev/cu.usbmodem1101 open. Close cat, then connect.", hint);
    }

    [Fact]
    public void The_listed_row_hint_names_every_holder()
    {
        var hint = SerialPortHolderCheck.DescribeListedPortHolders(
            Port, [Busy(Port, Holder(1, "cat"), Holder(2, "screen"))], OwnProcessId);

        Assert.Equal("cat and screen have /dev/cu.usbmodem1101 open. Close cat and screen, then connect.", hint);
    }

    [Fact]
    public void A_row_whose_port_is_not_busy_gives_no_hint()
    {
        Assert.Null(SerialPortHolderCheck.DescribeListedPortHolders(
            Port, [Busy("/dev/cu.usbmodem2201", Holder(1, "cat"))], OwnProcessId));
    }

    /// <summary>
    /// The row of a device that this app has connected: its port is busy, held by this process.
    /// The row must not tell the user to close the app.
    /// </summary>
    [Fact]
    public void A_row_whose_port_only_this_process_holds_gives_no_hint()
    {
        Assert.Null(SerialPortHolderCheck.DescribeListedPortHolders(
            Port, [Busy(Port, Holder(OwnProcessId, "Daqifi.Avalonia.Desktop"))], OwnProcessId));
    }

    /// <summary>Windows port names can differ in case between the row and the report.</summary>
    [Fact]
    public void The_row_port_matches_the_busy_port_in_any_case()
    {
        Assert.Equal(
            "cat has COM3 open. Close cat, then connect.",
            SerialPortHolderCheck.DescribeListedPortHolders("COM3", [Busy("com3", Holder(1, "cat"))], OwnProcessId));
    }
}
