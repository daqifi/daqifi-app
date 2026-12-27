using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Daqifi.SignalLab.Views;

/// <summary>The numbers of two cursors.</summary>
public partial class CursorStrip : UserControl
{
    private const double RowHeight = 18;
    private const int MostRows = 6;

    /// <summary>In a wider table the eye loses the row.</summary>
    private const double WidestTable = 900;

    /// <summary>The space at both sides and of the scroll bar.</summary>
    private const double SideSpace = 44;

    private Layoutable? _host;

    public CursorStrip() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _host = Parent as Layoutable;
        if (_host is null) { return; }
        _host.PropertyChanged += OnHostChanged;
        FitRows();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_host is not null) { _host.PropertyChanged -= OnHostChanged; }
        _host = null;
    }

    private void OnHostChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty) { FitRows(); }
    }

    /// <summary>In a small window the plot keeps its place, and the rows scroll.</summary>
    private void FitRows()
    {
        var rows = Math.Clamp((int)(((_host?.Bounds.Height ?? 0) * 0.35 - 50) / RowHeight), 1, MostRows);
        RowsScroll.MaxHeight = rows * RowHeight;
        Titles.Width = Table.Width = Math.Clamp((_host?.Bounds.Width ?? 0) - SideSpace, 0, WidestTable);
    }
}
