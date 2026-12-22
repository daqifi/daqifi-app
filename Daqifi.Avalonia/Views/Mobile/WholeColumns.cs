using System;
using Avalonia;
using Avalonia.Controls;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// Makes its child as wide as a whole number of columns, up to the full row. In a
/// <see cref="WrapPanel"/> the items are then in straight columns, and an item that needs more
/// space, such as a channel with a long custom name, takes more than one column (#1289).
/// </summary>
public sealed class WholeColumns : Decorator
{
    public static readonly StyledProperty<double> ColumnWidthProperty =
        AvaloniaProperty.Register<WholeColumns, double>(nameof(ColumnWidth), 1);

    static WholeColumns() => AffectsMeasure<WholeColumns>(ColumnWidthProperty);

    public double ColumnWidth
    {
        get => GetValue(ColumnWidthProperty);
        set => SetValue(ColumnWidthProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // The child wraps at the last whole column, which is the width that it gets.
        var row = Math.Max(1, Math.Floor(availableSize.Width / ColumnWidth)) * ColumnWidth;
        var child = base.MeasureOverride(availableSize.WithWidth(row));
        return child.WithWidth(Math.Min(row, Math.Ceiling(child.Width / ColumnWidth) * ColumnWidth));
    }
}
