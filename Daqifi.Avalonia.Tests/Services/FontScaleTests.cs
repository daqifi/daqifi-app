using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>
/// The phone app drew every text at the same size whatever the Android font size (#865) or the
/// iOS text size (#1120) was.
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

    /// <summary>
    /// The iPhone app ignored the iOS text size (#1120). The body sizes are UIKit's for each
    /// text size category.
    /// </summary>
    [Theory]
    [InlineData("S", 15.0, 1.0)]        // Smaller than the default: the layouts are designed at 1.0.
    [InlineData("L", 17.0, 1.0)]        // The default.
    [InlineData("XL", 19.0, 19.0 / 17)]
    [InlineData("XXL", 21.0, 21.0 / 17)]
    [InlineData("XXXL", 23.0, 1.3)]     // 1.35, more than the phone layouts hold.
    [InlineData("AX5", 53.0, 1.3)]      // The largest accessibility size.
    public void FromIosBodySize_GivesTheBodyRatio_AndApplyClampsIt(string category, double bodyPointSize, double expected)
    {
        var resources = new ResourceDictionary();

        FontScale.Apply(resources, FontScale.FromIosBodySize(bodyPointSize));

        Assert.True(Math.Abs(15 * expected - (double)resources["FontSizeBody"]!) < 1e-9, category);
    }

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
    [InlineData(1.0, 18.0, 72.0)]   // The designed tokens: four lines of 18.
    [InlineData(1.15, 21.0, 105.0)] // Round(20.7), five lines.
    [InlineData(1.3, 23.0, 115.0)]  // Round(23.4), five lines.
    public void Apply_ScalesTheStatusLinePitchAndItsReservedHeight(double scale, double lineHeight, double minHeight)
    {
        var resources = new ResourceDictionary();

        FontScale.Apply(resources, scale);

        Assert.Equal(lineHeight, (double)resources["LineHeightLabel"]!);
        Assert.Equal(minHeight, (double)resources["MinHeightStatus"]!);
        Assert.Equal(3 * lineHeight, (double)resources["MinHeightStatusShort"]!);
        Assert.Equal(2 * lineHeight, (double)resources["MinHeightStatusStreaming"]!);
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
        Assert.Equal(4 * FontScale.LineHeightLabel, tokens["MinHeightStatus"]);
        Assert.Equal(3 * FontScale.LineHeightLabel, tokens["MinHeightStatusShort"]);
        Assert.Equal(2 * FontScale.LineHeightLabel, tokens["MinHeightStatusStreaming"]);
        Assert.Equal(FontScale.WidthChannelBox, tokens["WidthChannelBox"]);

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

    /// <summary>
    /// The live plot draws its own text, so the token scaling did not reach the channel names,
    /// the values or the axes of an active graph (review of #877).
    /// </summary>
    [Fact]
    public void LivePlot_DefaultTextSizes_AreTheTokensTheViewBinds()
    {
        Assert.Equal(FontScale.DesignedSizes["FontSizeCaption"], LivePlot.LegendFontSizeProperty.GetDefaultValue(typeof(LivePlot)));
        Assert.Equal(FontScale.DesignedSizes["FontSizeFootnote"], LivePlot.AxisFontSizeProperty.GetDefaultValue(typeof(LivePlot)));

        var plot = Assert.Single(XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Views/MobileShellView.axaml"))
            .Descendants(), e => e.Name.LocalName == "LivePlot");
        Assert.Equal("{DynamicResource FontSizeCaption}", plot.Attribute("LegendFontSize")?.Value);
        Assert.Equal("{DynamicResource FontSizeFootnote}", plot.Attribute("AxisFontSize")?.Value);
    }

    [Fact]
    public void LivePlot_DrawsNoTextAtAFixedSize()
    {
        // Text(text, size, brush) is the plot's only way to make text. Every call must pass one of
        // the two bound sizes, not a number or a constant.
        var source = BindingFacts.Source("Daqifi.Avalonia/Views/LivePlot.cs");
        var sizes = Regex.Matches(source, @"\bText\([^;]*?,\s*(\w+),\s*(?:brush|AxisText)\)")
            .Select(m => m.Groups[1].Value)
            .ToList();

        Assert.True(sizes.Count >= 6, $"found {sizes.Count} Text calls");
        Assert.All(sizes, size => Assert.Contains(size, new[] { "size", "axisSize" }));
    }

    [Theory]
    [InlineData(11.0, 1.0)]
    [InlineData(14.3, 1.3)]
    public void LivePlot_AxisRows_GrowWithTheAxisText(double axisFontSize, double k)
    {
        var (unitRow, timeLabel, caption, gutter) = LivePlot.AxisMetrics(axisFontSize);

        Assert.Equal(16 * k, unitRow, 9);
        Assert.Equal(16 * k, timeLabel, 9);
        Assert.Equal(26 * k, caption, 9);
        Assert.Equal(28 * k, gutter, 9);
    }

    [Theory]
    [InlineData(13.0, 1.0)]
    [InlineData(16.9, 1.3)]
    public void LivePlot_LegendRows_GrowWithTheLegendText(double legendFontSize, double k)
    {
        var (lineHeight, maximumNameWidth) = LivePlot.LegendMetrics(legendFontSize);

        Assert.Equal(18 * k, lineHeight, 9);
        Assert.Equal(90 * k, maximumNameWidth, 9);
    }

    /// <summary>A 16-channel legend at 1.3 still keeps three columns on a 340 px strip.</summary>
    [Fact]
    public void LivePlot_LargerLegend_StillKeepsThreeColumns()
    {
        var (_, maximumNameWidth) = LivePlot.LegendMetrics(16.9);

        var width = LivePlot.LegendColumnWidth(widest: 300, widestValue: 78, available: 340, count: 16, maximumNameWidth);

        Assert.True((int)(340 / width) >= 3, $"column width {width}");
    }

    /// <summary>
    /// At 1.3 the default profile name ran under EDIT and off the screen, because a horizontal
    /// StackPanel gave it unlimited width (device check of #877).
    /// </summary>
    [Fact]
    public void ProfileName_IsTrimmedInsideTheRow()
    {
        var name = Assert.Single(XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Views/Mobile/ProfilesMobileView.axaml"))
            .Descendants(), e => e.Name.LocalName == "TextBlock" && e.Attribute("Text")?.Value == "{Binding Name}" && e.Attribute("Classes")?.Value == "mono"
                                 && e.Ancestors().Any(a => a.Name.LocalName == "DataTemplate"));

        Assert.Equal("CharacterEllipsis", name.Attribute("TextTrimming")?.Value);
        Assert.Equal("Grid", name.Parent!.Name.LocalName);
    }

    /// <summary>
    /// At 1.3 the wrapped "Logged Data" pushed "Profiles" below a 384 dp landscape screen, and the
    /// rail could not scroll (device check of #877).
    /// </summary>
    [Fact]
    public void LandscapeRail_Scrolls()
    {
        var rail = Assert.Single(XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Views/MobileMainView.axaml"))
            .Descendants(), e => e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value == "RailProfiles");

        Assert.Contains(rail.Ancestors(), a => a.Name.LocalName == "ScrollViewer");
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
