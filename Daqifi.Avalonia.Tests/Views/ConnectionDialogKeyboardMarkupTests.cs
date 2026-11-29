using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Pins the connection dialog's keyboard wiring and the accessible names of its two manual fields in
/// the markup. (Enter on a list row is attached in the code-behind, as a tunnelling handler, so it
/// is not visible here.)
///
/// <para>
/// The XAML compiler checks that each named handler exists in the code-behind, but not that it is
/// still attached: delete a <c>KeyDown="…"</c> attribute and the build stays green while Enter or
/// Escape simply stops doing anything. A missing <c>AutomationProperties.Name</c> is just as silent —
/// the field has no label of its own, so VoiceOver reads "text field" and nothing else.
/// </para>
/// </summary>
public class ConnectionDialogKeyboardMarkupTests
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/View/ConnectionDialog.axaml";

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XElement Root => XDocument.Parse(BindingFacts.Source(View)).Root!;

    [Theory]
    [InlineData("ManualIpInput", "IP address", "ManualIpInput_KeyDown")]
    [InlineData("ManualPortInput", "COM port", "ManualPortInput_KeyDown")]
    public void Each_manual_field_is_named_and_connects_on_enter(string automationId, string name, string handler)
    {
        var field = Assert.Single(
            Root.Descendants(Avalonia + "TextBox"),
            e => (string?)e.Attribute("AutomationProperties.AutomationId") == automationId);

        Assert.Equal(name, (string?)field.Attribute("AutomationProperties.Name"));
        Assert.Equal(handler, (string?)field.Attribute("KeyDown"));
    }

    [Theory]
    [InlineData("DeviceList")]
    [InlineData("SerialList")]
    public void Each_discovered_device_list_connects_on_double_click(string listName)
    {
        var list = Assert.Single(
            Root.Descendants(Avalonia + "ListBox"),
            e => (string?)e.Attribute(Xaml + "Name") == listName);

        Assert.Equal("DeviceList_DoubleTapped", (string?)list.Attribute("DoubleTapped"));
    }

    [Fact]
    public void The_window_handles_escape() =>
        Assert.Equal("Window_KeyDown", (string?)Root.Attribute("KeyDown"));
}
