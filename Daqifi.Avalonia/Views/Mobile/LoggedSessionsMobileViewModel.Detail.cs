using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using OxyPlot;

namespace Daqifi.Avalonia.Views.Mobile;

// Every sample of a short time, after a zoom into a long session. Logged Data on the desktop does the same.
public partial class LoggedSessionsMobileViewModel
{
    /// <summary>
    /// The parts of the visible range that a zoom reads, each as its lowest and its highest sample: more than a phone's plot
    /// has pixels. The read starts when less than about a quarter of a session shows, because <see cref="VIEWER_PARTS"/> are
    /// enough before that.
    /// </summary>
    private const int VIEWER_DETAIL_PARTS = 800;

    /// <summary>What the last zoom read. It is part of the lines on the plot.</summary>
    private ComparedRecording.Detail? _viewerDetail;

    /// <summary>The read that runs, or null.</summary>
    private CancellationTokenSource? _viewerDetailCts;

    /// <summary>The lines as they are without <see cref="_viewerDetail"/>, while that one shows.</summary>
    private Dictionary<(string, string), List<DataPoint>>? _wholeLines;

    /// <summary>The read of a zoom, so that a test can wait for it. It never fails.</summary>
    internal Task ViewerDetailRead { get; private set; } = Task.CompletedTask;

    private void ForgetViewerDetail()
    {
        StopViewerDetailRead();
        _viewerDetail = null;
        _wholeLines = null;
    }

    private void StopViewerDetailRead()
    {
        if (_viewerDetailCts is not { } running) { return; }
        running.Cancel();
        _viewerDetailCts = null;
        IsViewerRefining = false;
    }

    /// <summary>The app has read the whole session.</summary>
    internal void ShowEverySample(EverySample every)
    {
        every.Draw();
        _viewerMeans = every.Means;
        // The user can have zoomed in already. This also takes the changes of a comparison again.
        OnViewerSettled();
    }

    /// <summary>A pan or a zoom ended a moment ago.</summary>
    internal void OnViewerSettled()
    {
        if (_viewerTime is not { } time || !(time.ActualMaximum > time.ActualMinimum)) { return; }

        if (Comparison.IsComparing) { Comparison.OnViewSettled(time.ActualMinimum, time.ActualMaximum); }
        ViewerDetailRead = ReadViewerDetailAsync(time.ActualMinimum, time.ActualMaximum);
        Comparison.RefreshChanges();
    }

    /// <summary>
    /// The plot has the lowest and the highest sample of each part of a long session. After a zoom that is a straight line
    /// between two samples, where the session can have a fast signal. So this reads every sample of what shows, and draws it
    /// when it is there. The rest of the line stays for a pan.
    /// </summary>
    private async Task ReadViewerDetailAsync(double from, double to)
    {
        // Without the means, the app still reads the whole session for the plot. It comes back here after that.
        if (_viewerIsExact || _viewerMeans is null || _viewedSession is not { } session || _viewerOrigin is not { } origin || Repo() is not { } repository
            || ((IComparedPlot)this).OpenTime is not { } all)
        {
            return;
        }

        // First, because back at the range that the lines have, the read of another one must not replace it.
        StopViewerDetailRead();
        if (_viewerDetail is { } old && old.From == from && old.To == to) { return; }

        _wholeLines ??= ViewerChannels.ToDictionary(item => (item.DeviceSerialNo, item.ChannelName), item => PointsOf(item).ToList());
        if (!((to - from) / (all.To - all.From) * VIEWER_PARTS < VIEWER_DETAIL_PARTS / 2) || to < all.From || from > all.To)
        {
            if (_viewerDetail is not null) { DrawWith(null); }
            return;
        }

        var holdsValue = ViewerChannels.ToDictionary(
            item => (item.DeviceSerialNo, item.ChannelName), item => item.ActualSeries is ChannelLineSeries { IsDigital: true });
        var cts = _viewerDetailCts = new CancellationTokenSource();
        IsViewerRefining = true;
        // One percent more on each side, for the ends of the line.
        var padding = Math.Max((to - from) / 100, 1);
        var (samples, isFailed) = await Task.Run<(SessionDataRepository.SampleEnvelope?, bool)>(() =>
        {
            try
            {
                return (repository.LoadRange(session, origin, from - padding, to + padding, holdsValue, VIEWER_DETAIL_PARTS, from, to, cts.Token), false);
            }
            catch (OperationCanceledException) { return (null, false); }
            catch (Exception ex)
            {
                _appLogger.Error(ex, "Mobile: could not read the samples of a zoom");
                return (null, true);
            }
        });
        UiThread.App.Invoke(() =>
        {
            if (_viewerDetailCts != cts) { return; }

            _viewerDetailCts = null;
            IsViewerRefining = false;
            if (isFailed) { ViewerNotice = NotEverySampleRead; }
            if (samples is not null) { DrawWith(new(from, to, samples)); }
        });
    }

    private void DrawWith(ComparedRecording.Detail? detail)
    {
        _viewerDetail = detail;
        foreach (var item in ViewerChannels)
        {
            var key = (item.DeviceSerialNo, item.ChannelName);
            if (_wholeLines?.GetValueOrDefault(key) is { } whole) { item.ActualSeries.ItemsSource = detail?.Into(whole, key) ?? whole; }
        }

        Comparison.RefreshChanges();
        SessionPlotModel?.InvalidatePlot(true);
    }
}
