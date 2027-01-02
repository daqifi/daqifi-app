using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Services;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// "Save app log…" in the settings of a computer: the zip that the phone shares (<see cref="AppLogShare"/>), in a file
/// that the user chooses. Messages sent the user to the log, and nothing in the window led there.
/// </summary>
internal static class AppLogSaver
{
    /// <summary>The end of a message whose cause only the log has. True on both screens: each has the log in Settings.</summary>
    internal const string Hint = "The app log (see Settings) has the details.";

    private const string Caption = "Save app log";

    /// <summary>Asks for a file and writes the zip. A failure is told in a dialog, a cancelled picker is silent.</summary>
    internal static async Task SaveAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } main }) { return; }

        string? problem;
        try
        {
            var file = await main.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Caption,
                SuggestedFileName = AppLogShare.FileName(DateTime.Now),
                DefaultExtension = "zip",
                FileTypeChoices = [new FilePickerFileType("Zip file") { Patterns = ["*.zip"] }.IgnoringCase()],
            });
            if (file is null) { return; }
            problem = file.TryGetLocalPath() is { } path
                ? await Task.Run(() => SaveTo(path, AppDataPaths.LogDirectory))
                : "The app log was not saved. Choose a folder on this computer.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Instance.Error(ex, "Could not show the save dialog for the app log");
            problem = "Could not open the save dialog. Please try again.";
        }
        catch (OperationCanceledException) { return; }

        if (problem is not null)
        {
            await new AvaloniaMessageBoxService().ShowAsync(problem, Caption, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>Writes the zip to <paramref name="path"/>. Returns null, or the sentence to show the user.</summary>
    internal static string? SaveTo(string path, string logDirectory)
    {
        try
        {
            // All of it first: a file with the same name stays as it was when a log can't be read.
            using var zip = new MemoryStream();
            if (AppLogShare.Pack(AppLogShare.PickLogs(logDirectory), zip) == 0) { return "There is no app log to save yet."; }
            zip.Position = 0;
            GraphImageSaver.WriteFile(path, zip);
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not save the app log to '{path}'");
            return DestinationFailureClassifier.Describe(ex, path, "the app log");
        }
    }
}
