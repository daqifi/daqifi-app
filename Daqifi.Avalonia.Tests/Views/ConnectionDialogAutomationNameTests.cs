using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Device.WiFiDevice;
using Xunit;
using DeviceType = Daqifi.Core.Device.DeviceType;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards issue #1253: in the connect dialog, Narrator read a found USB device as
/// "Daqifi.Desktop.Device.SerialDevice.SerialStreamingDevice" and three tabs by a text from inside
/// the tab ("Scanning for WiFi devices.", "IP ADDRESS", "PORT").
///
/// <para>
/// The cause is Avalonia 12.1.6's <c>ContentControlAutomationPeer.GetNameCore</c>. With no
/// <c>AutomationProperties.Name</c>, a <c>ListBoxItem</c> whose template has no
/// <c>PART_ContentPresenter</c> (the dialog's <c>TileListBoxItem</c>) falls back to
/// <c>Content.ToString()</c>, the item's type name. A <c>TabItem</c> reads the first
/// <c>TextBlock</c> in its page, not its <c>Header</c>.
/// </para>
///
/// <para>
/// This test has two halves. The markup half pins that each tab names itself by its header and that
/// each list names its rows from a bound property. The dialog compiles its bindings, so a wrong
/// property name is a build error. The property half pins what that property says. The capture
/// harness (<c>tools/parity-audit/AvaloniaCapture</c>) reads the runtime names of the dialog's
/// controls through their automation peers and fails on a type name or a tab name that is not its
/// header.
/// </para>
/// </summary>
public class ConnectionDialogAutomationNameTests
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/View/ConnectionDialog.axaml";

    /// <summary>The bench Nq1's stored decimal serial; its display form is 7E2815916200E898.</summary>
    private const string BenchSerial = "9090539562006014104";

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XElement Root => XDocument.Parse(BindingFacts.Source(View)).Root!;

    [Fact]
    public void Each_tab_is_named_by_its_header()
    {
        var tabs = Root.Descendants(Avalonia + "TabItem").ToList();

        Assert.Equal(["WiFi", "Manual WiFi", "USB", "Manual USB", "Firmware"], tabs.Select(t => (string?)t.Attribute("Header")));
        Assert.All(tabs, tab => Assert.Equal((string?)tab.Attribute("Header"), (string?)tab.Attribute("AutomationProperties.Name")));
    }

    [Fact]
    public void Each_device_list_is_named_and_names_its_rows_from_the_item()
    {
        var lists = Root.Descendants(Avalonia + "ListBox").ToList();

        Assert.Equal(3, lists.Count);
        Assert.All(lists, list =>
        {
            var listName = (string?)list.Attribute("AutomationProperties.Name");
            Assert.False(string.IsNullOrWhiteSpace(listName), $"ListBox {(string?)list.Attribute(Xaml + "Name")} has no name.");

            // The row style must be for the same item type as the row template, so that the name
            // binds to the item the row shows.
            var itemType = (string?)list.Descendants(Avalonia + "DataTemplate").Single().Attribute(Xaml + "DataType");
            var rowStyle = Assert.Single(
                list.Elements(Avalonia + "ListBox.Styles").Elements(Avalonia + "Style"),
                s => (string?)s.Attribute("Selector") == "ListBoxItem");
            Assert.Equal(itemType, (string?)rowStyle.Attribute(Xaml + "DataType"));

            var setter = Assert.Single(
                rowStyle.Elements(Avalonia + "Setter"),
                s => (string?)s.Attribute("Property") == "AutomationProperties.Name");
            Assert.StartsWith("{Binding ", (string?)setter.Attribute("Value"));
        });
    }

    [Fact]
    public void A_found_usb_device_is_named_by_its_label_connection_port_and_firmware()
    {
        var device = new SerialStreamingDevice("COM5", "Nq1", BenchSerial, "3.9.1") { DeviceType = DeviceType.Nyquist1 };

        AssertIsASpokenName(device.DiscoveryAutomationName, device);
        Assert.Equal("Nyquist 1 E898, USB, COM5, firmware 3.9.1", device.DiscoveryAutomationName);
    }

    [Fact]
    public void A_found_wifi_device_is_named_by_its_label_connection_address_and_firmware()
    {
        var device = new DaqifiStreamingDevice(IPAddress.Parse("192.168.1.50"), 9760, "Nq1")
        {
            DeviceSerialNo = BenchSerial,
            DeviceVersion = "3.9.1",
            DeviceType = DeviceType.Nyquist1,
        };

        AssertIsASpokenName(device.DiscoveryAutomationName, device);
        Assert.Equal("Nyquist 1 E898, WiFi, 192.168.1.50, firmware 3.9.1", device.DiscoveryAutomationName);
    }

    /// <summary>
    /// Before the device answers, only its port is known. The name says it once, and it says no
    /// empty firmware part.
    /// </summary>
    [Fact]
    public void A_device_that_reported_nothing_is_named_by_its_port_once()
    {
        var device = new SerialStreamingDevice("COM9");

        AssertIsASpokenName(device.DiscoveryAutomationName, device);
        Assert.Equal("COM9, USB", device.DiscoveryAutomationName);
    }

    /// <summary>The row's name changes when the device reports its firmware or its serial.</summary>
    [Theory]
    [InlineData(nameof(IStreamingDevice.DeviceVersion))]
    [InlineData(nameof(IStreamingDevice.DeviceSerialNo))]
    public void A_reported_part_raises_the_row_name(string part)
    {
        var device = new SerialStreamingDevice("COM9");
        var raised = new List<string?>();
        device.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        if (part == nameof(IStreamingDevice.DeviceVersion)) { device.DeviceVersion = "3.9.1"; }
        else { device.DeviceSerialNo = BenchSerial; }

        Assert.Contains(nameof(AbstractStreamingDevice.DiscoveryAutomationName), raised);
    }

    [Fact]
    public void A_device_that_reports_nothing_new_does_not_raise_the_row_name()
    {
        var device = new SerialStreamingDevice("COM9");
        var raised = new List<string?>();
        device.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        device.MacAddress = "00:11:22:33:44:55";

        Assert.Contains(nameof(AbstractStreamingDevice.MacAddress), raised);
        Assert.DoesNotContain(nameof(AbstractStreamingDevice.DiscoveryAutomationName), raised);
    }

    private static void AssertIsASpokenName(string name, object item)
    {
        Assert.False(string.IsNullOrWhiteSpace(name));
        Assert.NotEqual(item.GetType().FullName, name);
        Assert.DoesNotMatch(new Regex(@"^[A-Za-z_]\w*(\.[A-Za-z_]\w*)+$"), name);
    }
}
