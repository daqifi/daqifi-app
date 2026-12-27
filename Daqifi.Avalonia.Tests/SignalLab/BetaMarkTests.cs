using Daqifi.Avalonia.Tests.Services;
using Daqifi.SignalLab.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>
/// The signal lab says that it is a beta version, on each part that the user can open alone. That the mark covers
/// nothing and that a screen reader can say it is checked by the state signal-lab-look of the HeadlessBench.
/// </summary>
public class BetaMarkTests
{
    [Theory]
    [InlineData("LabPanel")]
    [InlineData("LabPhoneView")]
    [InlineData("RecordedLabPanel")]
    [InlineData("RecordedLabPhoneView")]
    [InlineData("MathChannelsView")]
    [InlineData("AlarmsView")]
    [InlineData("AlarmsPhoneView")]
    public void EachPartOfTheLab_HasTheMark(string view) =>
        Assert.Contains("<labviews:BetaMark", Read("Daqifi.Avalonia", "SignalLab", "Views", view + ".axaml"));

    [Theory]
    [InlineData("Daqifi.Desktop/View/Prototype/LiveGraphPane.axaml")]
    [InlineData("Daqifi.Desktop/View/Prototype/LoggedDataPanePrototype.axaml")]
    [InlineData("Views/MobileShellView.axaml")]
    [InlineData("Views/Mobile/LoggedSessionsMobileView.axaml")]
    public void EachButtonThatOpensTheLab_SaysBeta(string view)
    {
        var text = Read(["Daqifi.Avalonia", .. view.Split('/')]);
        Assert.Contains("AutomationProperties.Name=\"Signal lab (Beta)\"", text);
        Assert.DoesNotContain("\"Signal lab\"", text);
        Assert.DoesNotContain("\"Signal lab:", text);
    }

    /// <summary>The user reads the same in the app and in the guide, also after the text changes.</summary>
    [Fact]
    public void TheGuide_SaysWhatTheTooltipSays() =>
        Assert.Contains(BetaMark.Meaning, string.Join(' ', Read("docs", "signal-lab-guide.md").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

    private static string Read(params string[] path) => File.ReadAllText(Path.Combine([BindingFacts.RepoRoot(), .. path]));
}
