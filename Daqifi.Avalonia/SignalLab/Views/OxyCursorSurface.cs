using Avalonia;
using Avalonia.Threading;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Avalonia;

namespace Daqifi.SignalLab.Views;

/// <summary>An OxyPlot plot with a time axis at the bottom.</summary>
internal sealed class OxyCursorSurface : ICursorSurface, IDisposable
{
    private readonly PlotView _view;
    private PlotModel? _model;

    public OxyCursorSurface(PlotView view)
    {
        _view = view;
        view.PropertyChanged += OnViewChanged;
        Listen();
    }

    public event Action? PictureChanged;

    public Rect Area => _model is { PlotArea: var area } && _view.IsEffectivelyVisible
        ? new Rect(area.Left, area.Top, Math.Max(0, area.Width), Math.Max(0, area.Height))
        : default;

    public (double From, double To) Range =>
        _model?.Axes.FirstOrDefault(axis => axis.Key == PlotModelFactory.TIME_AXIS_KEY) is { } axis ? (axis.ActualMinimum, axis.ActualMaximum) : default;

    public void Dispose()
    {
        _view.PropertyChanged -= OnViewChanged;
        StopListening();
    }

    private void OnViewChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == PlotView.ModelProperty) { Listen(); }
        if (e.Property == Visual.BoundsProperty || e.Property == PlotView.ModelProperty) { PictureChanged?.Invoke(); }
    }

    private void Listen()
    {
        StopListening();
        _model = _view.Model;
#pragma warning disable CS0618 // Obsolete in OxyPlot 2.2 but still raised after each update.
        if (_model is not null) { _model.Updated += OnUpdated; }
#pragma warning restore CS0618
    }

    private void StopListening()
    {
#pragma warning disable CS0618
        if (_model is not null) { _model.Updated -= OnUpdated; }
#pragma warning restore CS0618
    }

    private void OnUpdated(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() => PictureChanged?.Invoke(), DispatcherPriority.Background);
}
