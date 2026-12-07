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
/// and the parser is fed captured <c>lsof -F pc</c> output.
/// </remarks>
public class SerialPortHolderCheckTests
{
    private const int OwnProcessId = 4242;
    private const string Port = "/dev/cu.usbmodem1101";

    [Fact]
    public void Another_process_on_the_port_is_named()
    {
        var holders = SerialPortHolderCheck.FindOtherHolders(
            Port, _ => [new SerialPortHolder(77703, "cat")], OwnProcessId);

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
            _ => [new SerialPortHolder(OwnProcessId, "Daqifi.Avalonia.Desktop"), new SerialPortHolder(9, "screen")],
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
                return [new SerialPortHolder(12, "CoolTerm"), new SerialPortHolder(12, "CoolTerm")];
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
            [new SerialPortHolder(77703, "cat"), new SerialPortHolder(812, "Arduino IDE Helper")],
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
    /// <summary>
    /// The USB tab's hint while its search finds nothing (#885): it names the program and the port,
    /// and says what to do.
    /// </summary>
    [Fact]
    public void The_discovery_hint_names_the_program_and_the_port()
    {
        var hint = SerialPortHolderCheck.DescribeBusyUsbModemPorts([Port], _ => ["cat"]);

        Assert.Equal(
            "cat has /dev/cu.usbmodem1101 open. If your DAQiFi device is on this port, close cat to find the device.",
            hint);
    }

    [Fact]
    public void The_discovery_hint_names_every_holder()
    {
        var hint = SerialPortHolderCheck.DescribeBusyUsbModemPorts([Port], _ => ["cat", "screen"]);

        Assert.Equal(
            "cat and screen have /dev/cu.usbmodem1101 open. If your DAQiFi device is on this port, close cat and screen to find the device.",
            hint);
    }

    [Fact]
    public void No_holder_gives_no_discovery_hint()
    {
        Assert.Null(SerialPortHolderCheck.DescribeBusyUsbModemPorts([Port], _ => []));
    }

    /// <summary>
    /// Only USB CDC ports can be a DAQiFi device, so only they are checked: one <c>lsof</c> per port,
    /// and no hint about a Bluetooth or debug port. A <c>tty.</c> twin is not checked again, because
    /// the check of its <c>cu.</c> node already covers it.
    /// </summary>
    [Fact]
    public void The_discovery_hint_checks_only_usb_modem_ports()
    {
        var asked = new List<string>();

        var hint = SerialPortHolderCheck.DescribeBusyUsbModemPorts(
            [
                "/dev/cu.Bluetooth-Incoming-Port",
                "/dev/cu.debug-console",
                "/dev/tty.usbmodem1101",
                Port,
                "/dev/ttyS0",
                "/dev/ttyACM0",
                "/dev/tty.usbmodem2201",
            ],
            port =>
            {
                asked.Add(port);
                return [];
            });

        Assert.Null(hint);
        Assert.Equal([Port, "/dev/ttyACM0", "/dev/tty.usbmodem2201"], asked);
    }

    [Fact]
    public void The_discovery_hint_names_the_first_held_port()
    {
        var hint = SerialPortHolderCheck.DescribeBusyUsbModemPorts(
            ["/dev/cu.usbmodem2201", Port],
            port => port == Port ? ["screen"] : []);

        Assert.StartsWith("screen has /dev/cu.usbmodem1101 open.", hint);
    }

    /// <summary>
    /// The hint on a row the USB tab already lists (#902): the device is found, so the text says to
    /// close the program before the connect, in the words of the connect refusal (#889).
    /// </summary>
    [Fact]
    public void The_listed_row_hint_names_the_program_and_the_port()
    {
        var hint = SerialPortHolderCheck.DescribeListedPortHolders(Port, _ => ["cat"]);

        Assert.Equal("cat has /dev/cu.usbmodem1101 open. Close cat, then connect.", hint);
    }

    [Fact]
    public void The_listed_row_hint_names_every_holder()
    {
        var hint = SerialPortHolderCheck.DescribeListedPortHolders(Port, _ => ["cat", "screen"]);

        Assert.Equal("cat and screen have /dev/cu.usbmodem1101 open. Close cat and screen, then connect.", hint);
    }

    [Fact]
    public void No_holder_gives_no_listed_row_hint()
    {
        string? asked = null;

        var hint = SerialPortHolderCheck.DescribeListedPortHolders(Port, port =>
        {
            asked = port;
            return [];
        });

        Assert.Null(hint);
        Assert.Equal(Port, asked);
    }
}
