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
    [InlineData("{Binding NetworkSettings.ApplyCommand}")]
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

    /// <summary>
    /// The network boxes are disabled while an apply runs (review of PR #950): the device gets the
    /// values read at the tap, so an edit during the wait would not be sent. CanEditPassword is false then.
    /// </summary>
    [Theory]
    [InlineData("SelectedValue", "{Binding NetworkSettings.Mode}", "{Binding !NetworkSettings.IsApplying}")]
    [InlineData("SelectedValue", "{Binding NetworkSettings.SecurityType}", "{Binding !NetworkSettings.IsApplying}")]
    [InlineData("Text", "{Binding NetworkSettings.Ssid, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}", "{Binding !NetworkSettings.IsApplying}")]
    [InlineData("Text", "{Binding NetworkSettings.Password, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}", "{Binding NetworkSettings.CanEditPassword}")]
    public void The_network_boxes_are_disabled_while_an_apply_runs(string attribute, string binding, string enabled)
    {
        var box = Assert.Single(XDocument.Parse(BindingFacts.Source(View)).Root!.Descendants(),
            e => e.Attribute(attribute)?.Value == binding);
        Assert.Equal(enabled, box.Attribute("IsEnabled")?.Value);
    }

    /// <summary>
    /// The password box is masked (review of PR #950): a screen recording of the sheet must not
    /// show the WiFi passphrase.
    /// </summary>
    [Fact]
    public void The_password_box_is_masked()
    {
        var box = Assert.Single(XDocument.Parse(BindingFacts.Source(View)).Root!.Descendants(),
            e => e.Attribute("Text")?.Value == "{Binding NetworkSettings.Password, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}");
        Assert.Equal("•", box.Attribute("PasswordChar")?.Value);
    }

    /// <summary>
    /// #983: the text under a disabled LOG TO DEVICE comes from the view model, which names the
    /// desktop app on a phone with no USB (iOS). It shows only when Log to Device is not offered.
    /// </summary>
    [Fact]
    public void The_log_to_device_hint_comes_from_the_view_model()
    {
        var hint = Assert.Single(XDocument.Parse(BindingFacts.Source(View)).Root!.Descendants(),
            e => e.Attribute("Text")?.Value == "{Binding LogToDeviceUnavailableText}");
        Assert.Equal("{Binding !CanLogToDevice}", hint.Attribute("IsVisible")?.Value);
    }

    private static IEnumerable<XElement> ButtonsFor(string command) =>
        XDocument.Parse(BindingFacts.Source(View)).Root!.Descendants()
            .Where(e => e.Name.LocalName == "Button" && e.Attribute("Command")?.Value == command);
}
