using System.Xml.Linq;
using Daqifi.Avalonia.Services;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>
/// The views ask for Consolas for live numbers, and only Windows has it. Elsewhere the digits
/// were proportional, so a changing value jittered. <see cref="AppFonts"/> maps Consolas to a
/// monospace font on the other platforms.
/// </summary>
public class AppFontsTests
{
    [Fact]
    public void Windows_KeepsTheRealConsolas() =>
        // Avalonia applies a mapping even when the requested font exists.
        Assert.Null(AppFonts.ConsolasStandIn(isWindows: true, isApple: false));

    [Theory]
    [InlineData(true, "Menlo")]
    [InlineData(false, "monospace")]
    public void OtherPlatforms_GetOneMonospaceFamily(bool isApple, string expected)
    {
        var standIn = AppFonts.ConsolasStandIn(isWindows: false, isApple);

        Assert.NotNull(standIn);
        Assert.Equal(expected, standIn.Name);
        // A comma-separated list gets a composite key, and Avalonia then drops "monospace"
        // because no font is named "monospace". Only a single name reaches the system alias.
        Assert.Null(standIn.Key);
    }

    [Fact]
    public void MonoFontFamilyToken_IsTheSingleNameTheMappingReplaces()
    {
        var tokens = XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/Resources/DesignTokens.axaml"));
        var token = tokens.Descendants()
            .Single(e => e.Name.LocalName == "FontFamily"
                         && e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == "MonoFontFamily"));

        Assert.Equal("Consolas", token.Value.Trim());
    }
}
