using System.Xml.Linq;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards what makes <c>ExportDialog.axaml</c>'s 22 bindings the XAML compiler's business rather than
/// nobody's (issue #327), and the three things compiled bindings still cannot see in this dialog.
///
/// <para>
/// The dialog declared neither <c>x:DataType</c> nor <c>x:CompileBindings</c>, and
/// <c>Daqifi.Avalonia.csproj</c> sets <c>AvaloniaUseCompiledBindingsByDefault</c> to <c>false</c>, so
/// every binding on it resolved by reflection at run time. Measured on <c>origin/main</c> in a
/// <b>single</b> build carrying two defects at once: a bogus CLR property on the progress bar was
/// <c>AVLN2000 … ZzzBogusPropertyControl on … ProgressBar</c> naming this file and its line — which is
/// what proves the file was compiled at all — while <c>{Binding}</c> at a member that does not exist,
/// in the same file and the same compilation, produced no diagnostic whatsoever. One build, one
/// failure, one silence, so neither half can be a stale incremental result of the other.
/// </para>
///
/// <para>
/// On this branch four deliberate typos, each applied <b>alone</b> and covering the four binding
/// shapes in the file — a plain <c>Text</c> path, a negated <c>IsVisible</c>, a <c>Command</c>, and a
/// path carrying the <c>StringFormat={}</c> escape — are each a single <c>AVLN2000</c> against
/// <c>Daqifi.Desktop.ViewModels.ExportDialogViewModel</c>. Member names are therefore not asserted
/// here: the compiler owns all 22 at once.
/// </para>
///
/// <para>
/// The view contains <b>no</b> <c>DataTemplate</c>, so it has exactly one binding scope and there is
/// nothing to declare per-template, nor any template scope for this class to pin.
/// </para>
/// </summary>
public class ExportDialogBindingTests
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/View/ExportDialog.axaml";

    /// <summary>The XAML language namespace, where <c>x:DataType</c> and friends live.</summary>
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XElement Root() =>
        XDocument.Parse(BindingFacts.Source(View)).Root
        ?? throw new InvalidOperationException($"{View} has no root element.");

    /// <summary>
    /// Gap 1: nothing else in the build notices either declaration being dropped. Delete
    /// <c>x:CompileBindings</c> and all 22 bindings go back on reflection while desktop, iOS and every
    /// other test in this assembly stay green — <c>x:DataType</c> alone buys IntelliSense and nothing
    /// else when <c>AvaloniaUseCompiledBindingsByDefault</c> is <c>false</c>, which is the trap #326
    /// was filed for.
    ///
    /// <para>
    /// Asserted by <b>parsing</b> the root element rather than by searching the file, and this view is
    /// its own counter-example to the substring form: the comment added beside the declarations spells
    /// out both literals, so an <c>Assert.Contains</c> over the raw markup passes with the real
    /// attributes deleted from the tag (Qodo round 2 on PR #325).
    /// </para>
    ///
    /// <para>
    /// Only the <c>CompileBindings</c> half is load-bearing on its own: deleting <c>x:DataType</c> is
    /// already an <c>AVLN2000</c>, because <c>x:CompileBindings="True"</c> with no scope to compile
    /// against cannot go quiet. The <c>DataType</c> row is here because it pins the <i>value</i>, not
    /// the presence, and the value is what the next test depends on.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData("DataType", "vm:ExportDialogViewModel")]
    [InlineData("CompileBindings", "True")]
    public void The_dialog_declares_its_data_type(string attribute, string value)
    {
        var actual = Root().Attribute(Xaml + attribute)?.Value;

        Assert.True(
            actual is not null,
            $"{View}: the root element declares no x:{attribute}. A copy of the literal elsewhere in "
            + "the file — the comment that explains it, say — does not enable compiled bindings.");
        Assert.Equal(value, actual);
    }

    /// <summary>
    /// Gap 2, and the one compiled bindings cannot close: <c>x:DataType</c> is a <i>claim</i>, and the
    /// compiler checks the 22 bindings against the claim rather than against the object the dialog
    /// will actually meet. Point it at a type that happens to expose the same member names and every
    /// binding still compiles while the dialog renders blank — the failure #327 exists to remove,
    /// arriving one level up.
    ///
    /// <para>
    /// The dialog is handed its view model through <c>IDialogService.ShowDialogAsync&lt;T&gt;</c>,
    /// whose view-model parameter is typed <c>object</c>, so nothing in the type system closes this.
    /// The guard lives in <see cref="BindingFacts.AssertDialogIsHandedItsDeclaredViewModel"/>, shared
    /// with <c>FirmwareDialog</c> since issue #327's next view rather than copied a second time.
    /// </para>
    /// </summary>
    [Fact]
    public void The_declared_scope_is_the_view_model_the_dialog_is_actually_handed() =>
        BindingFacts.AssertDialogIsHandedItsDeclaredViewModel(View, typeof(ExportDialogViewModel));

    /// <summary>
    /// Gap 3: compiled bindings type-check the <i>path</i>, never the target, so which property a
    /// binding feeds is still nobody's business. This pins the coupling in the dialog where getting it
    /// wrong is invisible to the compiler and nearly invisible on screen.
    ///
    /// <para>
    /// The dialog is three full-size panels stacked in one <c>Grid</c> cell — configure, exporting,
    /// result — and only <c>IsVisible</c> keeps two of the three off the screen. They are mutually
    /// exclusive in the view model (<c>IsConfiguring</c> is <c>!IsExporting &amp;&amp;
    /// !IsExportComplete</c>), so the markup is the <i>only</i> place that can get this wrong, and the
    /// failure direction is the bad one: a binding that does not resolve leaves its target at the
    /// property default, and <c>IsVisible</c> defaults to <c>true</c>. A panel that loses its gate
    /// does not disappear — it draws on top of the one that should be showing.
    /// </para>
    ///
    /// <para>
    /// Collected as the gated children of the layout root and compared as a set: the three are
    /// siblings in one cell and their order in the markup is not what selects them.
    /// </para>
    /// </summary>
    [Fact]
    public void Each_of_the_three_states_is_gated_by_its_own_flag()
    {
        var layout = Root().Elements().Single(element => element.Name.LocalName == "Grid");

        var gates = layout.Elements()
            .Select(element => element.Attribute("IsVisible")?.Value)
            .Where(value => value is not null)
            .ToList();

        Assert.True(
            gates.Count == layout.Elements().Count(),
            $"{View}: {layout.Elements().Count() - gates.Count} of the layout root's "
            + $"{layout.Elements().Count()} panels carry no IsVisible. All of them share one Grid "
            + "cell, and an ungated panel draws over whichever state is supposed to be on screen.");

        Assert.Equal(
            new HashSet<string>
            {
                $"{{Binding {nameof(ExportDialogViewModel.IsConfiguring)}}}",
                $"{{Binding {nameof(ExportDialogViewModel.IsExporting)}}}",
                $"{{Binding {nameof(ExportDialogViewModel.IsExportComplete)}}}",
            },
            gates.ToHashSet()!);
    }

    /// <summary>
    /// Gap 3, continued, on the fork inside the result panel. Success and failure share one panel and
    /// differ only by which controls are shown: a green tick and <b>Open Folder</b>, or a red alert
    /// and <b>Try Again</b>. Every one of those four is gated by <c>ExportSucceeded</c> or its
    /// negation, and swapping a pair compiles perfectly — the path is the same member either way.
    ///
    /// <para>
    /// That is not cosmetic. <b>Open Folder</b> on a failed export opens the folder the export could
    /// not write, and offering <b>Try Again</b> after a successful one invites a second export over
    /// the first. Issue #312's whole subject was this dialog claiming success it had not earned; this
    /// keeps the claim and the affordance pointing the same way.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData("Open folder", false)]
    [InlineData("Try again", true)]
    public void The_result_buttons_follow_the_result(string content, bool shownOnFailure)
    {
        var button = Root().Descendants()
            .Single(element => element.Name.LocalName == "Button"
                               && element.Attribute("Content")?.Value == content);

        var expected = shownOnFailure
            ? $"{{Binding !{nameof(ExportDialogViewModel.ExportSucceeded)}}}"
            : $"{{Binding {nameof(ExportDialogViewModel.ExportSucceeded)}}}";

        Assert.Equal(expected, button.Attribute("IsVisible")?.Value);
    }

    /// <summary>
    /// And the same fork on the two icons, keyed by the glyph rather than by document order, so
    /// reordering the panel cannot quietly satisfy this.
    /// </summary>
    [Theory]
    [InlineData("mdi-check-circle-outline", false)]
    [InlineData("mdi-alert-circle-outline", true)]
    public void The_result_icons_follow_the_result(string glyph, bool shownOnFailure)
    {
        var icon = Root().Descendants()
            .Single(element => element.Name.LocalName == "Icon"
                               && element.Attribute("Value")?.Value == glyph);

        var expected = shownOnFailure
            ? $"{{Binding !{nameof(ExportDialogViewModel.ExportSucceeded)}}}"
            : $"{{Binding {nameof(ExportDialogViewModel.ExportSucceeded)}}}";

        Assert.Equal(expected, icon.Attribute("IsVisible")?.Value);
    }

    /// <summary>
    /// The same kind of fork in the exporting panel (#1248): "Preparing…" and a moving bar until the
    /// exporter's first report, then the percentage. A swapped pair compiles, and shows "0%" while
    /// the export prepares, which is what looked like a hang.
    /// </summary>
    [Fact]
    public void The_exporting_panel_says_preparing_until_the_first_report()
    {
        var preparing = $"{{Binding {nameof(ExportDialogViewModel.IsPreparingExport)}}}";
        var texts = Root().Descendants().Where(element => element.Name.LocalName == "TextBlock").ToList();

        Assert.Equal(preparing, texts.Single(t => t.Attribute("Text")?.Value == "Preparing…").Attribute("IsVisible")?.Value);
        Assert.Equal(
            $"{{Binding !{nameof(ExportDialogViewModel.IsPreparingExport)}}}",
            texts.Single(t => t.Attribute("Text")?.Value?.Contains(nameof(ExportDialogViewModel.ExportProgress)) == true)
                .Attribute("IsVisible")?.Value);
        Assert.Equal(
            preparing,
            Root().Descendants().Single(element => element.Name.LocalName == "ProgressBar").Attribute("IsIndeterminate")?.Value);
    }

    /// <summary>
    /// Gap 4: the two escape hatches that would let this view read as protected while checking
    /// nothing — <c>x:CompileBindings="False"</c> on a subtree, and <c>{ReflectionBinding}</c> on an
    /// individual binding. Either one puts part of the file back on reflection with the root
    /// declaration still in place and the build still green, so the count in the PR body and the guard
    /// above would both be measuring less than they claim.
    ///
    /// <para>
    /// Both halves work on the <b>parsed</b> markup, never on the raw text, and this is the same
    /// lesson as Qodo round 2 on PR #325 applied to the hatches instead of the declarations. A
    /// substring search for <c>x:CompileBindings="False"</c> is wrong in both directions: XML permits
    /// <c>x:CompileBindings = 'False'</c>, and single quotes and whitespace around the <c>=</c> do not
    /// change what the attribute means — so the hatch could be opened with the guard still green — and
    /// a comment explaining the hatch would fail the guard while the file was entirely clean.
    /// </para>
    ///
    /// <para>
    /// There are none today; this is here so that adding one has to be deliberate and explained rather
    /// than quietly absorbed. If a binding genuinely cannot be expressed, narrow the opt-out to that
    /// binding and say why in the markup — then update the helper to allow exactly it.
    /// </para>
    ///
    /// <para>
    /// Extracted to <see cref="BindingFacts.AssertNoEscapeHatch"/> by issue #374, which found the
    /// unfixed, substring copy of this guard still on <c>MainWindow</c>. The version that lived here
    /// classified with <c>bool.TryParse</c>, which returns false on a value it cannot read and so
    /// <b>skipped</b> the element rather than flagging it; the shared one treats anything but
    /// <c>True</c> as an opt-out.
    /// </para>
    /// </summary>
    [Fact]
    public void The_view_opens_no_escape_hatch() => BindingFacts.AssertNoEscapeHatch(View);

    /// <summary>#1277: with no name, a screen reader says only "edit" for each box.</summary>
    [Fact]
    public void Each_text_box_has_a_screen_reader_name()
    {
        var boxes = Root().Descendants().Where(e => e.Name.LocalName == "TextBox");

        Assert.Equal(
            ["Export location", "Samples per average"],
            boxes.Select(box => (string?)box.Attribute("AutomationProperties.Name")));
    }
}
