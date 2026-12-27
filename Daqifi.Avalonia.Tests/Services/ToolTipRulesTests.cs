using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Daqifi.Avalonia.Services;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>
/// The parts of the tooltip rules (#1460) that need no window. Where a tooltip opens on the real
/// panes, and what a click gets then, is checked by ToolTipsClearOfPointer.cs in the capture tool.
/// </summary>
public class ToolTipRulesTests
{
    [Fact]
    public void Each_control_gets_the_placement_rule_when_its_tooltip_opens()
    {
        ToolTipRules.Apply();
        ToolTipRules.Apply();

        foreach (var control in new Control[] { new Button(), new TextBlock(), new Border(), new Grid() })
        {
            control.RaiseEvent(new CancelRoutedEventArgs(ToolTip.ToolTipOpeningEvent));

            Assert.Equal(PlacementMode.Custom, ToolTip.GetPlacement(control));
            Assert.NotNull(ToolTip.GetCustomPopupPlacementCallback(control));
        }
    }

    [Fact]
    public void The_popup_of_a_tooltip_lets_the_pointer_through_and_other_popups_do_not()
    {
        ToolTipRules.Apply();

        Assert.False(new Popup { Child = new ToolTip() }.IsHitTestVisible);
        Assert.True(new Popup { Child = new Border() }.IsHitTestVisible);
    }

    /// <summary>
    /// A control in a tooltip would not get the click, so each tooltip is text: the attribute, never
    /// an element.
    /// </summary>
    [Fact]
    public void No_view_puts_controls_in_a_tooltip()
    {
        var root = Path.Combine(BindingFacts.RepoRoot(), "Daqifi.Avalonia");
        var views = Directory.EnumerateFiles(root, "*.axaml", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .Select(f => (File: Path.GetRelativePath(root, f), Text: File.ReadAllText(f)))
            .ToList();

        Assert.Contains(views, v => v.Text.Contains("ToolTip.Tip=", StringComparison.Ordinal));
        Assert.Empty(views.Where(v => Regex.IsMatch(v.Text, @"<(\w+:)?ToolTip\b")).Select(v => v.File));
    }
}
