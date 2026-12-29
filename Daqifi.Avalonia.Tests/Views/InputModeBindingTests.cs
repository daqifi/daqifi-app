using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

public class InputModeBindingTests
{
    [Theory]
    [InlineData("Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml")]
    [InlineData("Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml")]
    public void A_locked_input_blocks_direction_and_pwm_only(string path)
    {
        var document = XDocument.Parse(BindingFacts.Source(path));
        XElement Control(string id) => document.Descendants()
            .Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == id);

        foreach (var (id, mode) in new[]
        {
            ("DirectionInputRadio", "!SelectedPinIsOutput"),
            ("DirectionOutputRadio", "SelectedPinIsOutput"),
            ("PwmModeToggle", "SelectedPinUsesPwm")
        })
        {
            var control = Control(id);
            Assert.Equal("{Binding !IsInputModeLocked}", (string?)control.Attribute("IsEnabled"));
            Assert.Equal($"{{Binding {mode}}}", (string?)control.Attribute("IsChecked"));
        }

        Assert.Contains(document.Descendants(), e =>
            (string?)e.Attribute("IsVisible") == "{Binding IsInputModeLocked}"
            && (string?)e.Attribute("Text") == "{Binding InputModeHint}");
        foreach (var id in new[] { "OutputStateHighRadio", "PwmDutyCycleSlider" })
        {
            Assert.DoesNotContain(Control(id).AncestorsAndSelf(), e =>
                (string?)e.Attribute("IsEnabled") == "{Binding !IsInputModeLocked}");
        }
    }

    /// <summary>
    /// The board ignores the level of a pin while PWM runs on it, and Core refuses the command. The phone
    /// showed LOW and HIGH then too, and they did nothing.
    /// </summary>
    [Theory]
    [InlineData("Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml")]
    [InlineData("Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml")]
    public void The_output_level_is_hidden_while_pwm_runs(string path)
    {
        var level = XDocument.Parse(BindingFacts.Source(path)).Descendants()
            .Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "OutputStateHighRadio");

        var conditions = level.Ancestors().Elements().Where(e => e.Name.LocalName == "StackPanel.IsVisible")
            .Descendants().Attributes("Path").Select(path => path.Value);
        Assert.Equal(
            ["SelectedChannel.IsDigital", "SelectedChannel.IsOutput", "!SelectedChannel.IsPwmEnabled"], conditions);
    }
}
