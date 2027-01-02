using System.Text;
using Daqifi.Avalonia.Services;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Tells a user, in words the app owns, why a WiFi network name (SSID) or password cannot be sent
/// to the device (issue #700). The WiFi counterpart of <see cref="FriendlyNameRule"/>.
/// </summary>
/// <remarks>
/// <para>
/// Core owns the rule itself (daqifi/daqifi-core#992): <see cref="ScpiMessageProducer.IsWifiSsidValid"/>
/// and <see cref="ScpiMessageProducer.IsWifiPassphraseValid"/>, and
/// <c>UpdateNetworkConfigurationAsync</c> refuses a value that fails them before it sends anything.
/// Core's SCPI encoder writes ASCII, so each non-ASCII character would reach the device as
/// <c>?</c>. The firmware's SCPI lexer ends the string at a <c>"</c>. The firmware refuses an SSID
/// of more than 32 characters and keeps the old one, and it stores a password of fewer than 8
/// characters, which WPA cannot join with.
/// </para>
/// <para>
/// What Core does not own is the sentence a user reads. The checks below only choose which sentence
/// to show. The final word is always Core's, as in <see cref="FriendlyNameRule.Describe"/>: a value
/// these checks pass but Core refuses still gets <see cref="RuleText"/>.
/// </para>
/// </remarks>
public static class WifiSettingsRule
{
    /// <summary>Longest SSID the device stores, in characters. Core's limit.</summary>
    public const int SsidMaxLength = ScpiMessageProducer.MaximumWifiSsidLength;

    /// <summary>Shortest WPA password, in characters. Core's limit.</summary>
    public const int PasswordMinLength = ScpiMessageProducer.MinimumWifiPassphraseLength;

    /// <summary>Longest WPA password, in characters. Core's limit.</summary>
    public const int PasswordMaxLength = ScpiMessageProducer.MaximumWifiPassphraseLength;

    /// <summary>Both rules in one sentence, for the case no narrower message fits.</summary>
    public static string RuleText =>
        $"The device did not accept the WiFi settings. The network name must have 1 to {SsidMaxLength} " +
        $"characters and a WPA password {PasswordMinLength} to {PasswordMaxLength} characters: the letters A to Z, digits, spaces " +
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
                   : null)
               ?? (ScpiMessageProducer.IsWifiSsidValid(ssid) ? null : RuleText);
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
            return $"Enter a password of {PasswordMinLength} to {PasswordMaxLength} characters. For a network " +
                   "with no password, set SECURITY to None (Open Network).";
        }

        return DescribeCharacters(password, "password", "Change the network's password to use")
               ?? (password.Length is < PasswordMinLength or > PasswordMaxLength
                   ? $"A WPA password must have {PasswordMinLength} to {PasswordMaxLength} characters."
                   : null)
               ?? (ScpiMessageProducer.IsWifiPassphraseValid(password) ? null : RuleText);
    }

    /// <summary>
    /// A note for a network name with a space at its start or end, or null. The device takes the name
    /// as typed, and a phone keyboard adds a space after a word that it completes.
    /// </summary>
    public static string? DescribeOuterSpace(string? ssid) =>
        !string.IsNullOrWhiteSpace(ssid) && ssid != ssid.Trim()
            ? "This name starts or ends with a space. The device uses the space as a part of the name."
            : null;

    /// <summary>
    /// True when a device that reports <paramref name="reported"/> has the name that it was sent. The
    /// compare is exact. Only the default name differs: the device adds the last 4 digits of its MAC
    /// address to it, so "DAQiFi" becomes "DAQiFi-95AC".
    /// </summary>
    public static bool IsSameNetwork(string? sent, string? reported, string? macAddress)
    {
        var macDigits = string.Concat((macAddress ?? "").Where(char.IsAsciiHexDigit)).ToUpperInvariant();
        return reported == sent
               || (sent == "DAQiFi" && macDigits.Length >= 4 && reported == "DAQiFi-" + macDigits[^4..]);
    }

    /// <summary>The message when the device did not take the settings for a reason the app cannot name.</summary>
    public const string ApplyFailedText = "Failed to apply WiFi settings. " + AppLogSaver.Hint;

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
            // Core refuses such a value before it sends anything (daqifi/daqifi-core#992). The
            // checks above end with Core's own, so this is reached only if Core's refusal and its
            // check ever disagree. Never show ex.Message: it is developer text that ends in
            // "(Parameter '...')".
            appLogger.Warning(ex, $"Rejected WiFi settings for device {device.LogName()}");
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
