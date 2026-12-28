using OxyPlot.Axes;

namespace Daqifi.Desktop.Logger;

// Downstream-only: no upstream counterpart. The markers of the open session.
public partial class DatabaseLogger
{
    private SessionMarksViewModel? _marks;

    public SessionMarksViewModel Marks => _marks ??= new SessionMarksViewModel(ShowInMiddle, () => (TimeAxis.ActualMinimum + TimeAxis.ActualMaximum) / 2, OnMarksChanged);

    private Axis TimeAxis => PlotModel.Axes.First(axis => axis.Key == PlotModelFactory.TIME_AXIS_KEY);

    /// <summary>Takes the markers of the open session, or none. The time at zero of the axis can change while a large session loads.</summary>
    private void LoadMarks()
    {
        var marks = SessionMarks.Read(CurrentSession?.Marks);
        Marks.Load(CurrentSession is null ? null : _firstTime, marks);
        Marks.IsUnsaved = CurrentSession?.HasUnsavedMarks == true;
        DrawMarks();
    }

    private void OnMarksChanged(IReadOnlyList<SessionMark> marks)
    {
        if (CurrentSession is not { } session) { return; }
        _ = SaveMarksAsync(session, marks);
        DrawMarks();
        PlotModel.InvalidatePlot(false);
    }

    private async Task SaveMarksAsync(LoggingSession session, IReadOnlyList<SessionMark> marks)
    {
        await SessionMarks.Save(_loggingContext, session, marks);
        var hasMore = SessionMarks.TakeStored(session);
        if (CurrentSession != session) { return; }
        Marks.IsUnsaved = session.HasUnsavedMarks;
        if (!hasMore) { return; }
        LoadMarks();
        PlotModel.InvalidatePlot(false);
    }

    private void DrawMarks()
    {
        PlotModel.Annotations.Clear();
        foreach (var item in Marks.Items) { PlotModel.Annotations.Add(PlotModelFactory.CreateMark(item.X, item.Name)); }
    }

    private void ShowInMiddle(double x)
    {
        var half = (TimeAxis.ActualMaximum - TimeAxis.ActualMinimum) / 2;
        TimeAxis.Zoom(x - half, x + half);
        UpdateMainPlotViewport();
        PlotModel.InvalidatePlot(true);
    }
}
