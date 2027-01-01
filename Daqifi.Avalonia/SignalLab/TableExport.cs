using System.Globalization;
using System.Text;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Models;

namespace Daqifi.SignalLab;

/// <summary>Writes a table of the lab to a CSV file that the user chooses.</summary>
internal static class TableExport
{
    /// <param name="what">What is in the table, for the name of the file and the texts: "bands".</param>
    /// <param name="write">Writes the table, with the delimiter that the user set.</param>
    /// <returns>What to tell the user, or null when the file is written or the user went back.</returns>
    public static async Task<string?> RunAsync(string what, string signal, Action<TextWriter, char> write)
    {
        try
        {
            var name = SuggestedFileNames.WithSingleExtension(
                ExportFileNamer.SafeName($"{char.ToUpperInvariant(what[0])}{what[1..]} - {signal}", 0), ExportFileNamer.CsvExtension);
            return await LabExport.RunAsync($"Export {what} as CSV", name, LabFileKind.Csv, () =>
            {
                using var writer = new StringWriter();
                write(writer, DaqifiSettings.Instance.CsvDelimiter[0]);
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(writer.ToString());
            });
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, $"The signal lab could not export the {what}");
            return $"The {what} could not be exported. Try again.";
        }
    }

    public static string Number(double value) => double.IsFinite(value) ? value.ToString("G9", CultureInfo.InvariantCulture) : string.Empty;

    public static void WriteRow(TextWriter writer, char delimiter, IEnumerable<string> cells)
    {
        writer.Write(string.Join(delimiter, cells.Select(c => CaptureCsv.Header(c, delimiter))));
        writer.Write("\r\n");
    }
}
