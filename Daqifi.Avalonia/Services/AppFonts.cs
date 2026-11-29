using Avalonia;
using Avalonia.Media;

namespace Daqifi.Avalonia.Services;

/// <summary>Makes <c>FontFamily="Consolas"</c> resolve to a monospace font on every platform.</summary>
/// <remarks>
/// <para>
/// The views ask for Consolas for numbers and serial numbers, in about fifty places. Consolas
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
/// The stand-in is ONE family name on purpose. A single name is looked up with no further check,
/// so "monospace" gets the platform's monospace alias (fontconfig on Linux, fonts.xml on Android).
/// In a comma-separated list Avalonia keeps a font only if its own name contains the requested
/// name, so "monospace" in a list never matches anything (a font is named "DejaVu Sans Mono",
/// not "monospace").
/// </para>
/// </remarks>
public static class AppFonts
{
    private const string Consolas = "Consolas";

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
        isWindows ? null : new FontFamily(isApple ? "Menlo" : "monospace");

    private static bool IsApple() =>
        OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst();
}
