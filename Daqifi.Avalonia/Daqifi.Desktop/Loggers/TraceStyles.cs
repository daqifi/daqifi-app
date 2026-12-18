using Avalonia.Collections;
using OxyPlot.Series;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Separate same-colour traces by stroke without changing a channel's colour (#1090).
/// Include hidden traces, so hiding a neighbour does not change the remaining trace.
/// The device and recorded name order is independent of sample arrival and session load order.
/// </summary>
internal static class TraceStyles
{
    internal static void Apply(IEnumerable<(string Serial, string Name, LineSeries Line)> traces)
    {
        foreach (var group in traces.GroupBy(t => t.Line.Color))
        {
            var index = 0;
            foreach (var trace in group.OrderBy(t => t.Serial, StringComparer.Ordinal)
                                       .ThenBy(t => t.Name, StringComparer.Ordinal))
            {
                trace.Line.Dashes = Pattern(index++);
            }
        }
    }

    // Both OxyPlot and the Avalonia legend use alternating stroke and gap lengths in
    // units of the stroke width. A single channel keeps its original solid line.
    private static double[]? Pattern(int index)
    {
        if (index == 0) { return null; }
        if (index == 1) { return [4, 2]; }
        if (index == 2) { return [1, 2]; }

        // Further collisions use short or medium strokes before a long dash. Encode one
        // bit per stroke so even a whole imported session in fallback grey stays compact.
        var pattern = new List<double>();
        for (var code = index - 1; code > 1; code >>= 1)
        {
            pattern.Add((code & 1) == 0 ? 1 : 2);
            pattern.Add(2);
        }
        pattern.Add(4);
        pattern.Add(2);
        return [.. pattern];
    }

    internal static AvaloniaList<double>? LegendDashes(LineSeries? line) =>
        line?.Dashes is { } dashes ? new AvaloniaList<double>(dashes) : null;
}
