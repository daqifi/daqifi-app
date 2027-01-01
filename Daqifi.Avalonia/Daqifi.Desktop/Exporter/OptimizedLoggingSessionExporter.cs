using System.IO;
using System.Text;
using Daqifi.Core.Export;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Daqifi.Desktop.Exporter;

/// <summary>
/// Thin desktop adapter around <see cref="CsvExporter"/>: builds an
/// <see cref="ISampleSource"/> from a <see cref="LoggingSession"/>, maps
/// desktop options into <see cref="CsvExportOptions"/>, and folds per-session
/// progress into the multi-session percentage the dialog expects.
/// </summary>
public class OptimizedLoggingSessionExporter
{
    #region Constants
    private const int BUFFER_SIZE = 1024 * 1024; // 1MB buffer for file writes

    /// <summary>
    /// Names the file an export is written to before it is moved into place: this prefix plus
    /// <see cref="Path.GetRandomFileName"/>, in the destination's own folder — e.g.
    /// <c>daqifi-exporting-u3wp2sza.3vz</c>.
    /// <para>In that folder, not the system temp directory, because
    /// <see cref="File.Move(string, string, bool)"/> is only a rename — atomic, and no second copy of
    /// a large CSV — when both paths are on the same volume.</para>
    /// <para>Random, because this method both TRUNCATES and DELETES that path: a predictable name
    /// would let an export destroy a file the app did not write, and would let two exports of one
    /// destination clobber each other's staged rows — the very failure staging exists to prevent.</para>
    /// <para>A fixed-length name of its own rather than the destination's name with something appended:
    /// a destination whose file name is already near the file system's 255-byte limit is perfectly
    /// legal and used to export fine, and extending it would push the staging file over and fail an
    /// export that previously worked. The prefix is there so a human who finds one knows what it is.</para>
    /// </summary>
    private const string StagingPrefix = "daqifi-exporting-";
    #endregion

    #region Static State
    // CsvExporter is stateless and ships from a sibling library that isn't registered with our DI
    // container. Caching one instance avoids re-allocating per export without forcing every caller
    // to inject it.
    private static readonly CsvExporter SharedCsvExporter = new();
    #endregion

    #region Private Fields
    private readonly AppLogger _appLogger = AppLogger.Instance;
    // Core 2.0 takes the delimiter as one character. The setting only ever holds one of the
    // single-character CsvDelimiterOptions (it is validated on the way in), so its first character
    // is the whole delimiter.
    private readonly char _delimiter = DaqifiSettings.Instance.CsvDelimiter[0];
    private readonly IDbContextFactory<LoggingContext>? _loggingContext;
    #endregion

    #region Properties
    /// <summary>
    /// The zone of the stored clock readings of a session that does not store its UTC offset (<see cref="ZoneAtStart"/>).
    /// The machine's zone in the app. A test sets a fixed zone, so its result does not depend on the
    /// zone of the machine that runs it.
    /// </summary>
    internal TimeZoneInfo LocalZone { get; init; } = TimeZoneInfo.Local;
    #endregion

    #region Constructors
    /// <summary>
    /// Creates an exporter that resolves its <see cref="LoggingContext"/> factory from
    /// <see cref="App.ServiceProvider"/>. Used in production where DI is wired up.
    /// </summary>
    public OptimizedLoggingSessionExporter()
    {
        if (App.ServiceProvider != null)
        {
            _loggingContext = App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>();
        }
    }

    /// <summary>
    /// Creates an exporter with an explicit <see cref="LoggingContext"/> factory. Used in tests
    /// that spin up a temp SQLite database.
    /// </summary>
    public OptimizedLoggingSessionExporter(IDbContextFactory<LoggingContext> loggingContext)
    {
        _loggingContext = loggingContext;
    }
    #endregion

    #region Public Methods
    /// <summary>
    /// Exports every sample in <paramref name="loggingSession"/> as one CSV row per timestamp.
    /// </summary>
    /// <param name="loggingSession">Session to export. May carry an in-memory <c>DataSamples</c>
    /// collection (test path) or just an <c>ID</c> the EF context will look up (production path).</param>
    /// <param name="filepath">Absolute path to the output CSV file.</param>
    /// <param name="exportRelativeTime">When true, the time column is seconds-since-first-sample; otherwise ISO 8601.</param>
    /// <param name="progress">Optional progress sink reporting overall percentage across all sessions.</param>
    /// <param name="cancellationToken">Token that aborts the export.</param>
    /// <param name="sessionIndex">Zero-based index of this session within a multi-session export.</param>
    /// <param name="totalSessions">Total number of sessions in this export run.</param>
    /// <param name="replaceExisting">False to leave a file already at <paramref name="filepath"/> as it is and fail instead; see <see cref="RunExport"/>.</param>
    /// <returns>
    /// <c>true</c> when the CSV was written; <c>false</c> when the session held no data to export, in
    /// which case nothing was written and the destination still holds whatever it held before.
    /// <para>This used to return <c>void</c>, which made "declined to run" indistinguishable from
    /// "ran and wrote the file" to the only caller that reports the outcome — so the export dialog
    /// showed a green tick and "Export complete" over an empty folder (issue #312).</para>
    /// </returns>
    /// <remarks>
    /// A failure is thrown, and NOT logged here. This overload is the desktop export path, and its
    /// sole caller (<c>ExportDialogViewModel</c>) needs the failure to report a truthful result, so
    /// it catches it, and it logs it once at the level the failure deserves. This method used to log
    /// at Error as well, so each failure was two Sentry events, and a destination fault that the
    /// dialog logs at Warning was still one (issue #683). The Try* overload keeps swallowing (returns
    /// false) for mobile, so it still logs for itself.
    /// </remarks>
    public bool ExportLoggingSession(LoggingSession loggingSession, string filepath, bool exportRelativeTime,
        IProgress<int> progress, CancellationToken cancellationToken, int sessionIndex, int totalSessions,
        bool replaceExisting = true) =>
        WriteCsv(loggingSession, filepath, exportRelativeTime, averageWindow: null,
            progress, cancellationToken, sessionIndex, totalSessions, replaceExisting);

    /// <summary>
    /// As <see cref="ExportLoggingSession"/>, but folds a FAILURE into the same false its sibling
    /// uses for "nothing to export", instead of throwing. The mobile
    /// export reports a per-session count to the user, so it needs a truthful
    /// signal for a mid-export failure (disk full, a transient DB/IO error after rows have already
    /// flushed) rather than an exception to catch around every session. The destination is safe
    /// either way — <see cref="RunExport"/> stages the CSV and moves it into place only on success —
    /// so false means "the destination still holds whatever it held before", never "the destination
    /// is now half a file". Returns false on any failure (logged);
    /// <see cref="OperationCanceledException"/> still propagates.
    /// </summary>
    public bool TryExportLoggingSession(LoggingSession loggingSession, string filepath, bool exportRelativeTime,
        IProgress<int> progress, CancellationToken cancellationToken, int sessionIndex, int totalSessions)
    {
        try
        {
            return WriteCsv(loggingSession, filepath, exportRelativeTime, averageWindow: null,
                progress, cancellationToken, sessionIndex, totalSessions);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex,
                $"Exception in TryExportLoggingSession (sessionId={loggingSession?.ID}, filepath={filepath}, relativeTime={exportRelativeTime})");
            return false;
        }
    }

    /// <summary>
    /// Exports one averaged row for each <paramref name="averageQuantity"/> rows (timestamps) of
    /// the all-samples export: each cell is the mean of that channel over the window, and the time
    /// is the time of the window's last row. Trailing partial windows are flushed (a behavior change
    /// vs the legacy implementation, which silently dropped them).
    /// </summary>
    /// <param name="session">Session to export.</param>
    /// <param name="filepath">Absolute path to the output CSV file.</param>
    /// <param name="averageQuantity">Window size in rows (timestamps) — the dialog's "N". Must be 1 or more.</param>
    /// <param name="exportRelativeTime">When true, the time column is seconds-since-first-sample; otherwise ISO 8601.</param>
    /// <param name="progress">Optional progress sink reporting overall percentage across all sessions.</param>
    /// <param name="cancellationToken">Token that aborts the export.</param>
    /// <param name="sessionIndex">Zero-based index of this session within a multi-session export.</param>
    /// <param name="totalSessions">Total number of sessions in this export run.</param>
    /// <param name="replaceExisting">False to leave a file already at <paramref name="filepath"/> as it is and fail instead; see <see cref="RunExport"/>.</param>
    /// <returns>As <see cref="ExportLoggingSession"/>: whether the CSV was written.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="averageQuantity"/> is not positive.</exception>
    /// <remarks>
    /// <paramref name="averageQuantity"/> is an <c>int</c> rather than the upstream <c>double</c>
    /// used by the WPF app: the value came in from the dialog as an int, was
    /// immediately truncated by a cast, and the only thing the wider type could express was a
    /// fractional window that silently became a different one — 0.5 becoming a window of 0 being the
    /// worst of them. The narrower parameter deletes the cast and the case together.
    /// <para>A failure is thrown and not logged here, for the reason given on
    /// <see cref="ExportLoggingSession"/>.</para>
    /// </remarks>
    public bool ExportAverageSamples(LoggingSession session, string filepath, int averageQuantity,
        bool exportRelativeTime, IProgress<int> progress, CancellationToken cancellationToken, int sessionIndex, int totalSessions,
        bool replaceExisting = true)
    {
        // Thrown, not logged-and-returned, so it reaches the caller unchanged. A window of zero or
        // less cannot produce a single row, and the bare `return` this used to do was
        // indistinguishable from a finished export: the dialog reported "Export complete" over an
        // empty folder (issue #312). The dialog now refuses to start such an export at all, so
        // arriving here at all is a caller bug — which is what this exception is for.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(averageQuantity);

        return WriteCsv(session, filepath, exportRelativeTime, averageQuantity,
            progress, cancellationToken, sessionIndex, totalSessions, replaceExisting);
    }
    #endregion

    #region Private Helpers
    /// <summary>
    /// The one place that answers "did this export write its file?", so the three public entry
    /// points cannot drift apart on it: builds the session's sample source and runs the export, or
    /// returns false — having touched neither the destination nor anything beside it — when there is
    /// no source to build. It is also the one place that builds the <see cref="CsvExportOptions"/>.
    /// </summary>
    private bool WriteCsv(LoggingSession session, string filepath, bool relativeTime, int? averageWindow,
        IProgress<int> progress, CancellationToken cancellationToken, int sessionIndex, int totalSessions,
        bool replaceExisting = true)
    {
        var source = TryBuildSource(session, cancellationToken);
        if (source == null)
        {
            return false;
        }

        // Relative times need no zone, so the first time is not read for them.
        var zone = relativeTime ? LocalZone : ZoneAtStart(source);

        CsvExportOptions Options() => new()
        {
            Delimiter = _delimiter,
            UseRelativeTime = relativeTime,
            // Core counts the window in timestamps, which are the rows of the All Samples export
            // (daqifi-core#1184), so the dialog's N goes to it unchanged. One row is the All Samples
            // export itself (issue #997).
            AverageWindow = averageWindow == 1 ? null : averageWindow,
            TimeZone = zone,
            ColumnHeader = CsvColumnHeaders.For(source.Channels, source.LoadDeviceMetadata(), source.ValueUnit),
        };

        try
        {
            RunExport(source, filepath, Options(), progress, cancellationToken, sessionIndex, totalSessions, replaceExisting);
        }
        catch (UnlistedChannelException ex)
        {
            // The columns came from the session's channel lists, and a row has a channel they do not
            // name (see LoggingSessionSampleSource.ListedChannelsFromFirstRows). RunExport discarded
            // the file it staged. Export again with the channels of every row.
            _appLogger.Information($"Export of session {session.ID}: {ex.Message} Exporting with the channels of every row.");
            source.ScanChannelsAgain(cancellationToken);
            RunExport(source, filepath, Options(), progress, cancellationToken, sessionIndex, totalSessions, replaceExisting);
        }

        return true;
    }

    /// <summary>
    /// A zone with one UTC offset for every row of the file (<see cref="LoggingSessionSampleSource.UtcOffsetAtStart"/>).
    /// </summary>
    /// <remarks>
    /// A stored time is the clock reading of the start of the stream plus the time since then, so it
    /// does not follow a daylight-saving change during the recording. Core looks up the offset of
    /// each reading, which put every row after the change one hour off. With no stored offset, a file is wrong when this
    /// computer is in another zone than at the recording, and for a recording that starts in the first pass of the
    /// repeated autumn hour, which gets the offset of the second.
    /// </remarks>
    private TimeZoneInfo ZoneAtStart(LoggingSessionSampleSource source)
    {
        if (source.UtcOffsetAtStart(LocalZone) is not { } offset)
        {
            return LocalZone;
        }

        return TimeZoneInfo.CreateCustomTimeZone("Session start", offset, null, null);
    }

    /// <summary>
    /// Builds the appropriate <see cref="ISampleSource"/> for this session, or
    /// returns null if there is no usable data source. Mirrors the legacy
    /// "no file when there are no channels" behavior so empty sessions don't
    /// produce empty CSVs.
    /// </summary>
    /// <remarks>
    /// The channels are read here, with <paramref name="cancellationToken"/>, so Cancel stops the
    /// read. Core reads <see cref="ISampleSource.Channels"/> from the cache afterwards.
    /// </remarks>
    private LoggingSessionSampleSource? TryBuildSource(LoggingSession loggingSession, CancellationToken cancellationToken)
    {
        LoggingSessionSampleSource source;
        if (loggingSession.DataSamples?.Any() == true)
        {
            source = new LoggingSessionSampleSource(loggingSession, loggingSession.DataSamples);
        }
        else if (_loggingContext != null)
        {
            source = new LoggingSessionSampleSource(loggingSession, _loggingContext);
        }
        else
        {
            _appLogger.Warning("No data source available for export");
            return null;
        }

        if (source.LoadChannels(cancellationToken, fromChannelLists: true).Count == 0)
        {
            return null;
        }

        return source;
    }

    /// <param name="replaceExisting">
    /// False when the user did not agree to replace a file at <paramref name="filepath"/>: the final
    /// move then fails with an <see cref="IOException"/> if a file is there by the time the export
    /// finishes — one that appeared after the dialog's checks, during a long export, say — and that
    /// file is left as it was (review of PR #722).
    /// </param>
    private static void RunExport(LoggingSessionSampleSource source, string filepath, CsvExportOptions options,
        IProgress<int> progress, CancellationToken cancellationToken, int sessionIndex, int totalSessions,
        bool replaceExisting)
    {
        // Fold the [0..100] per-session progress that core reports into the
        // overall (sessionIndex + p/100) * (100/totalSessions) shape the dialog
        // already binds to. Match the legacy ceiling so we never exceed 100.
        IProgress<int>? wrappedProgress = null;
        if (progress != null && totalSessions > 0)
        {
            wrappedProgress = new Progress<int>(p =>
            {
                var bounded = Math.Min(100, Math.Max(0, p));
                var overall = (int)((sessionIndex + bounded / 100.0) * (100.0 / totalSessions));
                progress.Report(overall);
            });
        }

        // Write-rename, NOT a write in place: stage the CSV beside the destination and move it over
        // only once the export has finished. Opening the destination itself (append: false) truncates
        // it the instant the stream is created — before the first row, and before the first
        // cancellation checkpoint — so a Cancel click destroyed the complete CSV the user had exported
        // earlier, and the dialog says nothing at all about a cancel (issue #236). The rename also
        // covers a mid-write failure and a crash: until it runs, the destination is the user's file.
        // GetDirectoryName is null only for a root path, which no destination file can be; an empty
        // string (a bare relative file name) resolves against the same working directory the
        // destination would, so the two stay on one volume either way.
        var stagingPath = Path.Combine(
            Path.GetDirectoryName(filepath) ?? string.Empty,
            StagingPrefix + Path.GetRandomFileName());

        // Opened OUTSIDE the cleanup below, and with CreateNew rather than Create: the staging file
        // has to be one this call brought into existence, so that truncating it and deleting it can
        // never reach a file the app did not write. If this open fails, nothing of ours is on disk
        // and there is correspondingly nothing to clean up.
        var staging = File.Open(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        try
        {
            // The first report of this session, sent when Core is about to write its rows. The export
            // dialog shows "Preparing…" until a report comes (#1248). Core sends its first one only
            // after thousands of rows. The channels are read already (TryBuildSource). The count that
            // Core asks for when it has a progress sink (wrappedProgress, built under this same
            // condition) is read here, because it can take seconds for a session that has no stored
            // count; the source caches it for Core. The report goes to the caller's sink directly,
            // not through the wrapper above, so it arrives before any report of Core's.
            if (progress != null && totalSessions > 0)
            {
                source.GetSampleCountAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
                progress.Report((int)(sessionIndex * (100.0 / totalSessions)));
            }

            using (var writer = new StreamWriter(staging, Encoding.UTF8, BUFFER_SIZE))
            {
                SharedCsvExporter.ExportAsync(source, writer, options, wrappedProgress, cancellationToken)
                    .GetAwaiter()
                    .GetResult();
            }

            if (replaceExisting)
            {
                File.Move(stagingPath, filepath, overwrite: true);
            }
            else
            {
                PublishWithoutReplacing(stagingPath, filepath);
            }
        }
        catch (Exception ex)
        {
            // Release the handle before unlinking — Windows refuses to delete an open file, and the
            // writer above has not closed the stream if constructing the writer is what failed.
            // Stream.Dispose is idempotent, so the ordinary path double-disposing is a no-op.
            staging.Dispose();
            var tooLong = DestinationFailureClassifier.TooLongForDrive(ex, stagingPath, filepath);
            DiscardStagedExport(stagingPath);
            if (tooLong != null) { throw tooLong; }

            throw;
        }
    }

    /// <summary>
    /// Moves the finished <paramref name="stagingPath"/> to <paramref name="filepath"/> only if no
    /// file is there, and throws <see cref="IOException"/> otherwise, leaving that file as it was.
    /// The name appears in one step, already holding the whole CSV.
    /// </summary>
    /// <remarks>
    /// <para><c>File.Move(..., overwrite: false)</c> is not enough on macOS and Linux: .NET 10 checks
    /// that the destination is absent and then renames (measured in 10.0.11's
    /// <c>FileSystem.MoveFile</c>), and a rename replaces. Two exports finishing together on one free
    /// name could both pass the check, and the second replaced the first. Claiming the name first
    /// with an empty <see cref="FileMode.CreateNew"/> file fixed that, but showed an empty file at
    /// the final name until the rename, which a folder importer could read (both from the review of
    /// PR #722).</para>
    /// <para>So on macOS and Linux this makes a hard link (<c>link(2)</c>): the new name points at the
    /// finished staging file, and the call fails with <c>EEXIST</c> if the name is taken. It is one
    /// operation, so it cannot replace a file, and nothing sees the name before its content. The
    /// staging name is then removed. On Windows, <c>File.Move</c> without overwrite is already one
    /// such operation (<c>MoveFileEx</c> without <c>MOVEFILE_REPLACE_EXISTING</c>).</para>
    /// <para>A file system with no hard links (FAT and exFAT, as on many USB sticks) falls back to the
    /// exclusive claim: still never a replace, but an empty file is visible for a moment.</para>
    /// </remarks>
    internal static void PublishWithoutReplacing(string stagingPath, string filepath)
    {
        if (OperatingSystem.IsWindows())
        {
            File.Move(stagingPath, filepath, overwrite: false);
            return;
        }

        if (HardLink.Create(stagingPath, filepath, out var errno))
        {
            // Published. The staging name is only a second name for the same file now, so failing to
            // remove it must not turn a written export into a reported failure.
            DiscardStagedExport(stagingPath);
            return;
        }

        if (errno == HardLink.EEXIST)
        {
            throw new IOException($"Could not publish the export: '{filepath}' already exists.");
        }

        PublishThroughClaim(stagingPath, filepath);
    }

    /// <summary>
    /// The fallback of <see cref="PublishWithoutReplacing"/> where hard links are not supported:
    /// claim the name with one exclusive create, then rename the staging file over the empty claim.
    /// If the rename fails, the claim is removed, but only while it is still empty.
    /// </summary>
    private static void PublishThroughClaim(string stagingPath, string filepath)
    {
        new FileStream(filepath, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
        try
        {
            File.Move(stagingPath, filepath, overwrite: true);
        }
        catch
        {
            try
            {
                if (new FileInfo(filepath).Length == 0) { File.Delete(filepath); }
            }
            catch
            {
                // Best effort, as for the staging file: the move's failure is what gets reported.
            }

            throw;
        }
    }

    /// <summary>
    /// Removes the staging file this export created. Best effort on purpose: this runs while the real
    /// failure — or the user's cancellation — is unwinding, and the caller must see THAT, not whatever
    /// the cleanup hit. Hence the deliberately unfiltered catch: a narrower one lets an unexpected
    /// exception type escape and REPLACE the exception being reported.
    /// <para>Nothing sweeps up a staging file orphaned by a hard crash, which is the one case no
    /// <c>catch</c> reaches. That is deliberate: a sweep could not tell a dead file from another
    /// export's in-flight one, and deleting a path this call did not create is exactly what the
    /// random name exists to rule out. An orphan is inert and named so a human can recognise it.</para>
    /// </summary>
    private static void DiscardStagedExport(string stagingPath)
    {
        try
        {
            // File.Delete is a no-op when the file was never created (e.g. the staging open itself
            // failed), so there is nothing to check first.
            File.Delete(stagingPath);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not remove the partial export file '{stagingPath}'.");
        }
    }
    #endregion
}
