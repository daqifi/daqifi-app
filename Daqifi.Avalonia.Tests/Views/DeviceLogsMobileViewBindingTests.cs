using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards what makes <c>DeviceLogsMobileView.axaml</c>'s 42 bindings the XAML compiler's business rather
/// than nobody's (issue #327). The compiler owns the member names; what it cannot see is the declarations
/// being dropped, or an escape hatch reopened beneath them.
/// </summary>
public class DeviceLogsMobileViewBindingTests
{
    private const string View = "Daqifi.Avalonia/Views/Mobile/DeviceLogsMobileView.axaml";

    /// <summary>
    /// Delete <c>x:CompileBindings</c> and all 42 bindings go back on reflection with every head still
    /// green: <c>x:DataType</c> alone changes nothing while <c>AvaloniaUseCompiledBindingsByDefault</c>
    /// is <c>false</c> (#326). Parsed, not searched: the comment in the view names both attributes.
    /// </summary>
    [Theory]
    [InlineData("DataType", "vm:DeviceLogsViewModel")]
    [InlineData("CompileBindings", "True")]
    public void The_view_declares_its_data_type(string attribute, string value) =>
        BindingFacts.AssertRootDeclares(View, attribute, value);

    [Fact]
    public void The_view_opens_no_escape_hatch() => BindingFacts.AssertNoEscapeHatch(View);

    /// <summary>
    /// #815 on the phone, where every SD listing used to go over WiFi on its own. IMPORT ALL is
    /// enabled only with files to import (not merely with a connected device), and a WiFi device
    /// whose card was not listed yet gets a prompt to tap Refresh. Parsed, so the element that
    /// carries each binding is checked, not only the file.
    /// </summary>
    [Theory]
    [InlineData("Button", "Command", "{Binding ImportAllFilesCommand}", "IsEnabled", "{Binding HasFiles}")]
    [InlineData("Border", "IsVisible", "{Binding HasWifiRefreshPrompt}", "IsVisible", "{Binding HasWifiRefreshPrompt}")]
    public void The_SD_controls_are_gated_on_the_members_that_select_them(
        string element, string keyAttribute, string keyValue, string attribute, string binding)
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var match = Assert.Single(root.Descendants(), e =>
            e.Name.LocalName == element && e.Attribute(keyAttribute)?.Value == keyValue);

        Assert.Equal(binding, match.Attribute(attribute)?.Value);
    }

    /// <summary>The error card shows what to do, not only the terse message (#815).</summary>
    [Fact]
    public void The_error_card_shows_the_guidance()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var card = Assert.Single(root.Descendants(), e =>
            e.Name.LocalName == "Border" && e.Attribute("IsVisible")?.Value == "{Binding HasSdCardError}");

        Assert.Contains(card.Descendants(), e => e.Attribute("Text")?.Value == "{Binding SdCardErrorGuidance}");
    }
}
