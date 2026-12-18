using System.Xml.Linq;
using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Pins the phone REC dot's pulse (#1017): the same 0.9 s fade as before, set from the view's render
/// timer, and no infinite animation in the phone shell.
/// </summary>
/// <remarks>
/// An infinite animation asks Avalonia for a new frame on every display refresh. While a recording
/// ran, the REC dot's opacity animation drew the whole phone screen at about 75 fps, against about
/// 10 fps for the same stream without a recording, and cost about 0.3 of one core.
/// </remarks>
public class MobileShellRecPulseTests
{
    private const string ViewPath = "Daqifi.Avalonia/Views/MobileShellView.axaml";

    [Theory]
    [InlineData(0, 1.0)]       // a recording starts with the dot at full opacity
    [InlineData(450, 0.6)]     // half way down
    [InlineData(900, 0.2)]     // dim after 0.9 s, as the animation was
    [InlineData(1350, 0.6)]    // half way back up
    [InlineData(1800, 1.0)]    // full again after 1.8 s
    [InlineData(2700, 0.2)]    // and the next fade is the same
    [InlineData(3600_000, 1.0)] // an hour in, still a whole number of pulses
    public void The_dot_fades_from_full_to_dim_and_back(long elapsedMs, double expectedOpacity) =>
        Assert.Equal(expectedOpacity, MobileShellView.RecPulseOpacity(elapsedMs), 6);

    [Fact]
    public void The_dot_stays_between_dim_and_full()
    {
        for (var ms = 0L; ms <= 3600; ms += 7)
        {
            Assert.InRange(MobileShellView.RecPulseOpacity(ms), 0.2, 1.0);
        }
    }

    /// <summary>The pulse comes from the render timer now, so the phone shell must not run an infinite animation.</summary>
    [Fact]
    public void The_phone_shell_has_no_infinite_animation()
    {
        var infinite = XDocument.Parse(BindingFacts.Source(ViewPath))
            .Descendants()
            .Where(element => element.Name.LocalName == "Animation")
            .Where(element => string.Equals((string?)element.Attribute("IterationCount"), "Infinite", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Empty(infinite);
    }

    [Fact]
    public void The_view_names_the_dot_it_pulses() =>
        BindingFacts.AssertBinds(ViewPath, "<Ellipse x:Name=\"RecDot\"");
}
