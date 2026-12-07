using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The phone's Device sheet (#628) binds through the XAML compiler, and each control that changes the
/// device is wired to the command that carries its gate (USB only, no run, a valid setting).
/// </summary>
public class DeviceMobileViewBindingTests
{
    private const string View = "Daqifi.Avalonia/Views/Mobile/DeviceMobileView.axaml";

    [Theory]
    [InlineData("DataType", "mobile:MobileDeviceSheetViewModel")]
    [InlineData("CompileBindings", "True")]
    public void The_view_declares_its_data_type(string attribute, string value) =>
        BindingFacts.AssertRootDeclares(View, attribute, value);

    [Fact]
    public void The_view_opens_no_escape_hatch() => BindingFacts.AssertNoEscapeHatch(View);

    [Theory]
    [InlineData("{Binding SelectStreamToAppCommand}")]
    [InlineData("{Binding SelectLogToDeviceCommand}")]
    [InlineData("{Binding ApplyNetworkSettingsCommand}")]
    [InlineData("{Binding RebootCommand}")]
    [InlineData("{Binding ConfirmRebootCommand}")]
    [InlineData("{Binding CancelRebootCommand}")]
    [InlineData("{Binding CloseCommand}")]
    public void Each_device_command_has_one_button(string command) =>
        Assert.Single(ButtonsFor(command));

    /// <summary>
    /// The selected logging mode is a class, not a radio button's own state: a refused change must
    /// leave the selection where the device is. Both directions are bound, so neither button can
    /// keep a highlight the device does not have.
    /// </summary>
    [Theory]
    [InlineData("{Binding SelectStreamToAppCommand}", "{Binding !IsLogToDeviceMode}")]
    [InlineData("{Binding SelectLogToDeviceCommand}", "{Binding IsLogToDeviceMode}")]
    public void The_mode_buttons_show_the_device_mode(string command, string selected)
    {
        var button = Assert.Single(ButtonsFor(command));
        Assert.Equal(selected, button.Attribute("Classes.selected")?.Value);
    }

    private static IEnumerable<XElement> ButtonsFor(string command) =>
        XDocument.Parse(BindingFacts.Source(View)).Root!.Descendants()
            .Where(e => e.Name.LocalName == "Button" && e.Attribute("Command")?.Value == command);
}
