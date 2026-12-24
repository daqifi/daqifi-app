using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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

    public static IBrush BrushOf(OxyColor color) => new ImmutableSolidColorBrush(color.ToUint());
}

/// <summary>The numbers of one line.</summary>
public sealed record CursorRow(
    string Name, IBrush Color, string A, string B, string Delta, string Mean, string Rms, string PeakToPeak, string Hint);

/// <summary>Two cursors on a plot: the time between them, and what each line does there.</summary>
/// <param name="sources">The lines that show now.</param>
/// <param name="secondsPerUnit">How long one unit of the time axis is.</param>
public sealed partial class CursorsViewModel(Func<IReadOnlyList<CursorSource>> sources, double secondsPerUnit) : ObservableObject
{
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

    /// <summary>The first line, for a place that shows only one.</summary>
    [ObservableProperty]
    private CursorRow? _first;

    public ObservableCollection<CursorRow> Rows { get; } = [];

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
        var at = CursorMeasurement.Nearest(points, isB ? B : A);
        if (at < 0) { return; }
        var to = Math.Clamp(at + samples, 0, points.Length - 1);
        if (!double.IsNaN(points[to].X)) { Move(isB, points[to].X); }
    }

    /// <summary>Reads the lines again and measures. The view calls it when the cursors or the lines changed.</summary>
    public void Measure()
    {
        if (!IsOn || double.IsNaN(A) || double.IsNaN(B)) { return; }
        _sources = sources();
        var seconds = (B - A) * secondsPerUnit;
        DeltaTime = LabFormat.Duration(seconds);
        Rate = seconds == 0 ? "—" : LabFormat.Rate(1 / Math.Abs(seconds));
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
        // The next time they go to the middle of what the user sees then.
        A = B = double.NaN;
        _sources = [];
        Rows.Clear();
        First = null;
    }

    private CursorRow RowOf(CursorSource source)
    {
        var measured = CursorMeasurement.Of(Span(source.Points), A, B);
        var between = measured.Between;
        string Text(double value, bool isEstimate = false) =>
            between.Count == 0 && double.IsNaN(value) ? "—" : (isEstimate && !source.IsExact ? "≈" : "") + LabFormat.Value(value, source.Unit);
        string Statistic(double value) => between.Count == 0 ? "—" : Text(value, isEstimate: true);
        var mean = source.MeanBetween?.Invoke(Math.Min(A, B), Math.Max(A, B)) ?? between.Mean;
        var count = between.Count.ToString("N0", CultureInfo.CurrentCulture);
        return new CursorRow(source.Name, source.Color,
            Text(measured.ValueA), Text(measured.ValueB), Text(measured.Delta),
            Statistic(mean), Statistic(between.Rms), Statistic(between.PeakToPeak),
            $"{source.Name}\n" + (source.IsExact
                ? $"Exact: from all {count} samples between the cursors."
                : $"Approximate: from {count} plotted points between the cursors. Zoom in for more."));
    }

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
