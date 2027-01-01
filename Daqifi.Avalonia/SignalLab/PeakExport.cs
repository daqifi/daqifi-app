using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>Writes the table of peaks to a CSV file, in the unit of the signal and not in decibels.</summary>
internal static class PeakExport
{
    public static Task<string?> RunAsync(string signal, IReadOnlyList<PeakRow> rows, string? earlier, string unit, long origin) =>
        TableExport.RunAsync("peaks", signal, (writer, delimiter) => Write(writer, rows, earlier, unit, origin, delimiter));

    /// <param name="earlier">The name of the recording to compare with, or null without one.</param>
    internal static void Write(TextWriter writer, IReadOnlyList<PeakRow> rows, string? earlier, string unit, long origin, char delimiter)
    {
        var inUnit = unit.Length > 0 ? $" ({unit})" : string.Empty;
        TableExport.WriteRow(writer, delimiter,
        [
            "Frequency (Hz)", "Lowest frequency (Hz)", "Highest frequency (Hz)", $"RMS{inUnit}", $"Highest RMS{inUnit}", "Time of the highest (s)", "Part of the time (%)",
            .. earlier is null ? (string[])[] : [$"Frequency (Hz), {earlier}", $"RMS{inUnit}, {earlier}", "Change (dB)"],
        ]);
        foreach (var row in rows)
        {
            double[] now = row.Now is { } track
                ? [track.FrequencyHz, track.LowestHz, track.HighestHz, track.Rms, track.Highest.Rms, (track.Highest.Ticks - origin) / (double)TimeSpan.TicksPerSecond, track.Presence * 100]
                : [.. Enumerable.Repeat(double.NaN, 7)];
            double[] before = earlier is null ? [] : row.Earlier is { } other ? [other.FrequencyHz, other.Rms, row.ChangeDecibels] : [double.NaN, double.NaN, double.NaN];
            TableExport.WriteRow(writer, delimiter, now.Concat(before).Select(TableExport.Number));
        }
    }
}
