using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards what makes <c>DevicesPanePrototype.axaml</c>'s 83 bindings the XAML compiler's business rather
/// than nobody's (issue #327). The compiler owns the member names — including the tile template's, typed by
/// its <c>DataType</c>. What it cannot see is the root declarations being dropped, or an escape hatch
/// reopened beneath them.
/// </summary>
public class DevicesPanePrototypeBindingTests
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/DevicesPanePrototype.axaml";

    /// <summary>
    /// Delete <c>x:CompileBindings</c> and all 83 bindings go back on reflection with every head still
    /// green: <c>x:DataType</c> alone changes nothing while <c>AvaloniaUseCompiledBindingsByDefault</c>
    /// is <c>false</c>. Parsed, not searched: the comment in the view names both attributes.
    /// </summary>
    [Theory]
    [InlineData("DataType", "vm:DevicesPaneViewModel")]
    [InlineData("CompileBindings", "True")]
    public void The_view_declares_its_data_type(string attribute, string value) =>
        BindingFacts.AssertRootDeclares(View, attribute, value);

    [Fact]
    public void The_view_opens_no_escape_hatch() => BindingFacts.AssertNoEscapeHatch(View);

    /// <summary>
    /// Issue #985: the drawer's PASSWORD box showed the WiFi password in clear text, so a screen
    /// recording showed it. It is masked, as the phone's Device sheet is.
    /// </summary>
    [Fact]
    public void The_wifi_password_box_is_masked()
    {
        var box = Assert.Single(XDocument.Parse(BindingFacts.Source(View)).Root!.Descendants(),
            e => e.Attribute("Text")?.Value == "{Binding Shell.NetworkSettings.Password, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}");
        Assert.Equal("•", box.Attribute("PasswordChar")?.Value);
    }

    /// <summary>LOG TO DEVICE is off for a WiFi device. A tool tip doesn't show on a button that is off without this.</summary>
    [Fact]
    public void The_button_that_logs_to_the_device_says_why_it_is_off()
    {
        var button = Assert.Single(Elements(), e => e.Attribute("AutomationProperties.AutomationId")?.Value == "LoggingModeLogToDevice");
        Assert.Contains("requires USB", button.Attribute("ToolTip.Tip")?.Value, StringComparison.Ordinal);
        Assert.Equal("True", button.Attribute("ToolTip.ShowOnDisabled")?.Value);
    }

    private static IEnumerable<XElement> Elements() =>
        XDocument.Parse(BindingFacts.Source(View)).Root!.Descendants();

    /// <summary>
    /// Issue #1150: the tile showed the raw port path (<c>/dev/cu.usbmodem1101</c>, <c>COM7</c>)
    /// under the device name. The drawer shows it, with a label that says what it is.
    /// </summary>
    [Fact]
    public void The_port_shows_only_in_the_drawer_with_a_label()
    {
        var identifier = Assert.Single(Elements(), e => e.Attribute("Text")?.Value?.Contains("Identifier}") == true);
        Assert.Equal("{Binding SelectedTile.Identifier}", identifier.Attribute("Text")!.Value);
        Assert.Single(Elements(), e => e.Attribute("Text")?.Value == "{Binding SelectedTile.IdentifierLabel}");
        Assert.DoesNotContain(Elements(), e => e.Attribute("Text")?.Value == "IDENTIFIER");
    }

    /// <summary>Issue #1150: a device with no stored name showed an empty NAME box.</summary>
    [Fact]
    public void The_name_box_shows_the_current_name_as_its_placeholder()
    {
        var box = Assert.Single(Elements(),
            e => e.Attribute("Text")?.Value == "{Binding Shell.PendingFriendlyName, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}");
        Assert.Equal("{Binding SelectedTile.Name}", box.Attribute("PlaceholderText")?.Value);
    }

    /// <summary>
    /// Issue #1150: PROGRESS and an empty bar showed beside "Firmware is up to date". Both show only
    /// while an update runs.
    /// </summary>
    [Fact]
    public void The_firmware_progress_shows_only_during_an_update()
    {
        var label = Assert.Single(Elements(), e => e.Attribute("Text")?.Value == "PROGRESS");
        var bar = Assert.Single(Elements(), e => e.Attribute("Value")?.Value == "{Binding Shell.Firmware.UploadFirmwareProgress}");
        Assert.Equal("{Binding Shell.Firmware.IsFirmwareUploading}", label.Attribute("IsVisible")?.Value);
        Assert.Equal("{Binding Shell.Firmware.IsFirmwareUploading}", bar.Attribute("IsVisible")?.Value);
    }

    /// <summary>
    /// Issue #1180: with Developer tools on, an empty bar showed beside FLASH WIFI while no flash
    /// ran. It shows only while an update runs, as the UPDATE bar does.
    /// </summary>
    [Fact]
    public void The_wifi_flash_progress_shows_only_during_an_update()
    {
        var bar = Assert.Single(Elements(), e => e.Attribute("Value")?.Value == "{Binding Shell.Firmware.UploadWiFiProgress}");
        Assert.Equal("{Binding Shell.Firmware.IsFirmwareUploading}", bar.Attribute("IsVisible")?.Value);
    }

    /// <summary>Issue #1180: after a failed update, no line in the drawer said so.</summary>
    [Fact]
    public void A_failed_update_shows_a_line_in_the_drawer()
    {
        var line = Assert.Single(Elements(),
            e => e.Attribute("AutomationProperties.AutomationId")?.Value == "FirmwareUpdateFailed");
        Assert.Equal("{Binding Shell.Firmware.SelectedDeviceFirmwareUpdateFailed}", line.Attribute("IsVisible")?.Value);
        Assert.Equal("TextBlock", line.Name.LocalName);
        Assert.False(string.IsNullOrWhiteSpace(line.Attribute("Text")?.Value));
    }
}
