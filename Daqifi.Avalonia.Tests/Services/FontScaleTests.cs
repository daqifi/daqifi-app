using System.Globalization;
using System.Text.RegularExpressions;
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

        FontScale.Apply(resources, 1.3);
        FontScale.Apply(resources, 1.2);

        Assert.Equal(15 * 1.2, (double)resources["FontSizeBody"]!, 9);
    }

    [Theory]
    [InlineData(1.0, 1.0)]
    [InlineData(1.3, 1.3)]
    [InlineData(1.15, 1.15)]
    [InlineData(1.5, 1.3)]   // The phone layouts clip above 1.3.
    [InlineData(2.0, 1.3)]   // Android 14+ offers up to 2.0.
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
        Assert.Equal(15 * 1.3, (double)resources["FontSizeBody"]!, 9);

        FontScale.Apply(resources, 0.85);
        Assert.Equal(15.0, (double)resources["FontSizeBody"]!, 9);
    }

    [Theory]
    [InlineData(1.0, 18.0, 54.0)]   // The designed tokens: three lines of 18.
    [InlineData(1.15, 21.0, 105.0)] // Round(20.7), five lines.
    [InlineData(1.3, 23.0, 115.0)]  // Round(23.4), five lines.
    public void Apply_ScalesTheStatusLinePitchAndItsReservedHeight(double scale, double lineHeight, double minHeight)
    {
        var resources = new ResourceDictionary();

        FontScale.Apply(resources, scale);

        Assert.Equal(lineHeight, (double)resources["LineHeightLabel"]!);
        Assert.Equal(minHeight, (double)resources["MinHeightStatus"]!);
    }

    [Fact]
    public void DesignedSizes_MatchTheTokens()
    {
        var tokens = XDocument.Parse(BindingFacts.Source(TokensPath)).Descendants()
            .Where(e => e.Name.LocalName == "Double")
            .ToDictionary(
                e => e.Attributes().Single(a => a.Name.LocalName == "Key").Value,
                e => double.Parse(e.Value, CultureInfo.InvariantCulture));

        foreach (var (key, size) in FontScale.DesignedSizes.Where(kv => kv.Key != "ControlContentThemeFontSize"))
        {
            Assert.True(tokens.TryGetValue(key, out var token), $"{key} is not in DesignTokens.axaml");
            Assert.Equal(token, size);
        }

        Assert.Equal(FontScale.LineHeightLabel, tokens["LineHeightLabel"]);
        Assert.Equal(3 * FontScale.LineHeightLabel, tokens["MinHeightStatus"]);

        // A new step in the type ramp that is not scaled would stay small.
        Assert.All(tokens.Keys.Where(k => k.StartsWith("FontSize", StringComparison.Ordinal)),
            k => Assert.True(FontScale.DesignedSizes.ContainsKey(k), $"{k} is not in FontScale.DesignedSizes"));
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

    /// <summary>
    /// The pill buttons and segmented toggles in the phone views take their size from the shared
    /// control themes, so a fixed size there does not scale either.
    /// </summary>
    [Fact]
    public void SharedThemesUsedByPhoneViews_UseTokensNotFixedSizes()
    {
        var used = PhoneViews()
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"Theme=""\{StaticResource (\w+)\}""").Select(m => m.Groups[1].Value))
            .ToHashSet();
        var resources = Path.Combine(BindingFacts.RepoRoot(), "Daqifi.Avalonia", "Daqifi.Desktop", "Resources");

        var themes = Directory.EnumerateFiles(resources, "*.axaml")
            .SelectMany(f => XDocument.Parse(File.ReadAllText(f)).Descendants().Where(e => e.Name.LocalName == "ControlTheme"))
            .Where(t => used.Contains(t.Attributes().SingleOrDefault(a => a.Name.LocalName == "Key")?.Value ?? ""))
            .ToList();
        Assert.Contains(themes, t => t.Attributes().Any(a => a.Value == "PillButton"));

        var offenders = themes
            .SelectMany(t => t.Descendants().Where(e => e.Name.LocalName == "Setter"
                                                        && e.Attribute("Property")?.Value == "FontSize"
                                                        && IsNumber(e.Attribute("Value")?.Value))
                .Select(_ => t.Attributes().Single(a => a.Name.LocalName == "Key").Value))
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
