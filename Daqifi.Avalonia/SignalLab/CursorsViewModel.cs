using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.SignalLab.Analysis;
using OxyPlot;

namespace Daqifi.SignalLab;

/// <summary>A line of a plot that the cursors measure.</summary>
/// <param name="Unit">The unit of the values, or an empty text.</param>
/// <param name="Points">The points of the line in the order of their time.</param>
/// <param name="IsExact">False when the points are a selection of the samples, as in the plot of a long recording.</param>
public sealed record CursorSource(string Name, IBrush Color, string Unit, IReadOnlyList<DataPoint> Points, bool IsExact = true)
{
    /// <summary>A better mean between two times than the one of <see cref="Points"/>, or null when there is none.</summary>
    public Func<double, double, double?>? MeanBetween { get; init; }

    /// <summary>Reads all the samples between two times when <see cref="Points"/> has only some of them. Null when there is no more to read.</summary>
    public ExactRead? Exact { get; init; }

    public static IBrush BrushOf(OxyColor color) => new ImmutableSolidColorBrush(color.ToUint());
}

/// <summary>How to get the exact numbers of a line.</summary>
/// <param name="Id">What makes the line different from all others, also those of another recording.</param>
/// <param name="Between">
/// Reads all the samples from the first time to the second, with both ends. It can take some seconds, so it does not run
/// on the UI thread. Null when the samples are not there any more.
/// </param>
public sealed record ExactRead(object Id, Func<double, double, CancellationToken, ExactPart?> Between);

/// <summary>All the samples of a line in one part.</summary>
/// <param name="First">The first value of the part, or NaN when it has no samples.</param>
/// <param name="Last">The last value of the part.</param>
public readonly record struct ExactPart(SampleStatistics All, double First, double Last);

/// <summary>The numbers of one line.</summary>
public sealed record CursorRow(
    string Name, IBrush Color, string A, string B, string Delta, string Mean, string Rms, string PeakToPeak, string Hint);

/// <summary>Two cursors on a plot: the time between them, and what each line does there.</summary>
/// <param name="sources">The lines that show now.</param>
/// <param name="secondsPerUnit">How long one unit of the time axis is.</param>
/// <param name="post">Runs an action on the UI thread, for tests. The default is the dispatcher.</param>
public sealed partial class CursorsViewModel(
    Func<IReadOnlyList<CursorSource>> sources, double secondsPerUnit, Action<Action>? post = null) : ObservableObject
{
    /// <summary>The wait before a read of all the samples, so that a drag of a cursor does not start one for each step.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(250);

    private readonly Action<Action> _post = post ?? (action => Dispatcher.UIThread.Post(action));

    /// <summary>What was read for <see cref="_part"/>. Null for a line that could not be read.</summary>
    private readonly Dictionary<object, ExactPart?> _exact = [];
    private (double From, double To) _part;
    private HashSet<object> _reading = [];
    private CancellationTokenSource? _read;
    private IReadOnlyList<CursorSource> _sources = [];

    [ObservableProperty]
    private bool _isOn;

    /// <summary>The place of the first cursor on the time axis, or NaN while it has none.</summary>
    [ObservableProperty]
    private double _a = double.NaN;

    /// <summary>The place of the second cursor.</summary>
    [ObservableProperty]
    private double _b = double.NaN;

    /// <summary>The time from the first cursor to the second.</summary>
    [ObservableProperty]
    private string _deltaTime = string.Empty;

    /// <summary>The frequency of a signal that has one cycle between the cursors.</summary>
    [ObservableProperty]
    private string _rate = string.Empty;

    /// <summary>The numbers are of the points of the plot until all the samples are read.</summary>
    [ObservableProperty]
    private bool _isReading;

    /// <summary>The first line, for a place that shows only one.</summary>
    [ObservableProperty]
    private CursorRow? _first;

    public ObservableCollection<CursorRow> Rows { get; } = [];

    /// <summary>The read that runs now, for tests.</summary>
    internal Task Work { get; private set; } = Task.CompletedTask;

    /// <summary>The wait for a cursor that the user still drags. For the tests.</summary>
    internal Func<CancellationToken, Task> Settled { get; init; } = token => Task.Delay(Settle, token);

    /// <summary>The cursors go on the first time, and every time that they are out of the picture.</summary>
    public void Place(double from, double to)
    {
        _sources = sources();
        if (IsIn(A) && IsIn(B)) { return; }
        A = Snap(from + (to - from) / 3);
        B = Snap(from + (to - from) * 2 / 3);

        bool IsIn(double x) => x >= from && x <= to;
    }

    /// <summary>Moves a cursor to the sample nearest to <paramref name="to"/>, so the time and the values are of the same samples.</summary>
    public void Move(bool isB, double to)
    {
        if (isB) { B = Snap(to); }
        else { A = Snap(to); }
    }

    /// <summary>Moves a cursor by <paramref name="samples"/> samples of the first line.</summary>
    public void Step(bool isB, int samples)
    {
        if (_sources.Count == 0) { return; }
        var points = Span(_sources[0].Points);
        if (CursorMeasurement.Step(points, isB ? B : A, samples) is >= 0 and var to) { Move(isB, points[to].X); }
    }

    /// <summary>Reads the lines again and measures. The view calls it when the cursors or the lines changed.</summary>
    public void Measure()
    {
        if (!IsOn || double.IsNaN(A) || double.IsNaN(B)) { return; }
        _sources = sources();
        var seconds = (B - A) * secondsPerUnit;
        DeltaTime = LabFormat.Duration(seconds);
        Rate = seconds == 0 ? "—" : LabFormat.Rate(1 / Math.Abs(seconds));
        ReadExact();
        for (var i = 0; i < _sources.Count; i++)
        {
            var row = RowOf(_sources[i]);
            if (i >= Rows.Count) { Rows.Add(row); }
            else if (Rows[i] != row) { Rows[i] = row; }
        }

        while (Rows.Count > _sources.Count) { Rows.RemoveAt(Rows.Count - 1); }
        First = Rows.FirstOrDefault();
    }

    [RelayCommand]
    private void Toggle() => IsOn = !IsOn;

    partial void OnIsOnChanged(bool value)
    {
        if (value) { return; }
        StopRead();
        _exact.Clear();
        _part = default;
        // The next time they go to the middle of what the user sees then.
        A = B = double.NaN;
        _sources = [];
        Rows.Clear();
        First = null;
    }

    /// <summary>Starts to read all the samples of the lines whose points are only some of them.</summary>
    private void ReadExact()
    {
        var part = (Math.Min(A, B), Math.Max(A, B));
        if (part != _part)
        {
            StopRead();
            _exact.Clear();
            _part = part;
        }

        var missing = _sources.Where(s => !s.IsExact && s.Exact is { } exact && !_exact.ContainsKey(exact.Id)).Select(s => s.Exact!).ToList();
        if (missing.All(line => _reading.Contains(line.Id))) { return; }
        StopRead();
        _reading = [.. missing.Select(line => line.Id)];
        IsReading = true;
        var token = (_read = new CancellationTokenSource()).Token;
        Work = Task.Run(async () =>
        {
            try
            {
                await Settled(token).ConfigureAwait(false);
                // One after the other: the user sees the first line soon, and the disk has one reader.
                foreach (var line in missing) { Take(line, line.Between(part.Item1, part.Item2, token)); }
            }
            catch (OperationCanceledException)
            {
                // The cursors moved. The next read is of another part.
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error(ex, "The samples between the cursors could not be read");
                foreach (var line in missing) { Take(line, null, isLate: true); }
            }
        }, CancellationToken.None);

        void Take(ExactRead line, ExactPart? all, bool isLate = false) => _post(() =>
        {
            if (token.IsCancellationRequested || (isLate && _exact.ContainsKey(line.Id))) { return; }
            _exact[line.Id] = all;
            _reading.Remove(line.Id);
            IsReading = _reading.Count > 0;
            Measure();
        });
    }

    private void StopRead()
    {
        _read?.Cancel();
        _read = null;
        _reading = [];
        IsReading = false;
    }

    private CursorRow RowOf(CursorSource source)
    {
        var points = Span(source.Points);
        var measured = CursorMeasurement.Of(points, A, B);
        var isExact = source.IsExact;
        // The cursors are at samples of the first line. The plot can have other samples of this one.
        var (isExactA, isExactB) = (isExact || IsAt(points, A), isExact || IsAt(points, B));
        if (!isExact && source.Exact is { } line && _exact.GetValueOrDefault(line.Id) is { } all)
        {
            var (first, last) = A <= B ? (all.First, all.Last) : (all.Last, all.First);
            // Where the plot has no value, the signal had stopped. The nearest sample in the part can be far from there.
            measured = new CursorMeasurement(double.IsNaN(measured.ValueA) ? double.NaN : first, double.IsNaN(measured.ValueB) ? double.NaN : last, all.All);
            (isExact, isExactA, isExactB) = (true, true, true);
        }

        var between = measured.Between;
        string Text(double value, bool isSure) =>
            between.Count == 0 && double.IsNaN(value) ? "—" : (isSure || double.IsNaN(value) ? "" : "≈") + LabFormat.Value(value, source.Unit);
        string Statistic(double value) => between.Count == 0 ? "—" : Text(value, isExact);
        var mean = (isExact ? null : source.MeanBetween?.Invoke(Math.Min(A, B), Math.Max(A, B))) ?? between.Mean;
        var count = between.Count.ToString("N0", CultureInfo.CurrentCulture);
        return new CursorRow(source.Name, source.Color,
            Text(measured.ValueA, isExactA), Text(measured.ValueB, isExactB), Text(measured.Delta, isExactA && isExactB),
            Statistic(mean), Statistic(between.Rms), Statistic(between.PeakToPeak),
            $"{source.Name}\n" + (isExact
                ? $"Exact: from all {count} samples between the cursors."
                : $"Approximate: from {count} plotted points between the cursors. "
                    + (source.Exact is { } next && _reading.Contains(next.Id) ? "The app reads all the samples now." : "Zoom in for more.")));
    }

    private static bool IsAt(ReadOnlySpan<DataPoint> points, double x) =>
        CursorMeasurement.Nearest(points, x) is >= 0 and var at && points[at].X == x;

    private double Snap(double x)
    {
        foreach (var source in _sources)
        {
            var points = Span(source.Points);
            if (CursorMeasurement.Nearest(points, x) is >= 0 and var at) { return points[at].X; }
        }

        return x;
    }

    private static ReadOnlySpan<DataPoint> Span(IReadOnlyList<DataPoint> points) => points switch
    {
        List<DataPoint> list => CollectionsMarshal.AsSpan(list),
        DataPoint[] array => array,
        _ => points.ToArray(),
    };
}
