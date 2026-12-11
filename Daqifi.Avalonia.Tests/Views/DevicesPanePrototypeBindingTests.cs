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
            e => e.Attribute("Text")?.Value == "{Binding Shell.NetworkPassword, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}");
        Assert.Equal("•", box.Attribute("PasswordChar")?.Value);
    }
}
