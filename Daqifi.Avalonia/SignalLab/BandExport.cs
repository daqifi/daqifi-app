using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>Writes the table of bands to a CSV file, in the unit of the signal and not in decibels.</summary>
internal static class BandExport
{
    public static Task<string?> RunAsync(string signal, RecordedBands bands, string unit, long origin) =>
        TableExport.RunAsync("bands", signal, (writer, delimiter) => Write(writer, bands, unit, origin, delimiter));

    internal static void Write(TextWriter writer, RecordedBands bands, string unit, long origin, char delimiter)
    {
        var inUnit = unit.Length > 0 ? $" ({unit})" : string.Empty;
        TableExport.WriteRow(writer, delimiter, ["From (Hz)", "To (Hz)", $"RMS{inUnit}", $"Highest RMS{inUnit}", "Time of the highest (s)", "Length of a frame (s)"]);
        foreach (var level in bands.Levels)
        {
            TableExport.WriteRow(writer, delimiter, ((double[])[level.Band.FromHz, level.Band.ToHz, level.Rms, level.Highest, (level.HighestTicks - origin) / (double)TimeSpan.TicksPerSecond, level.FrameSeconds])
                .Select(TableExport.Number));
        }
    }
}
