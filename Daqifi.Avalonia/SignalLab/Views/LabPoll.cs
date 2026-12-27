using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Daqifi.SignalLab.Views;

/// <summary>Looks for a new result of the lab while a view shows, and does nothing while it does not.</summary>
internal static class LabPoll
{
    /// <summary>The time between two looks. The worker makes at most 20 frames in a second.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(33);

    /// <summary>Calls <see cref="SignalLabViewModel.Refresh"/> of the view model of <paramref name="view"/> while it is on the screen.</summary>
    public static void Attach(Control view)
    {
        var timer = new DispatcherTimer(Interval, DispatcherPriority.Background, (_, _) =>
        {
            // A view under a hidden parent is still visible by its own property.
            if (view.IsEffectivelyVisible) { (view.DataContext as SignalLabViewModel)?.Refresh(); }
        });
        timer.Stop();
        view.AttachedToVisualTree += (_, _) => Update();
        view.DetachedFromVisualTree += (_, _) => timer.Stop();
        view.PropertyChanged += (_, change) => { if (change.Property == Visual.IsVisibleProperty) { Update(); } };

        void Update()
        {
            if (view.IsVisible && TopLevel.GetTopLevel(view) is not null) { timer.Start(); }
            else { timer.Stop(); }
        }
    }
}
