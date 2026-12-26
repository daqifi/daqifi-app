using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Daqifi.Desktop.Converters;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards issue #1216: every button label is shown in capitals, on the desktop and on the phone.
///
/// <para>
/// The views used three styles. The desktop panes said "EXPORT ALL", the phone said "Export all",
/// and the desktop dialogs said "Try Again". The rule is now in one place: the pill themes and the
/// dialog button themes pass a string label through <c>UpperCaseConverter</c>, which shows it in
/// capitals. A view keeps the label in sentence case, so a screen reader gets words.
/// </para>
///
/// <para>
/// This test reads every view and finds what each button shows. A literal <c>Content</c> on a button
/// whose theme passes its content through the converter shows in capitals. Any other
/// literal label, and the literal text of a <c>TextBlock</c> inside a button, must already be in
/// capitals. Navigation tabs, list rows and links are not action buttons, and are left out by name.
/// </para>
/// </summary>
public class ButtonLabelCaseTests
{
    private const string CAPS_CONVERTER = "UpperCaseConverter";

    /// <summary>
    /// Buttons that look like a nav tab, a list row or a link. Their text is a title or a name, not a
    /// command, so it keeps its own case. Matched on the button's <c>Classes</c>.
    /// </summary>
    private static readonly HashSet<string> NonActionClasses = ["nav", "rail", "aboutRow"];

    /// <summary>
    /// Text-only link buttons: an underline-free accent word in a notification, not a command button.
    /// </summary>
    private static readonly HashSet<string> LinkLabels = ["Click here", "Learn more"];

    /// <summary>
    /// Sentences, not commands: the Live Graph's paused notice (two texts) is a status line that also takes a
    /// click, so it reads as a sentence.
    /// </summary>
    private static readonly HashSet<string> StatusTexts = ["Paused", "— click to follow live"];

    /// <summary>
    /// The one command label left in sentence case. The phone's device bar puts Disconnect beside the
    /// device's name and address, and "DISCONNECT" is wide enough that the address at 384 dp ends in
    /// an ellipsis (#1020; AvaloniaCapture's device-bar-names-fit check).
    /// </summary>
    private static readonly HashSet<string> NarrowSpaceLabels = ["Disconnect"];

    [Fact]
    public void Every_button_label_shows_in_capitals()
    {
        var root = BindingFacts.RepoRoot();
        var documents = Directory.EnumerateFiles(Path.Combine(root, "Daqifi.Avalonia"), "*.axaml", SearchOption.AllDirectories)
            .Select(path => (Relative: Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), Path: path))
            .Where(file => !file.Relative.Contains("/obj/", StringComparison.Ordinal)
                           && !file.Relative.Contains("/bin/", StringComparison.Ordinal))
            .Select(file => (file.Relative, Document: XDocument.Parse(File.ReadAllText(file.Path), LoadOptions.SetLineInfo)))
            .ToList();

        // The application's themes, from the shared dictionaries that App.axaml merges.
        var appThemes = CapsThemes(
            documents.Where(d => d.Relative.Contains("/Resources/", StringComparison.Ordinal)).SelectMany(d => Themes(d.Document)),
            new Dictionary<string, bool>());
        foreach (var key in new[] { "PillButton", "AccentPillButton", "DangerPillButton", "DarkPrimaryButton", "DarkSecondaryButton" })
        {
            Assert.True(appThemes.TryGetValue(key, out var shown) && shown, $"{key} does not show its label in capitals.");
        }

        var offenders = new List<string>();
        var labels = 0;
        foreach (var (relative, document) in documents)
        {
            var capsThemes = CapsThemes(Themes(document), appThemes);
            foreach (var button in document.Descendants().Where(e => e.Name.LocalName == "Button"))
            {
                var classes = (button.Attribute("Classes")?.Value ?? string.Empty)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (classes.Any(NonActionClasses.Contains))
                {
                    continue;
                }

                var line = ((IXmlLineInfo)button).LineNumber;
                var content = button.Attribute("Content")?.Value;
                if (content is not null)
                {
                    if (IsMarkupExtension(content) || LinkLabels.Contains(content))
                    {
                        continue;
                    }

                    labels++;
                    var shown = ShowsInCapitals(button, capsThemes) ? content.ToUpperInvariant() : content;
                    if (HasLowerCase(shown))
                    {
                        offenders.Add($"{relative}:{line} Content=\"{content}\" shows as \"{shown}\"");
                    }

                    continue;
                }

                // Child content: the literal text of each TextBlock that belongs to this button and
                // not to a button nested inside it.
                foreach (var text in button.Descendants()
                             .Where(e => e.Name.LocalName == "TextBlock"
                                         && e.Ancestors().First(a => a.Name.LocalName == "Button") == button
                                         // A flyout is not part of the label: it opens beside the button.
                                         && e.Ancestors().TakeWhile(a => a != button).All(a => a.Name.LocalName != "Button.Flyout")))
                {
                    var value = text.Attribute("Text")?.Value;
                    if (value is null || IsMarkupExtension(value) || StatusTexts.Contains(value)
                        || NarrowSpaceLabels.Contains(value))
                    {
                        continue;
                    }

                    labels++;
                    if (HasLowerCase(value))
                    {
                        offenders.Add($"{relative}:{((IXmlLineInfo)text).LineNumber} TextBlock Text=\"{value}\" in a button");
                    }
                }
            }
        }

        // The desktop panes alone have more than fifty. A walk that finds few has stopped reading
        // the views, and would pass for that reason alone.
        Assert.True(labels >= 100, $"The markup walk found only {labels} literal button labels.");
        Assert.True(offenders.Count == 0,
            "These button labels do not show in capitals (#1216). Give the button a pill or dialog theme, " +
            "or write the label in capitals:" +
            Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    /// <summary>
    /// Section labels are in capitals too. The export and firmware dialogs label their groups through
    /// <c>DarkGroupBox</c>, which said "Export Location" while every drawer said "MODE".
    /// </summary>
    [Fact]
    public void The_dialog_group_box_shows_its_header_in_capitals()
    {
        var theme = XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/Resources/DarkDialog.axaml"))
            .Descendants()
            .Single(e => e.Name.LocalName == "ControlTheme"
                         && e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == "DarkGroupBox"));

        Assert.Contains(theme.Descendants(), e => e.Name.LocalName == "ContentPresenter"
                                                  && e.Attribute("Content")?.Value is { } content
                                                  && content.StartsWith("{TemplateBinding Header,", StringComparison.Ordinal)
                                                  && content.Contains(CAPS_CONVERTER, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Export all", "EXPORT ALL")]
    [InlineData("‹  Back to channels", "‹  BACK TO CHANNELS")]
    [InlineData("×", "×")]
    [InlineData("Cancel upload", "CANCEL UPLOAD")]
    public void The_converter_shows_the_label_in_capitals(string label, string expected) =>
        Assert.Equal(expected, UpperCaseConverter.Instance.Convert(label, typeof(object), null, CultureInfo.InvariantCulture));

    /// <summary>
    /// A pill whose content is an icon and a <c>TextBlock</c> must show that content, not its type
    /// name. The converter gives back the same object.
    /// </summary>
    [Fact]
    public void The_converter_passes_other_content_through()
    {
        var content = new object();
        Assert.Same(content, UpperCaseConverter.Instance.Convert(content, typeof(object), null, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Every label is English. A Turkish culture must not turn the "i" of "Import" into a dotted "İ".
    /// </summary>
    [Fact]
    public void The_converter_ignores_the_current_culture() =>
        Assert.Equal("IMPORT", UpperCaseConverter.Instance.Convert("Import", typeof(string), null, new CultureInfo("tr-TR")));

    [Fact]
    public void The_converter_passes_null_through() =>
        Assert.Null(UpperCaseConverter.Instance.Convert(null, typeof(string), null, CultureInfo.InvariantCulture));

    /// <summary>
    /// For every theme key the given themes define, whether a button with that theme shows its content
    /// in capitals: its own template passes the content through the converter, or it has no template
    /// and the theme it is based on does. A key the given themes do not define keeps its value from
    /// <paramref name="outer"/>. A view's own theme hides the application's theme with the same key,
    /// as <c>StaticResource</c> does: the connection dialog has its own <c>AccentPillButton</c>.
    /// </summary>
    private static Dictionary<string, bool> CapsThemes(IEnumerable<XElement> themes, IReadOnlyDictionary<string, bool> outer)
    {
        var defined = new Dictionary<string, XElement>();
        foreach (var theme in themes)
        {
            if (theme.Attributes().FirstOrDefault(a => a.Name.LocalName == "Key")?.Value is { } key)
            {
                defined[key] = theme;
            }
        }

        var result = new Dictionary<string, bool>(outer);
        foreach (var key in defined.Keys)
        {
            result[key] = Resolve(key, []);
        }

        return result;

        bool Resolve(string key, HashSet<string> seen)
        {
            if (!defined.TryGetValue(key, out var theme) || !seen.Add(key))
            {
                return outer.TryGetValue(key, out var shown) && shown;
            }

            var template = theme.Elements().FirstOrDefault(e => e.Name.LocalName == "Setter"
                                                                 && e.Attribute("Property")?.Value == "Template");
            if (template is not null)
            {
                return template.Descendants().Any(e => e.Name.LocalName == "ContentPresenter"
                                                       && e.Attribute("Content")?.Value is { } content
                                                       && content.StartsWith("{TemplateBinding Content,", StringComparison.Ordinal)
                                                       && content.Contains(CAPS_CONVERTER, StringComparison.Ordinal));
            }

            return StaticResourceKey(theme.Attribute("BasedOn")?.Value) is { } basedOn && Resolve(basedOn, seen);
        }
    }

    private static IEnumerable<XElement> Themes(XDocument document) =>
        document.Descendants().Where(e => e.Name.LocalName == "ControlTheme");

    private static bool ShowsInCapitals(XElement button, IReadOnlyDictionary<string, bool> capsThemes) =>
        StaticResourceKey(button.Attribute("Theme")?.Value) is { } theme
        && capsThemes.TryGetValue(theme, out var shown) && shown;

    private static string? StaticResourceKey(string? value) =>
        value is not null && value.StartsWith("{StaticResource ", StringComparison.Ordinal)
            ? value["{StaticResource ".Length..].TrimEnd('}').Trim()
            : null;

    private static bool IsMarkupExtension(string value) => value.StartsWith('{');

    private static bool HasLowerCase(string value) => value.Any(char.IsLower);
}
