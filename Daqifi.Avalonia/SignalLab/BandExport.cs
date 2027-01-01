using System.Globalization;
using System.Text;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Models;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>Writes the table of bands to a CSV file, in the unit of the signal and not in decibels.</summary>
internal static class BandExport
{
    /// <returns>What to tell the user, or null when the file is written or the user went back.</returns>
    public static async Task<string?> RunAsync(string signal, RecordedBands bands, string unit, long origin)
    {
        try
        {
            var name = SuggestedFileNames.WithSingleExtension(ExportFileNamer.SafeName($"Bands - {signal}", 0), ExportFileNamer.CsvExtension);
            return await LabExport.RunAsync("Export bands as CSV", name, LabFileKind.Csv, () =>
            {
                using var writer = new StringWriter();
                Write(writer, bands, unit, origin, DaqifiSettings.Instance.CsvDelimiter[0]);
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(writer.ToString());
            });
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "The signal lab could not export the bands");
            return "The bands could not be exported. Try again.";
        }
    }

    internal static void Write(TextWriter writer, RecordedBands bands, string unit, long origin, char delimiter)
    {
        var inUnit = unit.Length > 0 ? $" ({unit})" : string.Empty;
        WriteRow(["From (Hz)", "To (Hz)", $"RMS{inUnit}", $"Highest RMS{inUnit}", "Time of the highest (s)", "Length of a frame (s)"]);
        foreach (var level in bands.Levels)
        {
            WriteRow(((double[])[level.Band.FromHz, level.Band.ToHz, level.Rms, level.Highest, (level.HighestTicks - origin) / (double)TimeSpan.TicksPerSecond, level.FrameSeconds])
                .Select(v => v.ToString("G9", CultureInfo.InvariantCulture)));
        }

        void WriteRow(IEnumerable<string> cells)
        {
            writer.Write(string.Join(delimiter, cells.Select(c => CaptureCsv.Header(c, delimiter))));
            writer.Write("\r\n");
        }
    }
}
