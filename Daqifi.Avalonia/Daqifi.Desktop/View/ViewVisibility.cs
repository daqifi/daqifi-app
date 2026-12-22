using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Daqifi.Desktop.View;

/// <summary>
/// Tells a view's view model whether the user can see the view. A file list that went stale while
/// hidden is then refreshed when it comes back into view (#780), and the session viewer of the
/// phone stops its read of the samples when the user leaves it (#1392).
/// </summary>
/// <remarks>
/// Both heads hide a view in two ways: by detaching it (the desktop nav <c>TabControl</c> builds
/// only the selected tab, the phone shell has one page at a time) and by setting <c>IsVisible</c>
/// on it or on an ancestor (the DEVICE LOGS segment on desktop, the Storage pivot and the shell's
/// Live Graph tab on mobile). So "visible" is attached AND effectively visible.
/// <para>
/// Avalonia raises no public event when <c>IsEffectivelyVisible</c> changes, so while the view is
/// attached this watches <c>IsVisible</c> on the view and its ancestors, and reads the effective
/// value once that change has settled (posted, so the visual tree has updated it first).
/// </para>
/// </remarks>
internal sealed class ViewVisibility<TViewModel> where TViewModel : class
{
    private readonly Control _view;
    private readonly Action<TViewModel, bool> _report;
    private bool _attached;
    private IDisposable? _visibilityWatch;
    private TViewModel? _reportedTo;

    private ViewVisibility(Control view, Action<TViewModel, bool> report)
    {
        _view = view;
        _report = report;
        view.AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            _visibilityWatch ??= Visual.IsVisibleProperty.Changed.AddClassHandler<Visual>(OnIsVisibleChanged);
            Report();
        };
        view.DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            _visibilityWatch?.Dispose();
            _visibilityWatch = null;
            Report();
        };
        view.DataContextChanged += (_, _) => Report();
    }

    private void OnIsVisibleChanged(Visual visual, AvaloniaPropertyChangedEventArgs e)
    {
        if (ReferenceEquals(visual, _view) || visual.IsVisualAncestorOf(_view))
        {
            Dispatcher.UIThread.Post(Report);
        }
    }

    /// <summary>Starts reporting <paramref name="view"/>'s visibility to its data context.</summary>
    public static void Track(Control view, Action<TViewModel, bool> report) =>
        _ = new ViewVisibility<TViewModel>(view, report);

    private void Report()
    {
        var vm = _view.DataContext as TViewModel;
        if (!ReferenceEquals(vm, _reportedTo))
        {
            // A view model this view no longer shows is no longer visible through it.
            if (_reportedTo is not null) { _report(_reportedTo, false); }
            _reportedTo = vm;
        }

        if (vm is not null) { _report(vm, _attached && _view.IsEffectivelyVisible); }
    }
}
