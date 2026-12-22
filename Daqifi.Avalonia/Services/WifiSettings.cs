namespace Daqifi.Avalonia.Services;

/// <summary>
/// Opens the phone's WiFi settings, for a new device that makes its own WiFi network (#1270).
/// </summary>
/// <remarks>
/// The Android head sets <see cref="Open"/> before any view exists, because the button's visibility
/// is read when the Live Graph view binds. iOS leaves it null: an iOS app can open only its own page
/// in Settings, so the phone shell shows no button there.
/// </remarks>
public static class WifiSettings
{
    public static Action? Open { get; set; }
}
