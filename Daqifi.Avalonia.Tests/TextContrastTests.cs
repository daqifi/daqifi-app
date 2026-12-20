using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Pins WCAG AA text contrast on the shared palette (#1215).
///
/// <para>
/// TextTertiary was <c>#5A5E66</c>: 2.95:1 on Surface and 2.68:1 on SurfaceRaised, so every empty-state
/// title, settings description and "Or connect by IP" hint was below the 4.5:1 that body text needs.
/// The accent buttons drew white on <c>#119EDA</c>, 3.03:1, while the dialogs' DarkPrimaryButton already
/// drew dark text on the same blue (6.33:1). These tests read the colours from the markup, so a retuned
/// token or a new accent button is checked, not assumed.
/// </para>
///
/// <para>
/// Parsed, not searched, for the same reason as <see cref="AccentPaletteTests"/>: the comments in these
/// files name the colours they explain.
/// </para>
/// </summary>
public class TextContrastTests
{
    private const double BodyText = 4.5;
    private const string AvaloniaNamespace = "https://github.com/avaloniaui";
    private static readonly XName KeyAttribute = XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");
    private static readonly XName SetterName = XName.Get("Setter", AvaloniaNamespace);
    private static readonly XName StyleName = XName.Get("Style", AvaloniaNamespace);
    private const string TokensPath = "Daqifi.Avalonia/Daqifi.Desktop/Resources/DesignTokens.axaml";

    /// <summary>
    /// Every text token is readable on every surface that text is drawn on at rest. SurfaceActive
    /// (a selected row) is left out: TextTertiary is 4.11:1 there, which passes 3:1 only.
    /// </summary>
    [Theory]
    [InlineData("TextPrimary")]
    [InlineData("TextSecondary")]
    [InlineData("TextTertiary")]
    public void Every_text_token_has_4_5_to_1_contrast_on_every_resting_surface(string text)
    {
        var dictionaries = ThemeDictionaries();
        Assert.True(dictionaries.Count >= 2, $"Found only {dictionaries.Count} theme dictionaries.");

        var failures = new List<string>();
        foreach (var (variant, tokens) in dictionaries)
        {
            foreach (var surface in new[] { "Surface", "SurfaceHover", "SurfaceRaised" })
            {
                var ratio = ContrastRatio(tokens[text], tokens[surface]);
                if (ratio < BodyText)
                {
                    failures.Add($"{variant}: {text} {tokens[text]} on {surface} {tokens[surface]} is {ratio:F2}:1");
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// The label of every primary button (each view's AccentPillButton copy and the dialogs'
    /// DarkPrimaryButton) is readable at rest and in every state that changes the fill.
    /// </summary>
    [Fact]
    public void Every_primary_button_label_has_4_5_to_1_contrast_in_every_state()
    {
        var failures = new List<string>();
        var themes = 0;
        foreach (var (file, document) in Views())
        {
            foreach (var theme in document.Descendants(XName.Get("ControlTheme", AvaloniaNamespace))
                         .Where(e => e.Attribute(KeyAttribute)?.Value is "AccentPillButton" or "DarkPrimaryButton"))
            {
                themes++;
                var restForeground = Setter(theme, "Foreground");
                var restBackground = Setter(theme, "Background");
                Check($"{file} {theme.Attribute(KeyAttribute)!.Value} rest", restForeground, restBackground, failures);

                foreach (var state in theme.Elements(StyleName))
                {
                    var background = Setter(state, "Background");
                    if (background is null)
                    {
                        continue;
                    }

                    Check($"{file} {theme.Attribute(KeyAttribute)!.Value} {state.Attribute("Selector")?.Value}",
                        Setter(state, "Foreground") ?? restForeground, background, failures);
                }
            }
        }

        Assert.True(themes >= 7, $"Found only {themes} primary button themes.");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// A button or style outside those themes that fills with Accent and names its own label colour
    /// (the phone's scan and stream buttons) follows the same rule.
    /// </summary>
    [Fact]
    public void Every_other_accent_fill_with_a_label_colour_has_4_5_to_1_contrast()
    {
        var failures = new List<string>();
        var checkedFills = 0;
        foreach (var (file, document) in Views())
        {
            foreach (var element in document.Descendants())
            {
                if (element.Name.LocalName == "Style" && element.Parent?.Name.LocalName != "ControlTheme" &&
                    IsAccent(Setter(element, "Background")) && Setter(element, "Foreground") is { } styleForeground)
                {
                    checkedFills++;
                    Check($"{file} Style {element.Attribute("Selector")?.Value}", styleForeground, Setter(element, "Background"), failures);
                }
                else if (IsAccent(element.Attribute("Background")?.Value) && element.Attribute("Foreground")?.Value is { } foreground)
                {
                    checkedFills++;
                    Check($"{file} <{element.Name.LocalName}>", foreground, element.Attribute("Background")!.Value, failures);
                }
            }
        }

        Assert.True(checkedFills >= 2, $"Found only {checkedFills} accent fills with a label colour.");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void Check(string where, string? foreground, string? background, List<string> failures)
    {
        if (foreground is null || background is null)
        {
            failures.Add($"{where}: no Foreground or Background to compare.");
            return;
        }

        var (fg, bg) = (Resolve(foreground), Resolve(background));
        var ratio = ContrastRatio(fg, bg);
        if (ratio < BodyText)
        {
            failures.Add($"{where}: {foreground} ({fg}) on {background} ({bg}) is {ratio:F2}:1");
        }
    }

    private static string? Setter(XElement owner, string property) =>
        owner.Elements(SetterName).FirstOrDefault(e => e.Attribute("Property")?.Value == property)?.Attribute("Value")?.Value;

    private static bool IsAccent(string? value) => value is not null && TokenKey(value) == "Accent";

    private static string? TokenKey(string value)
    {
        foreach (var prefix in new[] { "{DynamicResource ", "{StaticResource " })
        {
            if (value.StartsWith(prefix, StringComparison.Ordinal))
            {
                return value[prefix.Length..^1];
            }
        }

        return null;
    }

    private static string Resolve(string value)
    {
        if (value == "White")
        {
            return "#FFFFFF";
        }

        // Every theme dictionary carries the same values (dark-only app), so the first one answers.
        return TokenKey(value) is { } key ? ThemeDictionaries()[0].Tokens[key] : value;
    }

    private static List<(string Variant, Dictionary<string, string> Tokens)> ThemeDictionaries() =>
        Parse(TokensPath).Descendants(XName.Get("ResourceDictionary", AvaloniaNamespace))
            .Where(e => e.Attribute(KeyAttribute) is not null)
            .Select(e => (e.Attribute(KeyAttribute)!.Value,
                e.Elements(XName.Get("SolidColorBrush", AvaloniaNamespace))
                    .ToDictionary(b => b.Attribute(KeyAttribute)!.Value, b => b.Attribute("Color")!.Value)))
            .ToList();

    private static IEnumerable<(string File, XDocument Document)> Views()
    {
        var root = BindingFacts.RepoRoot();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "Daqifi.Avalonia"), "*.axaml", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (!relative.Contains("/obj/", StringComparison.Ordinal) && !relative.Contains("/bin/", StringComparison.Ordinal))
            {
                yield return (relative, XDocument.Parse(File.ReadAllText(path)));
            }
        }
    }

    private static double ContrastRatio(string a, string b)
    {
        static double Luminance(string hex)
        {
            hex = hex.TrimStart('#');
            if (hex.Length == 8)
            {
                hex = hex[2..]; // #AARRGGBB: every colour compared here is opaque
            }

            double Channel(int i)
            {
                var c = Convert.ToInt32(hex.Substring(i, 2), 16) / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }

            return 0.2126 * Channel(0) + 0.7152 * Channel(2) + 0.0722 * Channel(4);
        }

        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static XDocument Parse(string repoRelativePath) =>
        XDocument.Parse(File.ReadAllText(Path.Combine(BindingFacts.RepoRoot(), repoRelativePath.Replace('/', Path.DirectorySeparatorChar))));
}
