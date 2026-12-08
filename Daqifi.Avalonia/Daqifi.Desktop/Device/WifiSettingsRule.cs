using System.Text;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Tells a user, in words the app owns, why a WiFi network name (SSID) or password cannot be sent
/// to the device (issue #700). The WiFi counterpart of <see cref="FriendlyNameRule"/>.
/// </summary>
/// <remarks>
/// <para>
/// Core 2.0.0 sends both values with no check (daqifi/daqifi-core#992). Its SCPI encoder writes
/// ASCII, so each non-ASCII character reaches the device as <c>?</c>. The firmware's SCPI lexer
/// ends the string at a <c>"</c>. The firmware refuses an SSID of more than 32 characters and keeps
/// the old one, and it stores a password of fewer than 8 characters, which WPA cannot join with.
/// Then the device leaves its network and does not join the one the user typed.
/// </para>
/// <para>
/// When Core adds its own rule (daqifi/daqifi-core#992), the last check of each method below
/// must ask Core, as <see cref="FriendlyNameRule.Describe"/> asks
/// <c>ScpiMessageProducer.IsFriendlyNameValid</c>.
/// </para>
/// </remarks>
public static class WifiSettingsRule
{
    /// <summary>Longest SSID the device stores, in characters (firmware <c>WDRV_WINC_MAX_SSID_LEN</c>).</summary>
    public const int SsidMaxLength = 32;

    /// <summary>Shortest WPA password, in characters (IEEE 802.11i).</summary>
    public const int PasswordMinLength = 8;

    /// <summary>Longest WPA password, in characters (IEEE 802.11i).</summary>
    public const int PasswordMaxLength = 63;

    /// <summary>Both rules in one sentence, for the case no narrower message fits.</summary>
    public const string RuleText =
        "The device did not accept the WiFi settings. The network name must have 1 to 32 " +
        "characters and a WPA password 8 to 63 characters: the letters A to Z, digits, spaces " +
        "and standard keyboard symbols, but not \".";

    /// <summary>
    /// Returns a message that says what is wrong with <paramref name="ssid"/> and what is allowed,
    /// or null when the device will store it as typed.
    /// </summary>
    public static string? DescribeSsid(string? ssid)
    {
        if (string.IsNullOrWhiteSpace(ssid))
        {
            return $"Enter a network name of 1 to {SsidMaxLength} characters.";
        }

        // Typing a straight ' instead would name a different network, so the only fix for a
        // character the device cannot send is a new name on the network itself.
        return DescribeCharacters(ssid, "network name", "Rename the network with",
                   " For an iPhone hotspot, change the iPhone's name in Settings, General, About.")
               ?? (ssid.Length > SsidMaxLength
                   ? $"The network name is too long. Use {SsidMaxLength} characters or fewer."
                   : null);
    }

    /// <summary>
    /// Returns a message that says what is wrong with <paramref name="password"/> and what is
    /// allowed, or null when the device will store it as typed. An open network sends no password,
    /// so any password passes when <paramref name="securityType"/> is not WPA.
    /// </summary>
    public static string? DescribePassword(string? password, WifiSecurityType securityType)
    {
        if (securityType != WifiSecurityType.WpaPskPhrase)
        {
            return null;
        }

        if (string.IsNullOrEmpty(password))
        {
            return $"Enter a password of {PasswordMinLength} to {PasswordMaxLength} characters.";
        }

        return DescribeCharacters(password, "password", "Change the network's password to use")
               ?? (password.Length is < PasswordMinLength or > PasswordMaxLength
                   ? $"A WPA password must have {PasswordMinLength} to {PasswordMaxLength} characters."
                   : null);
    }

    /// <summary>The message when the device did not take the settings for a reason the app cannot name.</summary>
    public const string ApplyFailedText = "Failed to apply WiFi settings. See the application log for details.";

    /// <summary>
    /// Checks the WiFi settings that <paramref name="device"/> holds, then sends them. Returns
    /// null when the device took them, or the sentence to show the user.
    /// </summary>
    /// <remarks>
    /// The desktop device drawer and the phone's Device sheet (#628) both apply through here, so
    /// they check and report in the same words. A value that breaks the rule is never sent, so the
    /// LAN commands are unreachable for it.
    /// </remarks>
    public static async Task<string?> ApplyAsync(IStreamingDevice device, IAppLogger appLogger)
    {
        var configuration = device.NetworkConfiguration;
        if ((DescribeSsid(configuration.Ssid)
             ?? DescribePassword(configuration.Password, configuration.SecurityType)) is { } problem)
        {
            return problem;
        }

        try
        {
            await device.UpdateNetworkConfiguration();
            return null;
        }
        catch (ArgumentException ex)
        {
            // Core refuses such a value once daqifi/daqifi-core#992 lands, before it sends
            // anything. Reached only if its rule and this one disagree. Never show ex.Message: it
            // is developer text that ends in "(Parameter '...')".
            appLogger.Warning(ex, $"Rejected WiFi settings for device {device.DeviceDisplayName}");
            return RuleText;
        }
        catch (Exception ex)
        {
            appLogger.Error(ex, "Failed to update network configuration");
            return ApplyFailedText;
        }
    }

    // Characters before length: an iPhone hotspot name has the right length, and its apostrophe
    // (U+2019) is the thing the user has to change.
    private static string? DescribeCharacters(string value, string what, string remedy, string note = "")
    {
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Value is '"' or < 0x20 or > 0x7E)
            {
                var shown = Rune.IsControl(rune) ? "a hidden control character" : $"'{rune}'";
                return $"The device cannot use {shown} in a {what}. {remedy} only the letters A to Z, " +
                       $"digits, spaces and keyboard symbols other than \".{note}";
            }
        }

        return null;
    }
}
