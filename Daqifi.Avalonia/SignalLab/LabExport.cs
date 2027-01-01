using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;

namespace Daqifi.SignalLab;

/// <summary>A kind of file that the lab writes.</summary>
internal sealed record LabFileKind(string Name, string Extension, string MimeType)
{
    public static LabFileKind Csv { get; } = new("CSV file", "csv", "text/csv");

    /// <summary>A setup for one application, to share. See docs/application-setups.md.</summary>
    public static LabFileKind Setup { get; } = new("DAQiFi setup", "json", "application/json");

    public static LabFileKind Pdf { get; } = new("PDF file", "pdf", "application/pdf");
}

/// <summary>Writes a file of the lab: where the user says on the desktop, and to the share sheet on a phone.</summary>
internal static class LabExport
{
    /// <param name="title">The title of the window that asks for the place.</param>
    /// <param name="make">Makes the file. It runs on another thread, after the user chose the place.</param>
    /// <param name="saved">Gets the path of the file that is written. Not after a share, because that has its own window.</param>
    /// <returns>What to tell the user, or null when the file is written or the user went back.</returns>
    public static Task<string?> RunAsync(string title, string fileName, LabFileKind kind, Func<byte[]> make, Action<string>? saved = null) =>
        FileSharer.Current is { } sharer ? ShareAsync(fileName, kind, make, sharer) : SaveAsync(title, fileName, kind, make, saved);

    /// <summary>One folder for each share, because the app that gets the file can read it later.</summary>
    public static async Task<string?> ShareAsync(string fileName, LabFileKind kind, Func<byte[]> make, IFileSharer sharer)
    {
        var path = await Task.Run(() =>
        {
            FileSharer.DeleteExpiredShares(sharer.ShareDirectory, DateTime.UtcNow);
            var folder = Path.Combine(sharer.ShareDirectory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, fileName);
            File.WriteAllBytes(file, make());
            return file;
        });
        await sharer.ShareAsync(path, kind.MimeType, anchor: null);
        return null;
    }

    private static async Task<string?> SaveAsync(string title, string fileName, LabFileKind kind, Func<byte[]> make, Action<string>? saved)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } main }) { return null; }
        var file = await main.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = fileName,
            DefaultExtension = kind.Extension,
            FileTypeChoices = [new FilePickerFileType(kind.Name) { Patterns = ["*." + kind.Extension] }.IgnoringCase()],
        });
        if (file?.TryGetLocalPath() is not { } path) { return null; }
        var problem = await Task.Run(() =>
        {
            var bytes = make();
            return GraphImageSaver.SaveTo(path, stream => stream.Write(bytes));
        });
        if (problem is null) { saved?.Invoke(path); }
        return problem;
    }
}
