using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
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
            return FileSharer.Current is { } sharer ? await ShareAsync(named, sharer) : await SaveAsync(named);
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

    /// <summary>One folder for each share, because the app that gets the file can read it later.</summary>
    internal static async Task<string?> ShareAsync(NamedCapture named, IFileSharer sharer)
    {
        var path = await Task.Run(() =>
        {
            FileSharer.DeleteExpiredShares(sharer.ShareDirectory, DateTime.UtcNow);
            var folder = Path.Combine(sharer.ShareDirectory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, FileNameOf(named));
            File.WriteAllBytes(file, Csv(named));
            return file;
        });
        await sharer.ShareAsync(path, "text/csv", anchor: null);
        return null;
    }

    private static async Task<string?> SaveAsync(NamedCapture named)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } main }) { return null; }
        var file = await main.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export capture as CSV",
            SuggestedFileName = FileNameOf(named),
            DefaultExtension = ExportFileNamer.CsvExtension,
            FileTypeChoices = [new FilePickerFileType("CSV file") { Patterns = ["*.csv"] }.IgnoringCase()],
        });
        if (file?.TryGetLocalPath() is not { } path) { return null; }
        return await Task.Run(() => GraphImageSaver.SaveTo(path, stream => stream.Write(Csv(named))));
    }

    private static string FileNameOf(NamedCapture named) =>
        SuggestedFileNames.WithSingleExtension(ExportFileNamer.SafeName(named.FileName, 0), ExportFileNamer.CsvExtension);
}
