using System.Globalization;
using System.Xml.Linq;
using Daqifi.Desktop.Converters;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The saved-profile row on the phone (#820) and on the desktop (#827): its date has no seconds and its
/// device count is grammatical.
/// </summary>
public class ProfileRowTextTests
{
    private const string MobileView = "Daqifi.Avalonia/Views/Mobile/ProfilesMobileView.axaml";
    private const string DesktopView = "Daqifi.Avalonia/Daqifi.Desktop/View/ProfilesPane.axaml";

    [Theory]
    [InlineData(0, "0 DEVICES")]
    [InlineData(1, "1 DEVICE")]
    [InlineData(2, "2 DEVICES")]
    [InlineData(12, "12 DEVICES")]
    public void The_device_count_is_singular_only_for_one(int count, string expected) =>
        Assert.Equal(expected, ProfileRowConverters.DeviceCountText(count));

    /// <summary>
    /// The QA report saw <c>11/1/2026 10:00:00 AM</c>, the raw <c>DateTime</c> text. The row now shows
    /// the short date and time that a Logged Data row shows.
    /// </summary>
    [Fact]
    public void The_date_has_no_seconds()
    {
        using var _ = new CultureScope("en-US");

        // Newer ICU puts a narrow no-break space (U+202F) before AM; the test is about the seconds.
        var text = ProfileRowConverters.CreatedOnText(new DateTime(2026, 11, 1, 10, 0, 37)).Replace(' ', ' ');

        Assert.Equal("11/1/2026 10:00 AM", text);
    }

    /// <summary>
    /// #1290: every row has an activate button, so its spoken name says which profile, and what a tap
    /// does. HeadlessBench PROFILE-NAMES/mobile-rows checks the button itself, with taps.
    /// </summary>
    [Theory]
    [InlineData(false, "ACTIVATE", "Activate profile Kiln ramp")]
    [InlineData(true, "ACTIVE", "Profile Kiln ramp is active. Deactivate")]
    public void The_activate_button_says_the_state_and_the_profile(bool active, string label, string spoken)
    {
        Assert.Equal(label, ProfileRowConverters.ActivateLabel.Convert(active, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal(spoken, ProfileRowConverters.ActivateName.Convert(["Kiln ramp", active], typeof(string), null, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Parsed, not searched: the view's comments can name the converters, and a substring search would
    /// pass on a comment after the binding itself went back to the raw values.
    /// </summary>
    [Theory]
    [InlineData(MobileView, "{Binding CreatedOn, Converter={x:Static conv:ProfileRowConverters.CreatedOn}}")]
    [InlineData(MobileView, "{Binding Devices.Count, Converter={x:Static conv:ProfileRowConverters.DeviceCount}}")]
    [InlineData(DesktopView, "{Binding CreatedOn, Converter={x:Static conv:ProfileRowConverters.CreatedOn}}")]
    [InlineData(DesktopView, "{Binding Devices.Count, Converter={x:Static conv:ProfileRowConverters.DeviceCount}}")]
    public void The_row_binds_through_the_converters(string view, string binding)
    {
        var textValues = XDocument.Parse(BindingFacts.Source(view))
            .Descendants()
            .Where(e => e.Name.LocalName is "TextBlock" or "Run")
            .Select(e => (string?)e.Attribute("Text"))
            .ToList();

        Assert.Contains(binding, textValues);
        Assert.DoesNotContain(" DEVICE(S)", textValues);
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

        public CultureScope(string name) => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);

        public void Dispose() => CultureInfo.CurrentCulture = _culture;
    }
}
