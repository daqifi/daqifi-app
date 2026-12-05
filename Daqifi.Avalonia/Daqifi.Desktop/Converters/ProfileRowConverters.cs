// Avalonia-only: no upstream counterpart, so no @port marker.

using System.Globalization;
using Avalonia.Data.Converters;

namespace Daqifi.Desktop.Converters;

/// <summary>
/// The text of a saved-profile row on the phone: its date and its device count (issue #820).
/// </summary>
/// <remarks>
/// <c>Profile</c> comes from Daqifi.Core, so the row text cannot be a property on it. These two
/// converters are bound with <c>x:Static</c> from <c>ProfilesMobileView.axaml</c>.
/// </remarks>
public static class ProfileRowConverters
{
    /// <summary>"1 DEVICE", "2 DEVICES" — the same rule as the desktop status bar (#772).</summary>
    public static readonly IValueConverter DeviceCount = new FuncValueConverter<int, string>(DeviceCountText);

    /// <summary>The short date and time, no seconds — the same text a Logged Data row shows.</summary>
    public static readonly IValueConverter CreatedOn = new FuncValueConverter<DateTime, string>(CreatedOnText);

    internal static string DeviceCountText(int count) => count == 1 ? "1 DEVICE" : $"{count} DEVICES";

    internal static string CreatedOnText(DateTime createdOn) => createdOn.ToString("g", CultureInfo.CurrentCulture);
}
