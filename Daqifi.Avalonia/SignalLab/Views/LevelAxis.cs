using System.Globalization;
using Avalonia;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab.Views;

/// <summary>The value axis of a picture of levels. In the unit of the signal it starts at 0, and in decibels at a round number.</summary>
internal sealed class LevelAxis
{
    /// <summary>The span in decibels is not more than this, or one silent band would make the others flat.</summary>
    private const double MostDecibels = 100;
    private const double LeastDecibels = 20;

    private readonly LevelScale _scale;
    private readonly double _step;

    /// <param name="rms">The levels that the axis must have.</param>
    /// <param name="height">The height of the picture, for the number of lines.</param>
    public LevelAxis(LevelScale scale, IReadOnlyCollection<double> rms, double height)
    {
        _scale = scale;
        var most = (int)Math.Clamp(height / 20, 2, 6);
        var highest = rms.Count == 0 ? 0 : rms.Max();
        if (scale.IsDecibels)
        {
            // Nothing at all is at 0 dB, so that the axis has numbers.
            High = highest > 0 ? Math.Ceiling((scale.Of(highest) + 1) / 10) * 10 : 0;
            var lowest = rms.Where(r => r > 0).Select(scale.Of).DefaultIfEmpty(High).Min();
            Low = Math.Clamp(Math.Floor((lowest - 1) / 10) * 10, High - MostDecibels, High - LeastDecibels);
            _step = Math.Max(5, AxisScale.Step(High - Low, most));
            return;
        }

        _step = AxisScale.Step(highest > 0 ? highest * 1.1 : 1, most);
        High = Math.Ceiling((highest > 0 ? highest * 1.1 : 1) / _step) * _step;
    }

    public double Low { get; }

    public double High { get; }

    public IEnumerable<(double Value, string Name)> Lines => AxisScale.Lines(Low, High, _step).Select(v => (v, NameOf(v)));

    /// <summary>The widest of the names, for the room at the left.</summary>
    public IEnumerable<string> Names => Lines.Select(l => l.Name);

    public double Y(double rms, Rect area) => YOf(_scale.Of(rms), area);

    public double YOf(double value, Rect area) => area.Bottom - area.Height * Math.Clamp((value - Low) / (High - Low), 0, 1);

    private string NameOf(double value) =>
        _scale.IsDecibels ? $"{value.ToString("F0", CultureInfo.CurrentCulture)} dB" : Numbers.Of(value, _step, Low, High, _scale.Unit);
}
