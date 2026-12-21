using System.IO.Ports;
using System.Reflection;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins the USB tab's manual-port pre-check: a port name the system does not enumerate is refused
/// with an inline message before any connect is attempted, and a name it does enumerate passes the
/// check whatever its casing.
///
/// <para>
/// The answer is "does the operating system's serial-port enumeration list this name", compared
/// case-insensitively. The view model asks Core for that list rather than enumerating serial ports
/// itself, so these tests compare against <see cref="SerialPort.GetPortNames"/> directly — the
/// enumeration the check is required to agree with, whichever layer performs it.
/// </para>
///
/// <para>
/// The positive leg can only exercise the ports this machine actually has; on a host that enumerates
/// none, only the negative leg runs (xUnit 2 has no dynamic skip to report that).
/// </para>
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public class ConnectionDialogManualPortCheckTests
{
    private const string AbsentPort = "DAQIFI-TEST-NO-SUCH-PORT";

    [Fact]
    public async Task A_port_the_system_does_not_enumerate_is_refused_before_any_connect()
    {
        Assert.DoesNotContain(AbsentPort, SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);

        var viewModel = CreateViewModel();
        try
        {
            var closeRequested = false;
            viewModel.CloseRequested += (_, _) => closeRequested = true;
            viewModel.ManualPortName = $"  {AbsentPort}  ";

            await viewModel.ConnectManualSerialCommand.ExecuteAsync(null);

            Assert.False(closeRequested, "A refused port must leave the dialog open.");
            Assert.Null(viewModel.ManualSerialDevice);
            Assert.Equal(
                ConnectionDialogViewModel.PortNotAvailableMessageFor(AbsentPort, OperatingSystem.IsWindows()),
                viewModel.ManualPortError);
            Assert.StartsWith($"Port '{AbsentPort}' is not available. ", viewModel.ManualPortError);
        }
        finally
        {
            viewModel.Close();
        }
    }

    [Fact]
    public void The_check_agrees_with_the_system_enumeration_case_insensitively()
    {
        Assert.False(IsPortAvailable(AbsentPort));

        foreach (var port in SerialPort.GetPortNames())
        {
            Assert.True(IsPortAvailable(port), $"'{port}' is enumerated and must pass.");
            Assert.True(IsPortAvailable(port.ToUpperInvariant()), $"'{port}' upper-cased must pass.");
            Assert.True(IsPortAvailable(port.ToLowerInvariant()), $"'{port}' lower-cased must pass.");
        }
    }

    /// <summary>
    /// #986: COM3 and Device Manager are Windows words. A Mac or Linux user must see the port name
    /// their OS uses, and no Windows program.
    /// </summary>
    [Theory]
    [InlineData(true, false, "COM3")]
    [InlineData(false, true, "/dev/cu.usbmodem1101")]
    [InlineData(false, false, "/dev/ttyACM0")]
    public void The_manual_port_hint_names_a_port_as_the_platform_does(bool isWindows, bool isMacOS, string example)
    {
        var hint = ConnectionDialogViewModel.ManualPortHintFor(isWindows, isMacOS);

        Assert.Equal($"Enter the port name of the DAQiFi device (e.g. {example}).", hint);
        Assert.DoesNotContain("COM port", hint, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>#1317: <c>dmesg</c> and most guides name a Linux port without <c>/dev/</c>.</summary>
    [Theory]
    [InlineData("ttyACM0", false, "/dev/ttyACM0")]
    [InlineData("/dev/ttyACM0", false, "/dev/ttyACM0")]
    [InlineData("ttyACM9", false, null)]
    [InlineData("dev/ttyACM0", false, null)]
    [InlineData("COM3", true, "COM3")]
    [InlineData("ttyACM0", true, null)]
    public void A_port_name_without_dev_finds_the_port(string typed, bool isWindows, string? expected)
    {
        string[] ports = ["/dev/ttyACM0", "COM3"];

        Assert.Equal(expected, ConnectionDialogViewModel.FindPortName(typed, ports.Contains, isWindows));
    }

    /// <summary>#1317: an empty box gave no message at all.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Connect_with_an_empty_box_says_what_to_enter(string? text)
    {
        var viewModel = CreateViewModel();
        try
        {
            viewModel.ManualPortName = text;
            viewModel.ManualIpAddress = text;

            await viewModel.ConnectManualSerialCommand.ExecuteAsync(null);
            await viewModel.ConnectManualWifiCommand.ExecuteAsync(null);

            Assert.Equal(
                ConnectionDialogViewModel.EmptyPortMessageFor(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS()),
                viewModel.ManualPortError);
            Assert.Equal("Enter the IP address of the device.", viewModel.ManualWifiError);

            viewModel.ManualPortName = "x";
            viewModel.ManualIpAddress = "x";
            Assert.Null(viewModel.ManualPortError);
            Assert.Null(viewModel.ManualWifiError);
        }
        finally
        {
            viewModel.Close();
        }
    }

    [Theory]
    [InlineData(true, false, "Enter the port name, for example COM3.")]
    [InlineData(false, true, "Enter the port name, for example /dev/cu.usbmodem1101.")]
    [InlineData(false, false, "Enter the port name, for example /dev/ttyACM0.")]
    public void The_empty_box_message_names_a_port_as_the_platform_does(bool isWindows, bool isMacOS, string expected) =>
        Assert.Equal(expected, ConnectionDialogViewModel.EmptyPortMessageFor(isWindows, isMacOS));

    [Fact]
    public void The_port_not_available_message_names_Device_Manager_only_on_Windows()
    {
        Assert.Equal(
            "Port 'COM9' is not available. Plug in the device or check Device Manager for the correct port name.",
            ConnectionDialogViewModel.PortNotAvailableMessageFor("COM9", isWindows: true));

        var unix = ConnectionDialogViewModel.PortNotAvailableMessageFor("/dev/cu.usbmodem9", isWindows: false);
        Assert.Equal(
            "Port '/dev/cu.usbmodem9' is not available. Plug in the device, then use the USB tab to find it.",
            unix);
        Assert.DoesNotContain("Device Manager", unix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPortAvailable(string portName)
    {
        var method = typeof(ConnectionDialogViewModel).GetMethod(
            "IsPortAvailable", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return (bool)method.Invoke(null, [portName])!;
    }

    /// <summary>
    /// A view model with no bootloader watcher and its UI marshal replaced by a direct call — outside
    /// a running Avalonia app <c>Dispatcher.UIThread</c> is never pumped.
    /// </summary>
    private static ConnectionDialogViewModel CreateViewModel()
    {
        var viewModel = new ConnectionDialogViewModel(null!, null);
        var field = typeof(ConnectionDialogViewModel).GetField(
            "_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, (Action<Action>)(action => action()));
        return viewModel;
    }
}
