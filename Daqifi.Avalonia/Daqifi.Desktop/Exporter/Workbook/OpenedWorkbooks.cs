using System.IO;
using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.Exporter.Workbook;

/// <summary>
/// The workbooks that "Open in spreadsheet" made since the app started, so that a second click on a session opens
/// its file again and does not fill the folder with copies.
/// </summary>
internal sealed class OpenedWorkbooks
{
    private readonly Dictionary<Guid, (string Path, DateTime Written, long Bytes, string Name, long? Samples)> _files = [];

    /// <summary>
    /// The file of <paramref name="session"/>, or null when there is none, when somebody changed or moved it, or when
    /// the session has another name or more samples now.
    /// </summary>
    public string? Find(LoggingSession session)
    {
        if (session.RecordingId is not { } id || !_files.TryGetValue(id, out var file)) { return null; }

        var info = new FileInfo(file.Path);
        return info.Exists && info.LastWriteTimeUtc == file.Written && info.Length == file.Bytes
               && file.Name == session.Name && file.Samples == session.SampleCount
            ? file.Path
            : null;
    }

    public void Remember(LoggingSession session, string path)
    {
        var info = new FileInfo(path);
        if (session.RecordingId is not { } id || !info.Exists) { return; }

        _files[id] = (path, info.LastWriteTimeUtc, info.Length, session.Name, session.SampleCount);
    }
}
