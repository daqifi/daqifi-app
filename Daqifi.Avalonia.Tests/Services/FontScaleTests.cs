using System.Globalization;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Daqifi.Avalonia.Services;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>
/// The phone app drew every text at the same size whatever the Android font size was (#865).
/// <see cref="FontScale"/> writes the type ramp multiplied by that setting over the tokens.
/// </summary>
public class FontScaleTests
{
    private const string TokensPath = "Daqifi.Avalonia/Daqifi.Desktop/Resources/DesignTokens.axaml";

    [Fact]
    public void Apply_MultipliesEachSizeByTheScale()
    {
        var resources = new ResourceDictionary();

        FontScale.Apply(resources, 1.3);

        Assert.Equal(15 * 1.3, (double)resources["FontSizeBody"]!, 9);
        foreach (var (key, size) in FontScale.DesignedSizes)
        {
            Assert.Equal(size * 1.3, (double)resources[key]!, 9);
        }
    }

    [Fact]
    public void Apply_AgainAfterAChange_StartsFromTheDesignedSizeNotThePreviousValue()
    {
        var resources = new ResourceDictionary();

        FontScale.Apply(resources, 1.5);
        FontScale.Apply(resources, 1.2);

        Assert.Equal(15 * 1.2, (double)resources["FontSizeBody"]!, 9);
    }

    [Theory]
    [InlineData(1.0, 1.0)]
    [InlineData(1.3, 1.3)]
    [InlineData(1.5, 1.5)]
    [InlineData(2.0, 1.5)]   // Android 14+ offers up to 2.0; the phone layouts clip above 1.5.
    [InlineData(0.85, 1.0)]  // Android's "small"; the layouts are designed at 1.0.
    [InlineData(0.0, 1.0)]
    [InlineData(double.NaN, 1.0)]
    [InlineData(double.PositiveInfinity, 1.0)]
    public void Clamp_KeepsTheScaleInTheSupportedRange(double systemScale, double expected) =>
        Assert.Equal(expected, FontScale.Clamp(systemScale));

    [Fact]
    public void Apply_OutsideTheRange_WritesTheClampedSize()
    {
        var resources = new ResourceDictionary();

        FontScale.Apply(resources, 2.0);
        Assert.Equal(15 * 1.5, (double)resources["FontSizeBody"]!, 9);

        FontScale.Apply(resources, 0.85);
        Assert.Equal(15.0, (double)resources["FontSizeBody"]!, 9);
    }

    [Fact]
    public void DesignedSizes_MatchTheFontSizeTokens()
    {
        var tokens = XDocument.Parse(BindingFacts.Source(TokensPath)).Descendants()
            .Where(e => e.Name.LocalName == "Double")
            .Select(e => (Key: e.Attributes().Single(a => a.Name.LocalName == "Key").Value, e.Value))
            .Where(t => t.Key.StartsWith("FontSize", StringComparison.Ordinal))
            .ToDictionary(t => t.Key, t => double.Parse(t.Value, CultureInfo.InvariantCulture));

        var designed = FontScale.DesignedSizes
            .Where(kv => kv.Key.StartsWith("FontSize", StringComparison.Ordinal))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.Equal(tokens.OrderBy(kv => kv.Key), designed.OrderBy(kv => kv.Key));
    }

    [Fact]
    public void ControlContentThemeFontSize_MatchesTheFluentTheme()
    {
        Assert.True(new FluentTheme().TryGetResource("ControlContentThemeFontSize", ThemeVariant.Dark, out var fluent));

        Assert.Equal(Convert.ToDouble(fluent, CultureInfo.InvariantCulture), FontScale.DesignedSizes["ControlContentThemeFontSize"]);
    }

    /// <summary>
    /// A <c>StaticResource</c> reads the token once, at load, so that text would not follow a
    /// font size change made while the app runs.
    /// </summary>
    [Fact]
    public void NoView_ReadsAScaledSizeWithStaticResource()
    {
        var offenders = AllAxaml()
            .Where(f => FontScale.DesignedSizes.Keys.Any(k => File.ReadAllText(f).Contains("StaticResource " + k + "}", StringComparison.Ordinal)))
            .Select(f => Path.GetRelativePath(BindingFacts.RepoRoot(), f))
            .ToList();

        Assert.Empty(offenders);
    }

    /// <summary>
    /// A fixed number does not scale. Icons keep a fixed size, as dp-sized icons do in native
    /// Android apps; text in the phone views must use a token.
    /// </summary>
    [Fact]
    public void PhoneViewText_UsesTokensNotFixedSizes()
    {
        var offenders = PhoneViews()
            .SelectMany(f => XDocument.Parse(File.ReadAllText(f)).Descendants()
                .Where(IsFixedSizeText)
                .Select(e => $"{Path.GetFileName(f)}: {e.ToString().Split('\n')[0]}"))
            .ToList();

        Assert.Empty(offenders);
    }

    private static bool IsFixedSizeText(XElement e)
    {
        if (e.Name.LocalName == "TextBlock" && IsNumber(e.Attribute("FontSize")?.Value))
        {
            // The unread-count badge is a fixed 15 px circle; a larger digit would not fit in it.
            return e.Attribute("Text")?.Value != "{Binding NotificationCount}";
        }

        return e.Name.LocalName == "Setter"
               && e.Attribute("Property")?.Value == "FontSize"
               && IsNumber(e.Attribute("Value")?.Value)
               && e.Parent?.Attribute("Selector")?.Value is { } selector
               && selector.Contains("TextBlock", StringComparison.Ordinal);
    }

    private static bool IsNumber(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private static IEnumerable<string> AllAxaml() =>
        Directory.EnumerateFiles(Path.Combine(BindingFacts.RepoRoot(), "Daqifi.Avalonia"), "*.axaml", SearchOption.AllDirectories);

    private static IEnumerable<string> PhoneViews()
    {
        var views = Path.Combine(BindingFacts.RepoRoot(), "Daqifi.Avalonia", "Views");
        var files = new[] { Path.Combine(views, "MobileMainView.axaml"), Path.Combine(views, "MobileShellView.axaml") }
            .Concat(Directory.EnumerateFiles(Path.Combine(views, "Mobile"), "*.axaml"))
            .ToList();
        Assert.All(files, f => Assert.True(File.Exists(f), f));
        return files;
    }
}
