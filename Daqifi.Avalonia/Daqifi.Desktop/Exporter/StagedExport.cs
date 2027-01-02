using System.IO;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Exporter;

/// <summary>Writes the file of one session so that it appears at its path in one step, complete, or not at all.</summary>
internal static class StagedExport
{
    /// <param name="write">
    /// Writes all of the file from <paramref name="source"/>. It runs a second time, on an empty stream, when a row has a
    /// channel that the session does not list (<see cref="UnlistedChannelException"/>).
    /// </param>
    /// <returns>False when the session has no samples. Then there is no file.</returns>
    public static async Task<bool> WriteAsync(
        LoggingSessionSampleSource source, string path, bool replaceExisting, Func<Stream, Task> write, CancellationToken cancellationToken)
    {
        if (source.LoadChannels(cancellationToken, fromChannelLists: true).Count == 0) { return false; }

        // Beside the destination: the last step is then a rename, not a second copy.
        var staging = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, "daqifi-exporting-" + Path.GetRandomFileName());
        try
        {
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 20))
            {
                try
                {
                    await write(output).ConfigureAwait(false);
                }
                catch (UnlistedChannelException)
                {
                    // As in the CSV export.
                    source.ScanChannelsAgain(cancellationToken);
                    output.SetLength(0);
                    await write(output).ConfigureAwait(false);
                }
            }

            if (replaceExisting) { File.Move(staging, path, overwrite: true); }
            else { OptimizedLoggingSessionExporter.PublishWithoutReplacing(staging, path); }

            return true;
        }
        catch (Exception ex) when (DestinationFailureClassifier.TooLongForDrive(ex, staging, path) is { } tooLong)
        {
            throw tooLong;
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception ex) { AppLogger.Instance.Warning(ex, $"Could not remove the partial export file '{staging}'."); }
        }
    }
}
