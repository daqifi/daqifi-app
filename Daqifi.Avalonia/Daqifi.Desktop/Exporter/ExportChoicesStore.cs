using System.IO;
using System.Xml.Linq;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Desktop.Exporter;

/// <summary>
/// What the desktop Export dialog remembers from the last export that worked: the folder it wrote
/// to, the type of the file, the timestamp format, and whether and by how much it averaged.
/// </summary>
/// <param name="Folder">The folder the export wrote into. Can be gone by the time it is read.</param>
/// <param name="RelativeTime">True for relative timestamps, false for absolute.</param>
/// <param name="Average">True for "Average every N samples", false for "All samples".</param>
/// <param name="AverageWindow">The N of "Average every N samples".</param>
/// <param name="FileType">The extension of the file type. Null in a file from an earlier version.</param>
internal sealed record ExportChoices(string? Folder, bool RelativeTime, bool Average, int AverageWindow, string? FileType = null);

/// <summary>
/// Keeps <see cref="ExportChoices"/> in a small XML file in the app data folder, so the Export
/// dialog opens ready to export, across opens and across restarts.
/// </summary>
/// <remarks>
/// A file of its own rather than more entries in <c>DAQifiConfiguration.xml</c>: these are
/// conveniences, and a file that cannot be read only costs the user one Browse. So nothing here
/// throws: a missing or damaged file reads as "nothing remembered", and a failed write is logged and
/// otherwise ignored.
/// </remarks>
/// <param name="path">The file. Tests give each store its own.</param>
internal sealed class ExportChoicesStore(string path)
{
    /// <summary>
    /// The app's own store, in <see cref="AppDataPaths.DataDirectory"/>, so a run with
    /// <c>DAQIFI_DATA_DIR</c> set (every test and harness run) never touches the real one.
    /// </summary>
    internal static ExportChoicesStore Default { get; } =
        new(Path.Combine(AppDataPaths.DataDirectory, "ExportChoices.xml"));

    /// <summary>The choices last saved, or null when there are none or the file cannot be read.</summary>
    internal ExportChoices? Load()
    {
        try
        {
            var root = XElement.Load(path);
            var folder = (string?)root.Element(nameof(ExportChoices.Folder));
            return new ExportChoices(
                string.IsNullOrWhiteSpace(folder) ? null : folder,
                (bool?)root.Element(nameof(ExportChoices.RelativeTime)) ?? false,
                (bool?)root.Element(nameof(ExportChoices.Average)) ?? false,
                (int?)root.Element(nameof(ExportChoices.AverageWindow)) ?? 0,
                (string?)root.Element(nameof(ExportChoices.FileType)));
        }
        catch (Exception)
        {
            // Missing, unreadable or damaged: see the remarks.
            return null;
        }
    }

    /// <summary>Replaces the saved choices with <paramref name="choices"/>.</summary>
    internal void Save(ExportChoices choices)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var root = new XElement(nameof(ExportChoices),
                new XElement(nameof(ExportChoices.Folder), choices.Folder ?? string.Empty),
                new XElement(nameof(ExportChoices.RelativeTime), choices.RelativeTime),
                new XElement(nameof(ExportChoices.Average), choices.Average),
                new XElement(nameof(ExportChoices.AverageWindow), choices.AverageWindow),
                choices.FileType is { } type ? new XElement(nameof(ExportChoices.FileType), type) : null);
            AppDataFile.WriteAtomically(path, root.Save);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not save the export choices to '{path}'.");
        }
    }
}
