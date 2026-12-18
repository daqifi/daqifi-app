using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards what makes <c>ErrorDialog.axaml</c>'s one binding the XAML compiler's business rather than
/// nobody's (issue #327). The compiler owns the member name; what it cannot see is the declarations
/// being dropped, or an escape hatch reopened beneath them.
/// </summary>
public class ErrorDialogBindingTests
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/View/ErrorDialog.axaml";

    /// <summary>
    /// Delete <c>x:CompileBindings</c> and the binding goes back on reflection with every head still
    /// green: <c>x:DataType</c> alone changes nothing while <c>AvaloniaUseCompiledBindingsByDefault</c>
    /// is <c>false</c> (#326). Parsed, not searched: the comment in the view names both attributes.
    /// </summary>
    [Theory]
    [InlineData("DataType", "vm:ErrorDialogViewModel")]
    [InlineData("CompileBindings", "True")]
    public void The_dialog_declares_its_data_type(string attribute, string value) =>
        BindingFacts.AssertRootDeclares(View, attribute, value);

    [Fact]
    public void The_view_opens_no_escape_hatch() => BindingFacts.AssertNoEscapeHatch(View);

    /// <summary>
    /// Issue #1122: the error dialog's button said "Ok", and every other dialog in the app says "OK".
    /// The check reads every view, so a new dialog with "Ok" fails here too. Parsed, not searched, so
    /// that only a button caption counts.
    /// </summary>
    [Fact]
    public void Every_OK_button_says_OK()
    {
        var root = BindingFacts.RepoRoot();
        var offenders = new List<string>();
        var okButtons = 0;

        foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "Daqifi.Avalonia"), "*.axaml", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var button in XDocument.Parse(File.ReadAllText(path)).Descendants().Where(e => e.Name.LocalName == "Button"))
            {
                var content = button.Attribute("Content")?.Value;
                if (!string.Equals(content, "OK", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                okButtons++;
                if (content != "OK")
                {
                    offenders.Add($"{relative}: Content=\"{content}\"");
                }
            }
        }

        // Positive control: the error, success, duplicate-device, message and firmware dialogs.
        Assert.True(okButtons >= 5, $"Found only {okButtons} OK buttons; the scan did not read the views.");
        Assert.Empty(offenders);
    }
}
