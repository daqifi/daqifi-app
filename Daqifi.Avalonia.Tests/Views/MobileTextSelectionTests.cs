using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The phone views use no <c>SelectableTextBlock</c> (#1175).
///
/// <para>
/// In Avalonia 12.2.1 a <c>SelectableTextBlock</c> has one pointer path for the mouse and for touch:
/// a left press (a touch is a left press) sets the selection at the finger, captures the pointer and
/// marks the press handled, and each move extends the selection. Inside a <c>ScrollViewer</c> a
/// swipe then selects text until the scroll gesture takes the pointer, so on the Galaxy A16 a fast
/// swipe on the open-source licenses page left blue selected text and scrolled less than the
/// swipe. The control also gives touch no way to copy: it has no long-press selection or handles,
/// and the next press resets the selection that a Copy command would copy.
/// </para>
///
/// <para>
/// This is a markup rule, by parse and not by text search, so that a comment cannot hide an
/// element. It covers every view in <c>Daqifi.Avalonia/Views</c>, which holds only the phone views
/// (the desktop views are in <c>Daqifi.Desktop/View</c>), so a new phone view is in scope without
/// an edit here. A style selector that names the type counts too, because a style for it means that
/// the control is in use.
/// </para>
/// </summary>
public class MobileTextSelectionTests
{
    private const string MobileViewsDirectory = "Daqifi.Avalonia/Views";

    public static TheoryData<string> MobileViews()
    {
        var root = BindingFacts.RepoRoot();
        var views = new TheoryData<string>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(root, MobileViewsDirectory), "*.axaml", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            views.Add(Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'));
        }
        return views;
    }

    [Fact]
    public void The_scan_finds_the_phone_views()
    {
        var views = MobileViews().Select(row => (string)row[0]).ToList();

        Assert.Contains("Daqifi.Avalonia/Views/MobileMainView.axaml", views);
        Assert.Contains("Daqifi.Avalonia/Views/Mobile/DeviceMobileView.axaml", views);
    }

    [Theory]
    [MemberData(nameof(MobileViews))]
    public void A_phone_view_has_no_SelectableTextBlock(string view)
    {
        var root = XDocument.Parse(BindingFacts.Source(view), LoadOptions.SetLineInfo).Root!;

        var uses = root.DescendantsAndSelf()
            .Where(e => e.Name.LocalName == "SelectableTextBlock"
                        || (e.Name.LocalName == "Style" && ((string?)e.Attribute("Selector") ?? "").Contains("SelectableTextBlock", StringComparison.Ordinal)))
            .Select(e => $"line {((System.Xml.IXmlLineInfo)e).LineNumber}")
            .ToList();

        Assert.True(uses.Count == 0,
            $"{view} uses SelectableTextBlock at {string.Join(", ", uses)}. On touch it selects text on a drag in place of scrolling (#1175); use a TextBlock.");
    }
}
