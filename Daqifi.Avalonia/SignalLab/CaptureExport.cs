using System.Text;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Models;

namespace Daqifi.SignalLab;

/// <summary>Writes a capture to a CSV file: where the user says on the desktop, and to the share sheet on a phone.</summary>
internal static class CaptureExport
{
    /// <returns>What to tell the user, or null when the file is written or the user went back.</returns>
    public static async Task<string?> RunAsync(NamedCapture named)
    {
        try
        {
            return await LabExport.RunAsync("Export capture as CSV", FileNameOf(named), LabFileKind.Csv, () => Csv(named));
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "The signal lab could not export a capture");
            return "The capture could not be exported. Try again.";
        }
    }

    /// <summary>The file in memory: 20,000 samples of 16 channels are 6 MB.</summary>
    internal static byte[] Csv(NamedCapture named)
    {
        using var memory = new MemoryStream();
        using (var writer = new StreamWriter(memory, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            CaptureCsv.Write(writer, named, DaqifiSettings.Instance.CsvDelimiter[0]);
        }

        return memory.ToArray();
    }

    internal static Task<string?> ShareAsync(NamedCapture named, IFileSharer sharer) =>
        LabExport.ShareAsync(FileNameOf(named), LabFileKind.Csv, () => Csv(named), sharer);

    private static string FileNameOf(NamedCapture named) =>
        SuggestedFileNames.WithSingleExtension(ExportFileNamer.SafeName(named.FileName, 0), ExportFileNamer.CsvExtension);
}
