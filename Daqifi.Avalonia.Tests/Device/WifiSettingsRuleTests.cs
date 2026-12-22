using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #700: the drawer sent any SSID or WiFi password. Core's encoder turns each non-ASCII
/// character into <c>?</c>, the firmware ends the value at a <c>"</c>, refuses an SSID of more than
/// 32 characters and stores a WPA password of fewer than 8. <see cref="WifiSettingsRule"/> says,
/// before anything is sent, which values the device cannot take as typed. Since Core 2.1.0 the rule
/// is Core's (daqifi-core#992); the app keeps the words.
/// </summary>
public class WifiSettingsRuleTests
{
    /// <summary>An iPhone hotspot's default name: iOS writes the apostrophe as U+2019.</summary>
    private const string IphoneHotspot = "Sam’s iPhone";

    [Theory]
    [InlineData(1)]
    [InlineData(WifiSettingsRule.SsidMaxLength)]
    public void An_ssid_of_1_to_32_characters_is_accepted(int length)
    {
        Assert.Null(WifiSettingsRule.DescribeSsid(new string('S', length)));
    }

    [Fact]
    public void An_ssid_of_33_characters_is_refused_with_the_limit()
    {
        var message = WifiSettingsRule.DescribeSsid(new string('S', WifiSettingsRule.SsidMaxLength + 1));

        Assert.NotNull(message);
        Assert.Contains("32 characters or fewer", message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_ssid_is_refused(string? ssid)
    {
        Assert.Equal("Enter a network name of 1 to 32 characters.", WifiSettingsRule.DescribeSsid(ssid));
    }

    [Fact]
    public void An_iphone_hotspot_name_is_refused_and_the_message_names_the_character()
    {
        var message = WifiSettingsRule.DescribeSsid(IphoneHotspot);

        Assert.NotNull(message);
        Assert.Contains("'’'", message);
        // Typing ' instead would name a different network; the network must get a new name.
        Assert.Contains("iPhone", message);
    }

    [Theory]
    [InlineData("Lab \"B\" 2.4")]
    [InlineData("Lab\u0001")]
    [InlineData("Café")]
    [InlineData("Lab \U0001F52C")]
    public void An_ssid_the_device_cannot_store_as_typed_is_refused(string ssid)
    {
        Assert.NotNull(WifiSettingsRule.DescribeSsid(ssid));
    }

    [Fact]
    public void A_control_character_is_named_as_hidden_not_printed()
    {
        Assert.Contains("a hidden control character", WifiSettingsRule.DescribeSsid("Lab\tB"));
    }

    [Theory]
    [InlineData("Lab B 2.4")]
    [InlineData("Lab's net")]
    [InlineData("a-b_c.d!@#$%^&*()+=")]
    [InlineData("[]{};:,<>/?\\|`~ ")]
    public void An_ssid_of_keyboard_symbols_is_accepted(string ssid)
    {
        Assert.Null(WifiSettingsRule.DescribeSsid(ssid));
    }

    [Theory]
    [InlineData(WifiSettingsRule.PasswordMinLength)]
    [InlineData(WifiSettingsRule.PasswordMaxLength)]
    public void A_wpa_password_of_8_to_63_characters_is_accepted(int length)
    {
        Assert.Null(WifiSettingsRule.DescribePassword(new string('p', length), WifiSecurityType.WpaPskPhrase));
    }

    [Theory]
    [InlineData(WifiSettingsRule.PasswordMinLength - 1)]
    [InlineData(WifiSettingsRule.PasswordMaxLength + 1)]
    public void A_wpa_password_outside_8_to_63_characters_is_refused_with_the_limits(int length)
    {
        var message = WifiSettingsRule.DescribePassword(new string('p', length), WifiSecurityType.WpaPskPhrase);

        Assert.NotNull(message);
        Assert.Contains("8 to 63 characters", message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void An_empty_wpa_password_is_refused(string? password)
    {
        Assert.Equal(
            "Enter a password of 8 to 63 characters. For a network with no password, set SECURITY to None (Open Network).",
            WifiSettingsRule.DescribePassword(password, WifiSecurityType.WpaPskPhrase));
    }

    [Theory]
    [InlineData("pa\"ss;word")]
    [InlineData("pass’word")]
    [InlineData("pass\nword")]
    public void A_wpa_password_the_device_cannot_store_as_typed_is_refused(string password)
    {
        Assert.NotNull(WifiSettingsRule.DescribePassword(password, WifiSecurityType.WpaPskPhrase));
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("pa\"ss")]
    public void An_open_network_sends_no_password_so_any_password_is_accepted(string password)
    {
        Assert.Null(WifiSettingsRule.DescribePassword(password, WifiSecurityType.None));
    }

    [Theory]
    [InlineData("Lab B ", true)]
    [InlineData(" Lab B", true)]
    [InlineData("Lab B", false)]
    [InlineData("  ", false)]
    [InlineData(null, false)]
    public void A_space_at_the_start_or_the_end_of_an_ssid_gets_a_note(string? ssid, bool note)
    {
        Assert.Equal(note, WifiSettingsRule.DescribeOuterSpace(ssid) is not null);
    }

    [Fact]
    public void The_limits_are_cores()
    {
        Assert.Equal(ScpiMessageProducer.MaximumWifiSsidLength, WifiSettingsRule.SsidMaxLength);
        Assert.Equal(ScpiMessageProducer.MinimumWifiPassphraseLength, WifiSettingsRule.PasswordMinLength);
        Assert.Equal(ScpiMessageProducer.MaximumWifiPassphraseLength, WifiSettingsRule.PasswordMaxLength);
    }

    [Theory]
    [InlineData("Lab B 2.4")]
    [InlineData(" Lab ")]
    [InlineData("[]{};:,<>/?\\|`~ ")]
    [InlineData("Sam’s iPhone")]
    [InlineData("Lab \"B\"")]
    [InlineData("Café")]
    [InlineData("Lab\u0001")]
    [InlineData("12345678901234567890123456789012")]
    [InlineData("123456789012345678901234567890123")]
    public void An_ssid_passes_only_if_core_accepts_it(string ssid)
    {
        // A name of spaces only is the one value the app refuses and Core takes (An_empty_ssid_is_refused).
        Assert.Equal(ScpiMessageProducer.IsWifiSsidValid(ssid), WifiSettingsRule.DescribeSsid(ssid) is null);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("pass word!")]
    [InlineData("1234567")]
    [InlineData("pa\"ss;word")]
    [InlineData("pass’word")]
    [InlineData("pass\nword")]
    [InlineData("123456789012345678901234567890123456789012345678901234567890123")]
    [InlineData("1234567890123456789012345678901234567890123456789012345678901234")]
    public void A_wpa_password_passes_only_if_core_accepts_it(string password)
    {
        Assert.Equal(
            ScpiMessageProducer.IsWifiPassphraseValid(password),
            WifiSettingsRule.DescribePassword(password, WifiSecurityType.WpaPskPhrase) is null);
    }
}
