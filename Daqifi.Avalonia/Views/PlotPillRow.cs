using System;
using Avalonia;
using Avalonia.Controls;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// The buttons under the live trace of the phone. The last child has REC, LIVE and the recording result, and
/// always gets the width that it needs. The children before it are the tools: one shows only when there is
/// room for it too, the last tool first. A small pop-up window has room for none, a phone for all.
/// </summary>
/// <remarks>
/// A tool that does not fit is not visible, so that a screen reader and the Tab key do not stop on it. Its
/// width is a constant, because a control that is not visible has none to measure.
/// </remarks>
public sealed class PlotPillRow : Panel
{
    /// <summary>The width of a tool: a target of 44 px and the gap after it.</summary>
    internal const double ToolWidth = 50;

    /// <summary>For a tool that must not go, because it is the way back: the button of a spectrum that is open.</summary>
    public static readonly AttachedProperty<bool> IsKeptProperty =
        AvaloniaProperty.RegisterAttached<PlotPillRow, Control, bool>("IsKept");

    /// <summary>
    /// What the last child shows now. A change makes the row look at the room again. The child cannot tell the
    /// row: in a narrow window it has more in it and the same width, so its parent is not measured again.
    /// </summary>
    public static readonly StyledProperty<string?> ContentsProperty =
        AvaloniaProperty.Register<PlotPillRow, string?>(nameof(Contents));

    static PlotPillRow()
    {
        AffectsParentMeasure<PlotPillRow>(IsKeptProperty);
        AffectsMeasure<PlotPillRow>(ContentsProperty);
    }

    public string? Contents
    {
        get => GetValue(ContentsProperty);
        set => SetValue(ContentsProperty, value);
    }

    public static bool GetIsKept(Control control) => control.GetValue(IsKeptProperty);

    public static void SetIsKept(Control control, bool value) => control.SetValue(IsKeptProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) { return default; }
        var rest = Children[^1];
        rest.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        var left = availableSize.Width - rest.DesiredSize.Width;
        var (tools, height) = (0.0, 0.0);
        for (var i = Children.Count - 2; i >= 0; i--)
        {
            var tool = Children[i];
            var isShown = GetIsKept(tool) || left >= ToolWidth;
            tool.IsVisible = isShown;
            tool.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            if (!isShown) { continue; }
            left -= ToolWidth;
            tools += tool.DesiredSize.Width;
            height = Math.Max(height, tool.DesiredSize.Height);
        }

        // With the real width: the parts in it shorten their text when that is less.
        rest.Measure(new Size(Math.Max(0, availableSize.Width - tools), availableSize.Height));
        return new Size(tools + rest.DesiredSize.Width, Math.Max(height, rest.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0.0;
        for (var i = 0; i < Children.Count; i++)
        {
            var width = i == Children.Count - 1 ? Math.Max(0, finalSize.Width - x) : Children[i].DesiredSize.Width;
            Children[i].Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }

        return finalSize;
    }
}
