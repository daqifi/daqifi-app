using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// Shows the first child that fits the width, or the last child when none does. The stream button
/// uses it for its full label and a one-word label (review of PR #1310): the width that a label
/// needs depends on the text, the text size and the window, so no fixed width is correct.
/// </summary>
/// <remarks>
/// The other children get no size, and not <c>IsVisible</c> false: a change of that during the
/// measure starts a new measure.
/// </remarks>
public sealed class FirstThatFits : Panel
{
    private Control? _shown;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) { child.Measure(new Size(double.PositiveInfinity, availableSize.Height)); }
        _shown = Children.FirstOrDefault(c => c.DesiredSize.Width <= availableSize.Width) ?? Children.LastOrDefault();
        return _shown?.DesiredSize ?? default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
        {
            child.ClipToBounds = true;
            child.Arrange(child == _shown ? new Rect(finalSize) : default);
        }

        return finalSize;
    }
}
