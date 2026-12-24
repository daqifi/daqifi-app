// Avalonia-only: no upstream counterpart, so no @port marker.

using System.IO;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Exporter.SharedPage;

/// <summary>
/// Exports a stored session as one HTML file (<see cref="SharedPageWriter"/>). It reads the session
/// through <see cref="LoggingSessionSampleSource"/>, the reader of the CSV export.
/// </summary>
public sealed class SharedPageExporter(IDbContextFactory<LoggingContext> contexts)
{
    /// <summary>The zone of a session that does not store its UTC offset. A test sets a fixed one.</summary>
    internal TimeZoneInfo LocalZone { get; init; } = TimeZoneInfo.Local;

    /// <summary>The largest file. A test sets a small one.</summary>
    internal long MaxBytes { get; init; } = SharedPageOptions.DEFAULT_MAX_BYTES;

    /// <summary>
    /// Writes the page of <paramref name="session"/> to <paramref name="path"/>. The file appears there in
    /// one step at the end, so a failure or a cancel leaves what was there before.
    /// </summary>
    /// <returns>What was written, or null when the session has no samples.</returns>
    /// <exception cref="SharedPageTooLongException">The page got larger than the limit. No file is left.</exception>
    public async Task<SharedPageResult?> ExportAsync(
        LoggingSession session, string path, bool includeBoard, bool replaceExisting,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        var source = Source(session, cancellationToken);
        if (source.Channels.Count == 0) { return null; }

        // Beside the destination: the last step is then a rename, not a second copy.
        var name = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, "daqifi-exporting-" + Path.GetRandomFileName());
        var scratchName = name + ".parts";
        try
        {
            SharedPageResult? result;
            await using (var scratch = new FileStream(scratchName, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            await using (var output = new FileStream(name, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 20))
            {
                try
                {
                    result = await Writer(source, session, includeBoard).WriteAsync(output, scratch, progress, cancellationToken).ConfigureAwait(false);
                }
                catch (UnlistedChannelException)
                {
                    // As in the CSV export: a row has a channel that the session does not list.
                    source.ScanChannelsAgain(cancellationToken);
                    scratch.SetLength(0);
                    output.SetLength(0);
                    result = await Writer(source, session, includeBoard).WriteAsync(output, scratch, progress, cancellationToken).ConfigureAwait(false);
                }
            }

            if (result == null) { return null; }

            if (replaceExisting) { File.Move(name, path, overwrite: true); }
            else { OptimizedLoggingSessionExporter.PublishWithoutReplacing(name, path); }

            return result;
        }
        finally
        {
            Discard(scratchName);
            Discard(name);
        }
    }

    /// <summary>The size that the page will have; see <see cref="SharedPageWriter.EstimateBytesAsync"/>.</summary>
    private async Task<long?> EstimateBytesAsync(LoggingSessionSampleSource source, LoggingSession session, CancellationToken cancellationToken)
    {
        try
        {
            return await Writer(source, session, includeBoard: false).EstimateBytesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (UnlistedChannelException)
        {
            source.ScanChannelsAgain(cancellationToken);
            return await Writer(source, session, includeBoard: false).EstimateBytesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>What the page of <paramref name="session"/> will say, for the export dialog. Null when it has no samples.</summary>
    public async Task<SharedPageContents?> DescribeAsync(LoggingSession session, CancellationToken cancellationToken = default)
    {
        var source = Source(session, cancellationToken);
        if (source.Channels.Count == 0 || source.FirstTimestampTicks() is not { } first) { return null; }

        var start = new DateTime(first);
        var stored = source.LoadDeviceMetadata();
        var boards = source.Channels
            .Select(c => (Name: c.DeviceName, Serial: c.DeviceSerialNumber ?? string.Empty))
            .Distinct()
            .Select(b => new SharedPageBoard(
                stored.FirstOrDefault(m => string.Equals(m.DeviceSerialNo ?? string.Empty, b.Serial, StringComparison.Ordinal))?.ShownLabel
                    ?? Device.DeviceLabels.ForStored(b.Name, b.Serial),
                b.Name, b.Serial))
            .ToList();

        return new SharedPageContents(
            session.Name,
            start,
            source.UtcOffsetAtStart(LocalZone) ?? TimeSpan.Zero,
            source.Channels.Select(c => c.ChannelName).Distinct(StringComparer.Ordinal).ToList(),
            source.Channels.Count,
            boards,
            await EstimateBytesAsync(source, session, cancellationToken).ConfigureAwait(false),
            MaxBytes);
    }

    private LoggingSessionSampleSource Source(LoggingSession session, CancellationToken cancellationToken)
    {
        var source = new LoggingSessionSampleSource(session, contexts);
        source.LoadChannels(cancellationToken, fromChannelLists: true);
        return source;
    }

    private SharedPageWriter Writer(LoggingSessionSampleSource source, LoggingSession session, bool includeBoard) =>
        new(source, source.LoadDeviceMetadata(), new SharedPageOptions
        {
            Title = session.Name,
            IncludeBoard = includeBoard,
            UtcOffset = source.UtcOffsetAtStart(LocalZone) ?? TimeSpan.Zero,
            IsIncomplete = session.IsIncompleteImport,
            CsvDelimiter = DaqifiSettings.Instance.CsvDelimiter[0],
            AppVersion = AppVersion.Semantic,
            MaxBytes = MaxBytes,
        });

    private static void Discard(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { AppLogger.Instance.Warning(ex, $"Could not remove the partial export file '{path}'."); }
    }
}
