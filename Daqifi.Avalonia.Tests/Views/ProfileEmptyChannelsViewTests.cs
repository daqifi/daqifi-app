using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #1002: both Profiles views must say what activation and deactivation do to the device. The view
/// model tests pin the behaviour; this pins that the user can read it, on the desktop and on the
/// phone. (The reason SAVE PROFILE is disabled is one line for every rule, pinned by
/// <c>ProfileSaveReasonTests</c>.)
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
    public void The_activate_button_says_deactivation_does_not_restore_the_earlier_channels(string view)
    {
        var note = ElementAfterButton(view, "ActivateProfileButton");

        Assert.Equal("TextBlock", note.Name.LocalName);
        Assert.Contains("Deactivate switches all channels of those devices off.", (string?)note.Attribute("Text"), StringComparison.Ordinal);
        Assert.Contains("It does not restore the channels that were on before.", (string?)note.Attribute("Text"), StringComparison.Ordinal);
    }
}
