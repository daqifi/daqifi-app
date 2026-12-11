using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #1002, the two lines that both Profiles views must show: the reason SAVE PROFILE is disabled,
/// and what activation and deactivation do to the device. The view model tests pin the behaviour;
/// these pin that the user can read it, on the desktop and on the phone.
/// </summary>
/// <remarks>
/// Parsed, not searched: each view's comments name the members, and a substring search would pass
/// on a comment after the element itself was removed.
/// </remarks>
public class ProfileEmptyChannelsViewTests
{
    private const string DesktopView = "Daqifi.Avalonia/Daqifi.Desktop/View/ProfilesPane.axaml";
    private const string MobileView = "Daqifi.Avalonia/Views/Mobile/ProfilesMobileView.axaml";

    /// <summary>The element that comes next after the button with this automation id.</summary>
    private static XElement ElementAfterButton(string view, string automationId)
    {
        var button = XDocument.Parse(BindingFacts.Source(view))
            .Descendants()
            .Single(e => e.Name.LocalName == "Button"
                         && e.Attributes().Any(a => a.Name.LocalName == "AutomationProperties.AutomationId" && a.Value == automationId));
        return button.ElementsAfterSelf().First();
    }

    [Theory]
    [InlineData(DesktopView)]
    [InlineData(MobileView)]
    public void The_reason_save_is_disabled_shows_under_the_save_button(string view)
    {
        var hint = ElementAfterButton(view, "SaveNewProfileButton");

        Assert.Equal("TextBlock", hint.Name.LocalName);
        Assert.Equal("{Binding NewProfileChannelsHint}", (string?)hint.Attribute("Text"));
        Assert.Equal(
            "{Binding NewProfileChannelsHint, Converter={x:Static StringConverters.IsNotNullOrEmpty}}",
            (string?)hint.Attribute("IsVisible"));
    }

    [Theory]
    [InlineData(DesktopView)]
    [InlineData(MobileView)]
    public void The_activate_button_says_deactivation_does_not_restore_the_earlier_channels(string view)
    {
        var note = ElementAfterButton(view, "ActivateProfileButton");

        Assert.Equal("TextBlock", note.Name.LocalName);
        Assert.Contains("Deactivate switches all channels of those devices off.", (string?)note.Attribute("Text"), StringComparison.Ordinal);
        Assert.Contains("It does not restore the channels that were on before.", (string?)note.Attribute("Text"), StringComparison.Ordinal);
    }
}
