using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The alarms that the user has not closed.</summary>
public partial class AlarmNotices : UserControl
{
    /// <summary>About three notices.</summary>
    private const double Highest = 156;

    public static readonly StyledProperty<double> GraphHeightProperty =
        AvaloniaProperty.Register<AlarmNotices, double>(nameof(GraphHeight), double.PositiveInfinity);

    static AlarmNotices() => AffectsMeasure<AlarmNotices>(GraphHeightProperty);

    public AlarmNotices()
    {
        InitializeComponent();
        // The list can change in a scroller that keeps its height, for example with another text size.
        List.SizeChanged += (_, _) => InvalidateMeasure();
        // The newest is the first. The user can have scrolled down to an old one, and must see a new alarm.
        List.ItemsView.CollectionChanged += (_, change) =>
        {
            if (change.Action == NotifyCollectionChangedAction.Add) { Scroller.ScrollToHome(); }
        };
    }

    /// <summary>The height of the graph below the notices. The phone sets it: the page there scrolls, so the layout gives no height.</summary>
    public double GraphHeight
    {
        get => GetValue(GraphHeightProperty);
        set => SetValue(GraphHeightProperty, value);
    }

    /// <summary>A third of the graph, because the user must still see the trace on a phone on its side. But always one whole notice, the newest.</summary>
    /// <param name="graph">The height of the graph, or infinity when nobody set it.</param>
    /// <param name="notice">The height of one notice.</param>
    internal static double HeightFor(double graph, double notice) => Math.Max(notice, Math.Min(Highest, graph / 3));

    protected override Size MeasureOverride(Size availableSize)
    {
        // The first time for the height of a notice, which follows the text size of the system.
        base.MeasureOverride(availableSize);
        var notice = List.ContainerFromIndex(0)?.DesiredSize.Height ?? 0;
        return base.MeasureOverride(availableSize.WithHeight(Math.Min(availableSize.Height, HeightFor(GraphHeight, notice))));
    }
}
