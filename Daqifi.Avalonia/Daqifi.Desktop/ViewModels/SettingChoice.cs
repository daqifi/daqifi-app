using Daqifi.Core.Device.Network;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.ViewModels;

/// <summary>One choice of a list for a setting that is an enum of Core, with the text that the user sees.</summary>
/// <remarks>
/// A screen reader gets the choice of a closed list from <see cref="ToString"/>, and not from the item template.
/// With the enum itself in the list it said "WpaPskPhrase".
/// </remarks>
/// <param name="Value">The setting. Bind it with <c>SelectedValue</c>.</param>
/// <param name="Label">The text.</param>
public sealed record SettingChoice(Enum Value, string Label)
{
    /// <summary>How the device uses WiFi.</summary>
    public static IReadOnlyList<SettingChoice> WifiModes { get; } = [Described(WifiMode.ExistingNetwork), Described(WifiMode.SelfHosted)];

    /// <summary>The security of the WiFi network.</summary>
    public static IReadOnlyList<SettingChoice> WifiSecurityTypes { get; } =
        [Described(WifiSecurityType.None), Described(WifiSecurityType.WpaPskPhrase)];

    /// <summary>The formats of a log on the SD card, with the names for users (#1226).</summary>
    public static IReadOnlyList<SettingChoice> SdCardFormats { get; } =
        [Format(SdCardLogFormat.Protobuf), Format(SdCardLogFormat.Json), Format(SdCardLogFormat.Csv)];

    /// <inheritdoc/>
    public override string ToString() => Label;

    private static SettingChoice Described(Enum value) => new(value, EnumDescriptionConverter.GetEnumDescription(value));

    private static SettingChoice Format(SdCardLogFormat format) => new(format, SdCardLogFormatInfo.ChoiceLabelFor(format));
}
