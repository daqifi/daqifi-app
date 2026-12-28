using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>Texts beside a control that told the user something the app does not do.</summary>
public sealed class ControlTextTruthTests
{
    private static string? Attribute(string view, string key, string value, string wanted) =>
        XDocument.Parse(BindingFacts.Source(view)).Root!.Descendants()
            .Single(element => element.Attribute(key)?.Value == value)
            .Attribute(wanted)?.Value;

    /// <summary>
    /// The tip told a user with a decimal comma to choose it, but the numbers in the file keep a decimal
    /// point (<c>ExportGoldenOutputTests</c>), which a spreadsheet can then read as another number.
    /// </summary>
    [Fact]
    public void The_semicolon_tip_says_that_numbers_keep_a_decimal_point()
    {
        var tip = Attribute("Daqifi.Avalonia/Daqifi.Desktop/MainWindow.axaml",
            "IsChecked", "{Binding AppSettings.IsSemicolonDelimiter, Mode=TwoWay}", "ToolTip.Tip");

        Assert.Contains("Numbers keep a decimal point", tip, StringComparison.Ordinal);
    }

    /// <summary>The same button pauses a preview, which records nothing.</summary>
    [Fact]
    public void The_pause_tip_does_not_say_that_a_preview_records()
    {
        var tip = Attribute("Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/LiveGraphPane.axaml",
            "AutomationProperties.Name", "Pause live graph", "ToolTip.Tip");

        Assert.DoesNotContain("samples keep recording", tip, StringComparison.Ordinal);
        Assert.Contains("any recording continue", tip, StringComparison.Ordinal);
    }

    /// <summary>The expression gets the calibrated value in volts, not the raw count of the converter.</summary>
    [Theory]
    [InlineData("Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml")]
    [InlineData("Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml")]
    public void The_scaling_hint_says_that_x_is_in_volts(string view)
    {
        BindingFacts.AssertBinds(view, "(x = volts)");
        Assert.DoesNotContain("x = raw value", BindingFacts.Source(view), StringComparison.Ordinal);
    }
}
