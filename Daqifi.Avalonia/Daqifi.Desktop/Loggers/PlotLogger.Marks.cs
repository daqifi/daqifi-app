namespace Daqifi.Desktop.Logger;

// Downstream-only: no upstream counterpart.
public partial class PlotLogger
{
    /// <summary>Draws a marker of the recording on the live plot. A clear of the plot takes it away.</summary>
    internal void AddMark(SessionMark mark)
    {
        lock (PlotModel.SyncRoot)
        {
            if (FirstTime is not { } first) { return; }
            PlotModel.Annotations.Add(PlotModelFactory.CreateMark((mark.Ticks - first.Ticks) / (double)TimeSpan.TicksPerMillisecond, mark.Name));
            PlotModel.InvalidatePlot(false);
        }
    }
}
