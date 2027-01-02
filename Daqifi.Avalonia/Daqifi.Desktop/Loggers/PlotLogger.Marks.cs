using OxyPlot.Annotations;

namespace Daqifi.Desktop.Logger;

// Downstream-only: no upstream counterpart.
public partial class PlotLogger
{
    /// <summary>Draws a marker of the recording on the live plot. A clear of the plot takes it away.
    /// So does the next marker once no sample of its time is left: each marker costs time on every redraw.</summary>
    internal void AddMark(SessionMark mark)
    {
        lock (PlotModel.SyncRoot)
        {
            if (FirstTime is not { } first) { return; }
            if (!_isPaused) { DropMarksBeforeTheOldestSample(); }
            PlotModel.Annotations.Add(PlotModelFactory.CreateMark((mark.Ticks - first.Ticks) / (double)TimeSpan.TicksPerMillisecond, mark.Name));
            PlotModel.InvalidatePlot(false);
        }
    }
    private void DropMarksBeforeTheOldestSample()
    {
        // A gap in the line has no X (NaN).
        var starts = LoggedPoints.Values.Select(points => points.Find(point => !double.IsNaN(point.X))).Where(point => point.IsDefined()).ToList();
        if (starts.Count == 0) { return; }
        var oldest = starts.Min(point => point.X);
        foreach (var old in PlotModel.Annotations.OfType<LineAnnotation>().Where(mark => mark.X < oldest).ToList()) { PlotModel.Annotations.Remove(old); }
    }
}
