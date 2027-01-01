using Avalonia;
using Avalonia.Media;

namespace Daqifi.Avalonia.Services;

/// <summary>Makes <c>FontFamily="Consolas"</c> resolve to a monospace font on every platform.</summary>
/// <remarks>
/// <para>
/// The views ask for Consolas (the MonoFontFamily token) for numbers and serial numbers. Consolas
/// exists only on Windows. Elsewhere Avalonia draws the platform's default font, which has
/// proportional digits, so a live value changes width as it changes ("1111" is narrower than
/// "8888") and the text jitters. One font-family mapping here fixes every site; the views keep
/// their markup.
/// </para>
/// <para>
/// Avalonia applies a mapping whenever the requested name matches, not only when the font is
/// missing, so Windows gets no mapping and keeps the real Consolas.
/// </para>
/// <para>
/// macOS and iOS get the system Menlo. Android and Linux get the bundled DejaVu Sans Mono (#1228).
/// Their "monospace" alias was a different font on each system (Droid Sans Mono on Android, the
/// fontconfig choice on Linux). Menlo is derived from DejaVu Sans Mono, so all four now draw nearly
/// the same digits. The mapped family has a key, so Avalonia looks the name up in the bundled files,
/// not in the system fonts.
/// </para>
/// <para>
/// The two files are DejaVu Sans Mono 2.35 (Bitstream Vera license, see ThirdPartyNotices.txt),
/// subset to the Latin, Greek, punctuation, symbol and arrow blocks. A character outside them falls
/// back to a system font. The license stays in the files' name table. To make them again:
/// <c>pyftsubset DejaVuSansMono.ttf --unicodes="U+0020-007E,U+00A0-017F,U+0370-03FF,U+2000-23FF,U+25A0-25FF,U+FFFD"
/// --name-IDs='*' --name-languages='*' --layout-features='*'</c>, and the same for the bold file.
/// </para>
/// </remarks>
public static class AppFonts
{
    private const string Consolas = "Consolas";

    /// <summary>The bundled monospace family. Assets/Fonts holds its regular and bold files.</summary>
    internal const string BundledMono = "avares://Daqifi.Avalonia/Assets/Fonts#DejaVu Sans Mono";

    /// <summary>
    /// The font of the controls, for a view that draws its texts itself. <see cref="Typeface.Default"/> is the font of
    /// the phone or the computer. The user can choose that one on some phones, and a wide one takes the room of the lines.
    /// </summary>
    internal static readonly Typeface Drawn = new("fonts:Inter#Inter, $Default");

    /// <summary>Adds the Consolas stand-in for this platform to the app's font options.</summary>
    public static AppBuilder WithMonospaceFallback(this AppBuilder builder)
    {
        var standIn = ConsolasStandIn(OperatingSystem.IsWindows(), IsApple());
        return standIn is null
            ? builder
            : builder.With(new FontManagerOptions
            {
                FontFamilyMappings = new Dictionary<string, FontFamily> { [Consolas] = standIn },
            });
    }

    /// <summary>The family that replaces Consolas, or null where Consolas is installed.</summary>
    internal static FontFamily? ConsolasStandIn(bool isWindows, bool isApple) =>
        isWindows ? null : new FontFamily(isApple ? "Menlo" : BundledMono);

    private static bool IsApple() =>
        OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst();
}
