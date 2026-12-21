using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards issue #1266: the message boxes look like the other dialogs. A button with no <c>Theme</c> is
/// the stock Fluent one: grey, square, its label at the left edge, and a custom label such as "Stop and
/// Quit" keeps its own case. The affirmative button is the blue one, and every other button is not.
/// </summary>
public class DialogButtonThemeTests
{
    private const string Folder = "Daqifi.Avalonia/Daqifi.Desktop/View/";

    [Theory]
    [InlineData("Dialogs/MessageDialog.axaml", "Yes,OK", "No,Cancel")]
    [InlineData("SuccessDialog.axaml", "OK", "")]
    [InlineData("ErrorDialog.axaml", "OK", "")]
    [InlineData("DuplicateDeviceDialog.axaml", "OK", "Cancel")]
    public void The_affirmative_button_is_primary_and_the_others_are_secondary(string view, string primary, string secondary)
    {
        var buttons = XDocument.Parse(BindingFacts.Source(Folder + view)).Descendants()
            .Where(e => e.Name.LocalName == "Button")
            .ToList();

        Assert.Equal(primary, Labels("{StaticResource DarkPrimaryButton}"));
        Assert.Equal(secondary, Labels("{StaticResource DarkSecondaryButton}"));
        Assert.All(buttons, b => Assert.NotNull(b.Attribute("Theme")));

        string Labels(string theme) => string.Join(",", buttons
            .Where(b => b.Attribute("Theme")?.Value == theme)
            .Select(b => b.Attribute("Content")?.Value));
    }
}
