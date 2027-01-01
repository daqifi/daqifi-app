using System.IO;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Daqifi.Desktop.Exporter;

/// <summary>
/// Writes an SD card log from a device straight to a CSV file, with no session in the app's
/// database (#334). Before this, a user who wanted only the CSV had to import the log, export the
/// session, and delete it.
/// </summary>
/// <remarks>
/// <para>The CSV must name, scale and label every column as an import followed by an export does:
/// the channel numbers from the app's record of the log (#777, #792), raw counts labelled as raw
/// counts (#801), the NaN and digital-channel rules of the import, and the header row of the
/// Export dialog (#805). So this runs the import and the export themselves, unchanged, against a
/// private database file in a new temp folder, and deletes the folder when it is done. A copy of
/// those rules beside the import would drift from it.</para>
/// <para>Core 2.0's <c>SdCardLogSessionExtensions.AsSampleSource</c> is not used. It names the
/// analog values by position (<c>AI0</c>, <c>AI1</c>, ...), so a log of AI5 exports as AI0; it puts
/// the digital port in one <c>DIO</c> column as a number, not one column per line; it makes one
/// column per analog port the parse configuration states (16 for a Nyquist 1), most of them empty;
/// and it heads the columns with its channel keys, not the app's headers.</para>
/// </remarks>
internal sealed class SdCardCsvExporter
{
    private readonly IAppLogger _logger;
    private readonly SdCardLogChannelStore? _channelStore;
    private readonly TimeSpan _downloadStallTimeout;
    private readonly string _workRoot;

    /// <param name="logger">Where the import and the export log; <see cref="AppLogger.Instance"/> when null.</param>
    /// <param name="channelStore">The app's record of the channels of each log; the app's own when null.</param>
    /// <param name="downloadStallTimeout">The import's download stall timeout; its default when null.</param>
    /// <param name="workRoot">Where the private database's folder is made; the temp folder when null.</param>
    internal SdCardCsvExporter(
        IAppLogger? logger = null,
        SdCardLogChannelStore? channelStore = null,
        TimeSpan? downloadStallTimeout = null,
        string? workRoot = null)
    {
        _logger = logger ?? AppLogger.Instance;
        _channelStore = channelStore;
        _downloadStallTimeout = downloadStallTimeout ?? SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT;
        _workRoot = workRoot ?? Path.GetTempPath();
    }

    /// <summary>The start of the name of the private database's folder.</summary>
    internal const string WorkFolderPrefix = "daqifi-sd-csv-";

    /// <summary>
    /// Downloads <paramref name="fileName"/> from <paramref name="device"/> and writes it as CSV to
    /// <paramref name="csvPath"/>, with the later logs of the same recording when <paramref name="laterParts"/> names them.
    /// </summary>
    /// <returns>
    /// What the import said about the log. When <see cref="SdCardImportResult.SessionPersisted"/> is
    /// false (a log with no samples, for example), no file was written. Nor when a later log could not be downloaded
    /// (<see cref="SdCardImportResult.LaterPartFailure"/>): a part must not replace a CSV that has all of the recording.
    /// </returns>
    /// <exception cref="Exception">Every failure of the import, unchanged, so the caller can classify it.</exception>
    internal async Task<SdCardImportResult> ExportAsync(
        IStreamingDevice device,
        string fileName,
        string csvPath,
        IProgress<ImportProgress>? progress,
        CancellationToken ct,
        IReadOnlyList<string>? laterParts = null)
    {
        var folder = Path.Combine(_workRoot, WorkFolderPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var contexts = new PrivateContexts(Path.Combine(folder, "export.db"));
            using (var context = contexts.CreateDbContext())
            {
                // Not DatabaseMigrator: it clears every SQLite pool in the process, and the app's own
                // database can be in use (a recording) while this runs.
                await context.Database.MigrateAsync(ct);
            }

            var result = await new SdCardSessionImporter(contexts, _downloadStallTimeout, _logger, _channelStore)
                .ImportFromDeviceAsync(device, fileName, progress, ct, laterParts);
            if (!result.SessionPersisted || result.LaterPartFailure is not null)
            {
                return result;
            }

            // The log is read, and the file is not written yet: no percentage, so the bar moves.
            progress?.Report(new ImportProgress(result.SamplesImported, null));

            // Read back from the database: the import updates its own copy of the session on the UI
            // thread later, and the raw-counts flag on it decides the unit in the header.
            LoggingSession session;
            using (var context = contexts.CreateDbContext())
            {
                session = await context.Sessions.AsNoTracking().SingleAsync(s => s.ID == result.Session.ID, ct);
            }

            new OptimizedLoggingSessionExporter(contexts).ExportLoggingSession(
                session, csvPath, exportRelativeTime: false, progress: null!, ct, sessionIndex: 0, totalSessions: 1);
            _logger.Information($"Exported '{fileName}' from device {device.DeviceSerialNo} to CSV: {result.SamplesImported} sample(s)");
            return result;
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex)
            {
                _logger.Warning($"Could not delete the temporary folder '{folder}' of an SD card CSV export: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Contexts on the private database. Not pooled, so no connection holds the file open after it
    /// is disposed and the folder can be deleted at once.
    /// </summary>
    private sealed class PrivateContexts(string databasePath) : IDbContextFactory<LoggingContext>
    {
        private readonly DbContextOptions<LoggingContext> _options = new DbContextOptionsBuilder<LoggingContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString())
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        public LoggingContext CreateDbContext() => new(_options);
    }
}
