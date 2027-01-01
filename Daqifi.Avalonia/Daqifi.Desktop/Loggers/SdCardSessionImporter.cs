using System.IO;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels; // SdCardFailureClassifier.ClassifyLocalStorageFault (a full disk is not an Error)
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Loggers;

/// <summary>
/// Imports SD card log files into the local logging database. Extracted as an interface so the
/// ViewModels that drive an import can be unit-tested against a device that fails.
/// </summary>
public interface ISdCardSessionImporter
{
    /// <summary>
    /// Downloads an SD card log file from a connected USB device and imports it.
    /// </summary>
    /// <param name="device">The connected device the log is on.</param>
    /// <param name="fileName">
    /// The log's path on the device, <see cref="Models.SdCardFile.RelativePath"/>: <c>P001/log_….bin</c>
    /// for a log in a bucket folder, which the device does not find by its bare name (#1085). The
    /// session is named from the file name alone.
    /// </param>
    /// <param name="progress">Optional import progress.</param>
    /// <param name="ct">Cancels the import.</param>
    /// <param name="laterParts">
    /// The paths of the later logs of the same recording, in their order and with none missing between them
    /// (<see cref="SdCardLogPart.FollowingPartsOf"/>). They go into the same session, each at its time by the clock of the
    /// device. When one cannot be downloaded, the session has the logs before it, and the result says why
    /// (<see cref="SdCardImportResult.LaterPartFailure"/>).
    /// </param>
    /// <exception cref="SdCardTransferStalledException">
    /// Thrown when the device stops sending data mid-transfer (see
    /// <see cref="SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT"/>). Core's own typed stalls — a
    /// transport that returned an empty read or closed — arrive as the same type.
    /// </exception>
    Task<SdCardImportResult> ImportFromDeviceAsync(
        IStreamingDevice device,
        string fileName,
        IProgress<ImportProgress>? progress = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? laterParts = null);
}

public partial class SdCardSessionImporter : ISdCardSessionImporter
{
    /// <summary>
    /// How many samples accumulate before a batch is committed. Internal rather than private so
    /// the atomicity tests can say "fail after exactly one committed batch" without hard-coding
    /// the number and quietly testing nothing if it ever changes.
    /// </summary>
    internal const int BatchSize = 1000;

    /// <summary>
    /// How many samples the next batch takes. Most of the time of a long import was its commits: at 1,000 samples
    /// each, an hour of 16 inputs at 1 kHz took 120 s, of which 2 s was to read the log. So the batch grows with
    /// the import. Only a crash, or a database that refuses the batch, loses the samples that wait: when the read
    /// fails, they are stored too. Past 10,000 (some hundredths of a second of the import) a larger batch gains little.
    /// </summary>
    /// <param name="written">The samples that are committed.</param>
    internal static int NextBatchSize(long written) => (int)Math.Clamp(written / 10, BatchSize, 10_000);

    private readonly IAppLogger _logger;
    private readonly SdCardLogChannelStore _channelStore;
    private readonly ImportedSessionStore _sessions;
    private readonly IDbContextFactory<LoggingContext> _loggingContext;

    /// <inheritdoc cref="SdCardFileDownloader.DefaultStallTimeout"/>
    internal static readonly TimeSpan DOWNLOAD_STALL_TIMEOUT = SdCardFileDownloader.DefaultStallTimeout;

    private readonly SdCardFileDownloader _downloader;

    /// <summary>
    /// Initializes a new instance of the <see cref="SdCardSessionImporter"/> class.
    /// </summary>
    /// <param name="loggingContext">Factory for the logging database imported samples are written to.</param>
    public SdCardSessionImporter(IDbContextFactory<LoggingContext> loggingContext)
        : this(loggingContext, DOWNLOAD_STALL_TIMEOUT)
    {
    }

    /// <summary>
    /// Test seam: constructs an importer with a shortened download stall timeout so the watchdog
    /// can be exercised without a 90-second unit test, and optionally a logger other than
    /// <see cref="AppLogger.Instance"/> so a test can see which level an outcome was logged at,
    /// and optionally a channel store other than <see cref="SdCardLogChannelStore.Default"/>, and optionally
    /// the format of the stored samples other than the one of the settings.
    /// </summary>
    internal SdCardSessionImporter(
        IDbContextFactory<LoggingContext> loggingContext,
        TimeSpan downloadStallTimeout,
        IAppLogger? logger = null,
        SdCardLogChannelStore? channelStore = null,
        Func<bool>? newRecordingsInChunks = null)
    {
        _logger = logger ?? AppLogger.Instance;
        _downloader = new SdCardFileDownloader(downloadStallTimeout);
        _channelStore = channelStore ?? SdCardLogChannelStore.Default;
        _sessions = newRecordingsInChunks is null
            ? new ImportedSessionStore(loggingContext, _logger)
            : new ImportedSessionStore(loggingContext, _logger) { NewRecordingsInChunks = newRecordingsInChunks };
        _loggingContext = loggingContext;
    }

    /// <summary>
    /// Imports an SD card log file from a local file path.
    /// </summary>
    /// <param name="filePath">The log, or a CSV export of this app.</param>
    /// <param name="progress">Optional import progress.</param>
    /// <param name="ct">Cancels the import.</param>
    /// <param name="connectedDevices">
    /// The devices that are connected now, which can give the board of the log its name (#1424).
    /// </param>
    public async Task<SdCardImportResult> ImportFromFileAsync(
        string filePath,
        IProgress<ImportProgress>? progress = null,
        CancellationToken ct = default,
        IReadOnlyCollection<IStreamingDevice>? connectedDevices = null)
    {
        _logger.Information($"Starting file import from '{Path.GetFileName(filePath)}'");

        // A CSV that this app exported is not an SD card log: the SD parser skips every row of it
        // and reports an incomplete recording (#1125). It is imported from its own header instead.
        if (CsvExportFile.TryOpen(filePath) is { } export)
        {
            return await ImportCsvExportAsync(filePath, export, progress, ct);
        }

        var feedback = new ParseFeedback();
        var options = new SdCardParseOptions { Progress = feedback, SessionStartTime = SdCardLogPart.Of(filePath)?.RecordingStart };
        var logSession = await SdCardLogFile.ParseFileAsync(filePath, options, ct);

        // No device here, so the only source of the channel numbers is the record this app kept
        // when it started the log (#777). Two boards can give two logs the same name, so the
        // record is used only when the file states the serial of the board that wrote it (the
        // firmware's sd_metadata header does) and that serial matches. A file that states none
        // has no record, and its channel numbers are unknown. The serial is known only once the
        // file is parsed, so a record that fits is passed to a second parse (daqifi-core#1088).
        var fileSerial = logSession.DeviceConfig?.DeviceSerialNumber;
        var recordedChannels = string.IsNullOrWhiteSpace(fileSerial)
            ? null
            : _channelStore.Find(fileSerial, Path.GetFileName(filePath));
        var hints = new ImportChannelHints();
        if (recordedChannels != null)
        {
            (logSession, hints, _) = await ApplyRecordAsync(logSession, recordedChannels,
                analog => SdCardLogFile.ParseFileAsync(filePath, options with { AnalogChannelNumbers = analog }, ct), ct);
        }

        return await ImportSessionAsync(
            logSession, progress, ct, hints with { DeviceLabel = KnownLabelOf(fileSerial, connectedDevices) }, feedback);
    }

    /// <summary>
    /// The name of the board that wrote a file, or <c>null</c> when the app does not know it: the file
    /// must state the serial, and that board is connected or has an earlier session with a label.
    /// </summary>
    private string? KnownLabelOf(string? serial, IReadOnlyCollection<IStreamingDevice>? connectedDevices)
    {
        if (!DeviceSerials.NamesADevice(serial))
        {
            return null;
        }

        var connected = connectedDevices?.FirstOrDefault(device => DeviceSerials.SameDevice(device.DeviceSerialNo, serial));
        return connected?.ShortLabel ?? _sessions.LastLabelOf(serial);
    }

    /// <inheritdoc />
    public async Task<SdCardImportResult> ImportFromDeviceAsync(
        IStreamingDevice device,
        string fileName,
        IProgress<ImportProgress>? progress = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? laterParts = null)
    {
        _logger.Information($"Starting import of '{fileName}' from device {device.DeviceSerialNo}");

        // Read the device's configuration BEFORE the download, while the device is connected, and
        // parse with that snapshot (#548). A DISCONNECT tears the device down at once, but Core
        // lets a download that holds its operation lock run to the end — so read after the
        // download, the configuration was gone and a complete file was parsed as raw counts, with
        // no digital channels and a guessed clock, then saved as Complete. The device builds it
        // with Core's SdCardDeviceConfiguration.FromDevice (#671).
        var deviceConfig = device.GetSdCardParseConfiguration();
        if (deviceConfig == null)
        {
            // No configuration: the device is not connected or is disconnecting, or it reported no
            // analog channels. A file parsed without a configuration keeps raw counts and loses its
            // digital channels, so stop here rather than save a session that only looks imported.
            // This type takes the classifier's "connection lost, reconnect and try again" arm,
            // which is the remedy in each case.
            throw new Daqifi.Core.Device.DeviceNotConnectedException(
                $"Device {device.DeviceSerialNo} is not connected or reported no analog channels, so " +
                $"'{fileName}' cannot be converted to volts. The import was not started.");
        }

        // Also before the download, because a disconnect clears the channels. Only for a sentence to
        // the user: the expressions on the device now are never used for a log, because they can
        // have changed since it was recorded (#1345).
        var deviceHasScaling = device.DataChannels.ToList()
            .Any(channel => channel is { IsAnalog: true, AppliesScaling: true });

        // Also before the download: the name that a recording from this device stores (#1424).
        var deviceLabel = device.ShortLabel;

        var logs = new List<DownloadedLog>();
        try
        {
            logs.Add(await DownloadAsync(device, fileName, progress, ct));
            var laterPartFailure = await DownloadLaterPartsAsync(device, laterParts ?? [], logs, progress, ct);
            progress?.Report(new ImportProgress(0, null)); // The download is over; the parse starts.

            var feedback = new ParseFeedback([.. logs.Select(log => log.Bytes)]);
            var parsed = await ParseDownloadAsync(device, fileName, logs, deviceConfig, feedback, ct);
            var joined = logs.Skip(1).Take(parsed.Logs - 1).Select(log => (log.Path, log.Bytes)).ToList();
            var result = await ImportSessionAsync(
                parsed.Log, progress, ct,
                parsed.Hints with
                {
                    DeviceAnalogPortCount = deviceConfig.AnalogPortCount,
                    DeviceHasScaling = deviceHasScaling,
                    DeviceLabel = deviceLabel,
                    Source = new SdCardLogSource(device.DeviceSerialNo, fileName, logs[0].Bytes) { LaterParts = joined },
                },
                feedback);

            _logger.Information(
                $"Imported '{fileName}'{(joined.Count > 0 ? $" and {joined.Count} later part(s)" : "")} from device " +
                $"{device.DeviceSerialNo}: {result.SamplesImported} sample(s)");
            return result with { LaterParts = [.. joined.Select(part => part.Path)], LaterPartFailure = laterPartFailure };
        }
        finally
        {
            foreach (var log in logs)
            {
                await log.Content.DisposeAsync();
                try
                {
                    File.Delete(log.Content.Name);
                }
                catch (Exception ex)
                {
                    _logger.Warning($"Failed to clean up temp file '{log.Content.Name}': {ex}");
                }
            }
        }
    }

    /// <summary>A log of the card in a temporary file of this computer.</summary>
    /// <param name="Path">The path on the card.</param>
    /// <param name="Name">
    /// The name of the log, and not the temp path, so the parser can read the date from it.
    /// </param>
    /// <param name="Bytes">The size that arrived.</param>
    /// <param name="Content">The temporary file, open. The import closes and deletes it.</param>
    private sealed record DownloadedLog(string Path, string Name, long Bytes, FileStream Content);

    /// <summary>
    /// Downloads the later parts of a recording behind its first log. It ends at the first part that cannot be downloaded,
    /// because the time of a log after a missing one is not known.
    /// </summary>
    /// <returns>
    /// Why it ended early, or <c>null</c>. Only while the device is connected: a lost device or a cancel ends the import, as
    /// with one log.
    /// </returns>
    private async Task<Exception?> DownloadLaterPartsAsync(
        IStreamingDevice device, IReadOnlyList<string> paths, List<DownloadedLog> logs, IProgress<ImportProgress>? progress,
        CancellationToken ct)
    {
        foreach (var path in paths)
        {
            var before = logs.Sum(log => log.Bytes);
            var all = progress is null
                ? null
                : new InlineProgress(report => progress.Report(ImportProgress.Downloading(before + (report.BytesDownloaded ?? 0))));
            try
            {
                logs.Add(await DownloadAsync(device, path, all, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested && device.IsConnected)
            {
                _logger.Warning(ex, $"Could not download '{path}', so the import has only the {logs.Count} log(s) of the recording before it.");
                return ex;
            }
        }

        return null;
    }

    private sealed class InlineProgress(Action<ImportProgress> handler) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => handler(value);
    }

    private async Task<DownloadedLog> DownloadAsync(
        IStreamingDevice device, string fileName, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        var downloadResult = await _downloader.DownloadAsync(device, fileName, progress, ct);

        if (string.IsNullOrEmpty(downloadResult.FilePath))
        {
            // A contract violation, not a device condition: Core's temp-file overload always sets
            // FilePath on the result it returns, and throws otherwise. Left as an unclassified
            // failure on purpose — it keeps the Error/Sentry path, which is where a broken
            // implementation of IStreamingDevice belongs. It is NOT the wedged-SD-subsystem
            // condition it used to be reported as: a device that opens a file and serves nothing is
            // Core's SdCardEmptyTransferException, raised from inside the download call above.
            throw new InvalidOperationException(
                $"The SD card download of '{fileName}' reported success without producing a local file.");
        }

        // Validate the downloaded file is in a temp directory
        if (!Path.GetFullPath(downloadResult.FilePath).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Downloaded file path is not in the expected temp directory.");
        }

        var content = new FileStream(
            downloadResult.FilePath, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 65536, useAsync: true);

        // Log download result for diagnostics
        _logger.Information(
            $"Download complete: FileName='{downloadResult.FileName}', " +
            $"ReportedSize={downloadResult.SizeInBytes}, " +
            $"DiskSize={content.Length}, " +
            $"TempPath='{downloadResult.FilePath}'");

        if (content.Length == 0)
        {
            // A legitimately empty log, not a failure. Core v1.4.0 discriminates the two using
            // the directory listing's reported size (daqifi-core#398 gap 2): a marker-only
            // transfer for a file the listing calls non-empty — or whose listed size is unknown
            // — still raises SdCardEmptyTransferException from inside the download call, so
            // reaching here means the listing itself said 0 bytes. An interrupted logging
            // session routinely leaves such a file on a FAT card; it imports as an empty
            // session rather than failing with advice to power-cycle a device that is fine.
            _logger.Warning(
                $"SD card file '{fileName}' is empty: the device listed it as 0 bytes and served no " +
                "data. Importing it as an empty session.");
        }

        return new DownloadedLog(fileName, downloadResult.FileName, content.Length, content);
    }

    /// <summary>
    /// Parses a downloaded log with the channels that this app recorded when it started the log, and says
    /// what is known about those channels.
    /// </summary>
    /// <param name="device">The device the log came from.</param>
    /// <param name="fileName">The path of the log on the card, the first one of a recording.</param>
    /// <param name="files">The downloaded logs, which are parts of one recording when there is more than one.</param>
    /// <param name="deviceConfig">
    /// The snapshot taken before the download: calibration, resolution and port range, to scale raw ADC
    /// values to volts.
    /// </param>
    /// <param name="feedback">Receives Core's progress reports.</param>
    /// <param name="ct">Cancels the parse.</param>
    /// <remarks>
    /// <para>Which channels the log holds: the record this app kept when it started the log (#777). Core
    /// names each value from it and scales it with that channel's own coefficients (daqifi-core#1088); a log
    /// that names its channels itself wins over it. The channels enabled on the device now are NOT used:
    /// they can have changed since the log, and a wrong guess would rename a channel and change its
    /// calibration.</para>
    /// <para>The record is kept by the log's file name, but two bucket folders can hold one name (#1085). When
    /// the last listing has the name in more than one folder, only a record bound to this path is used. A
    /// record that fits the log is bound to the path here, so a later log of the same name in another folder
    /// cannot take it over.</para>
    /// </remarks>
    /// <returns>The log, what is known about its channels, and how many of <paramref name="files"/> it has.</returns>
    private async Task<(SdCardLogSession Log, ImportChannelHints Hints, int Logs)> ParseDownloadAsync(
        IStreamingDevice device, string fileName, IReadOnlyList<DownloadedLog> files,
        SdCardDeviceConfiguration deviceConfig, ParseFeedback feedback, CancellationToken ct)
    {
        _logger.Information(
            $"Using device config override: FullScaleCount={deviceConfig.FullScaleCount}, " +
            $"AnalogPorts={deviceConfig.AnalogPortCount}, DigitalPorts={deviceConfig.DigitalPortCount}");

        var options = new SdCardParseOptions
        {
            ConfigurationOverride = deviceConfig,
        };
        var logs = files.Count;

        var recorded = _channelStore.Find(device.DeviceSerialNo, fileName, NameIsUnique);
        SdCardLogSession log;
        try
        {
            log = await ParseAsync(options);
        }
        catch (SdCardConfigurationMismatchException mismatch)
        {
            // A card moved to another board: the serial the file states is not this board's
            // (daqifi-core#1100). The reading board's calibration is not the recording
            // board's, so Core refuses the parse. Its message is for a developer, so give the
            // user the refusal and the guidance of SdCardLogFromAnotherDeviceException.
            throw new SdCardLogFromAnotherDeviceException(fileName, mismatch.FileSerialNumber, device.DeviceSerialNo);
        }

        if (recorded != null)
        {
            var (named, recordedHints, fits) = await ApplyRecordAsync(
                log, recorded, analog => ParseAsync(options with { AnalogChannelNumbers = analog }), ct);
            if (fits)
            {
                _channelStore.Bind(device.DeviceSerialNo, fileName, recorded);
            }

            return (named, recordedHints, logs);
        }

        // Two folders hold this name, or the name of the recording this is a part of, and neither
        // record can be tied to this log (#1085, review of PR #1189). The values would be named AI0, AI1, ... and
        // converted with the calibration of those channels, which can be another channel's, so the volts would be
        // wrong and nothing would show it. Keep the raw counts instead, labelled as counts, and
        // say why. Not when the log names its channels, and not when it holds every channel:
        // then the position is the channel number.
        var leafName = Path.GetFileName(fileName);
        var sameNameElsewhere = !NameIsUnique(leafName) || !NameIsUnique(SdCardLogChannelStore.RecordingNameOf(leafName));
        var countsOnly = sameNameElsewhere
            && log.AnalogChannelNumbers is null
            && await AnalogWidthAsync(log, ct) is var observed and > 0
            && observed != deviceConfig.AnalogPortCount;
        if (countsOnly)
        {
            _logger.Warning(
                $"SD card file '{fileName}' has the same name as a log in another folder, and the app " +
                "cannot tell which channels it recorded, so its analog values are kept as raw counts.");
            log = await ParseAsync(options with { ConfigurationOverride = deviceConfig with { FullScaleCount = 0 } });
        }

        return (log, new ImportChannelHints(SameNameInAnotherFolder: countsOnly), logs);

        bool NameIsUnique(string name) => device.SdCardFiles.Count(f =>
            string.Equals(f.FileName, name, StringComparison.OrdinalIgnoreCase)) <= 1;

        async Task<SdCardLogSession> ParseAsync(SdCardParseOptions parseOptions)
        {
            var parts = new List<SdCardLogSession>();
            foreach (var (file, index) in files.Take(logs).Select((file, index) => (file, index)))
            {
                file.Content.Position = 0;
                parts.Add(await SdCardLogFile.ParseAsync(file.Content, file.Name, parseOptions with
                {
                    Progress = feedback.ForLog(index),
                    // Core reads no time from the name of a later part (#1638).
                    SessionStartTime = SdCardLogPart.Of(file.Name)?.RecordingStart,
                }, ct));
            }

            try
            {
                return SdCardLogFile.Join(parts);
            }
            catch (ArgumentException ex) when (parts.Count > 1)
            {
                // Not one recording after all, or no clock to place the later logs with. They stay on the list, and each
                // one can be imported on its own.
                _logger.Warning(ex, $"The logs after '{fileName}' cannot be joined to it, so only that one is imported.");
                logs = 1;
                feedback.KeepOnlyFirst();
                return parts[0];
            }
        }
    }

    /// <summary>
    /// Names the channels of <paramref name="log"/> from the record that this app made when the log was
    /// started, and says whether the record can be the set that wrote it. When it cannot, the values stay
    /// named and scaled by position, and only the digital channels of the record are used.
    /// </summary>
    /// <param name="log">
    /// The log, parsed without the record. Core leaves out the values of an entry that holds fewer than the
    /// channel list it was given (daqifi-core#1272), so a record that is too large would hide the values that
    /// show it does not fit.
    /// </param>
    /// <param name="recorded">The record.</param>
    /// <param name="parseWith">Parses the log again with these analog channel numbers.</param>
    /// <param name="ct">Cancels the import.</param>
    private async Task<(SdCardLogSession Log, ImportChannelHints Hints, bool Fits)> ApplyRecordAsync(
        SdCardLogSession log, SdCardLogChannels recorded,
        Func<IReadOnlyList<int>, Task<SdCardLogSession>> parseWith, CancellationToken ct)
    {
        var hints = new ImportChannelHints(recorded.Digital);
        if (recorded.Analog.Count > 0)
        {
            var width = await AnalogWidthAsync(log, ct);
            if (!RecordFits(width, recorded.Analog))
            {
                LogRecordDoesNotFit(log.FileName, width, recorded.Analog);
                return (log, hints, Fits: false);
            }

            log = await parseWith(recorded.Analog);
        }

        return (log, hints with { Scales = recorded.Scales, Names = recorded.Names, Colors = recorded.Colors }, Fits: true);
    }

    // Progress<T> posts asynchronously and could deliver the last report after the dialog.
    // Core reads the file while Samples is enumerated. Capture each report inline and use
    // the final one, including when a channel-width check causes a second parse.
    /// <param name="sizes">The size of each log of the recording. One log needs none: Core says it.</param>
    internal sealed class ParseFeedback(params long[] sizes) : IProgress<SdCardParseProgress>
    {
        private readonly SdCardParseProgress?[] _latest = new SdCardParseProgress?[Math.Max(1, sizes.Length)];
        private int _count = Math.Max(1, sizes.Length);
        private int _reading;

        /// <summary>The log of a file of its own, or the first one of a recording.</summary>
        public void Report(SdCardParseProgress value) => Report(0, value);

        internal IProgress<SdCardParseProgress> ForLog(int index) => new OneLog(this, index);

        /// <summary>The later logs could not be joined, so what they reported is not about this import.</summary>
        internal void KeepOnlyFirst() => _count = 1;

        /// <summary>A log ends inside of a record.</summary>
        internal bool TruncatedFinalRow => _latest.Take(_count).Any(log => log?.TruncatedFinalRow == true);

        internal int RowsSkipped => _latest.Take(_count).Sum(log => log?.RowsSkipped ?? 0);

        /// <summary>How much of the recording is read, or null when its size is not known.</summary>
        internal int? Percent
        {
            get
            {
                if (_latest[_reading] is not { TotalBytes: > 0 } at) { return null; }
                return _count == 1
                    ? ImportProgress.PercentOf(at.BytesRead, at.TotalBytes)
                    : ImportProgress.PercentOf(sizes.Take(_reading).Sum() + at.BytesRead, sizes.Sum());
            }
        }

        private void Report(int log, SdCardParseProgress value)
        {
            _latest[log] = value;
            _reading = Math.Min(log, _count - 1);
        }

        private sealed class OneLog(ParseFeedback all, int index) : IProgress<SdCardParseProgress>
        {
            public void Report(SdCardParseProgress value) => all.Report(index, value);
        }
    }

    /// <summary>
    /// Core import logic: maps parsed SD card data to desktop entities and bulk-inserts into SQLite.
    /// Internal so tests can drive it with a synthetic <see cref="SdCardLogSession"/>;
    /// production code enters through the file/stream/device methods above.
    /// </summary>
    /// <param name="logSession">The parsed log.</param>
    /// <param name="progress">Receives the running count of samples written.</param>
    /// <param name="ct">Cancels the import.</param>
    /// <param name="hints">What is known about the log's channels (#777), or <c>null</c> for nothing.</param>
    /// <param name="feedback">Core's progress reports for this import, when parsing a file.</param>
    internal async Task<SdCardImportResult> ImportSessionAsync(
        SdCardLogSession logSession,
        IProgress<ImportProgress>? progress,
        CancellationToken ct,
        ImportChannelHints? hints = null,
        ParseFeedback? feedback = null)
    {
        hints ??= new ImportChannelHints();
        var timestampQuality = new ImportTimestampQuality();

        var config = logSession.DeviceConfig;

        // TimestampFreq here is the frequency the PARSER settled on, with the rung it came
        // from — not the value we handed it. Logging our own override was actively misleading:
        // it always read 0 and read as "the firmware omitted it" when the importer had zeroed
        // it itself (#464).
        _logger.Information(
            $"SD card session config: AnalogPorts={config?.AnalogPortCount ?? 0}, " +
            $"DigitalPorts={config?.DigitalPortCount ?? 0}, " +
            $"Device={config?.DeviceSerialNumber ?? "Unknown"}, " +
            $"TimestampFreq={logSession.TimestampFrequencyHz} Hz " +
            $"(source: {logSession.TimestampFrequencySource})");

        using var lease = _sessions.HoldLease();
        var importedAt = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, LocalZone);
        var laterPart = SdCardLogPart.Of(logSession.FileName);
        var logName = laterPart is null
            ? Path.GetFileNameWithoutExtension(logSession.FileName)
            : $"{laterPart.RecordingName} (part {laterPart.Position})";
        var session = _sessions.Create(
            $"SD Import - {logName}", logSession.CreatedDate ?? importedAt.DateTime,
            source: logSession.CreatedDate is null ? null : hints.Source,
            // The clock of the device wrote a date in the name, and nothing says which zone it was in.
            utcOffset: logSession.CreatedDate is null ? importedAt.Offset : null);

        // Only Fallback is worth a warning, and only Fallback is actually a problem: it is the
        // one outcome where the frequency is a guess rather than something the file or the
        // device stated. SdCardTimestampSource.None cannot occur here — it means the fallback
        // was disabled, and this importer never sets FallbackTimestampFrequencyHz, so Core's
        // default is always in play: 42 MHz since Core 1.10.0, 50 MHz before (daqifi-core#902).
        if (logSession.TimestampFrequencySource == SdCardTimestampSource.Fallback)
        {
            _logger.Warning(
                $"SD card file '{logSession.FileName}' states no timestamp frequency and no " +
                "connected device supplied one, so timestamps were reconstructed from the " +
                $"parser's default of {logSession.TimestampFrequencyHz:N0} Hz. Shipped Nyquist " +
                "firmware reports a 42 MHz timestamp clock; where that default does not match " +
                "the recording device, every timestamp in this session is scaled by a constant " +
                "factor.");
        }

        // A log with no date in its name has no start time, so Core starts it at the time of the parse,
        // in UTC. The app stores clock readings, as SessionStart is.
        var writer = new SdCardSampleWriter(_sessions, _logger, session, logSession, hints, progress, ct)
        {
            UtcOffset = logSession.CreatedDate == null ? importedAt.Offset : TimeSpan.Zero,
            PercentRead = () => feedback?.Percent,
        };
        await WriteSamplesAsync(writer, logSession, session, timestampQuality, hints.Digital, ct);

        _logger.Information($"Imported {writer.Written} samples for session '{session.Name}' (ID={session.ID})");

        WarnAboutLosses(logSession.FileName, session, writer, timestampQuality);

        var truncated = feedback?.TruncatedFinalRow == true;
        var skipped = feedback?.RowsSkipped ?? 0;
        if (truncated || skipped > 0)
        {
            _logger.Warning($"Incomplete SD card file '{logSession.FileName}'. " +
                $"Skipped rows: {skipped}. Incomplete last record: {truncated}.");
        }

        // What the log held. How the session ended is filled in by the method that ends it.
        var result = new SdCardImportResult
        {
            Session = session,
            TruncatedFinalRow = truncated,
            RowsSkipped = skipped,
            TimestampQuality = timestampQuality,
            SamplesImported = writer.Written,
            ChannelCount = writer.ChannelCount,
            ReadingsDropped = writer.NaNDropped,
            ReadingsNotScaled = writer.NotScaled,
            ReadingsInOtherUnit = writer.OtherUnit,
            SessionPersisted = false,
            OutcomeGuidance = string.Empty,
        };

        return writer.Written == 0
            ? RemoveEmptySession(result, logSession)
            : FinishSession(result, logSession, writer, hints, ct);
    }

    /// <summary>Warns of what the import left out or had to guess, one line for each kind.</summary>
    /// <remarks>
    /// Once per import and at Warning: each is a property of the user's file, not a fault in the app, so
    /// it is not a Sentry event, and a channel with no valid reading must not write a line per sample.
    /// </remarks>
    private void WarnAboutLosses(
        string fileName, LoggingSession session, SdCardSampleWriter writer, ImportTimestampQuality timestampQuality)
    {
        if (writer.NaNDropped > 0)
        {
            _logger.Warning(
                $"SD card import of '{fileName}' left out {writer.NaNDropped:N0} reading(s) of NaN, " +
                "which the database cannot store.");
        }

        if (writer.NotScaled > 0)
        {
            _logger.Warning(
                $"SD card import of '{fileName}' left out {writer.NotScaled:N0} reading(s) that the " +
                $"recorded scale expression could not scale. The first: {writer.FirstNotScaled}.");
        }

        if (writer.OtherUnit > 0)
        {
            _logger.Warning(
                $"SD card file '{fileName}' has raw ADC counts and volts, and no calibration to convert " +
                $"the counts. {writer.OtherUnit:N0} reading(s) in the other unit than the first one were left out.");
        }

        if (timestampQuality.HasDegenerateTimeAxis)
        {
            _logger.Warning(
                $"Imported session '{session.Name}' (ID={session.ID}) carries substituted timestamps: " +
                $"{timestampQuality.EntriesWithoutDeviceTimestamp:N0} of {timestampQuality.TotalEntries:N0} " +
                "entries arrived without a device timestamp and were placed at the session start time.");
        }
    }

    /// <summary>Removes the row of a log that held no sample, and says why there is none.</summary>
    /// <remarks>
    /// The file itself may be perfectly legitimate (a 0-byte log is what an interrupted logging session
    /// leaves on a FAT card), so this is not an error, and the caller is told the count so it can say "no
    /// samples" rather than "successfully imported". What the row must NOT do is persist: every reader of
    /// the Sessions table filters zero-sample sessions out, and the startup purge in
    /// LoggingManager.LoadPersistedLoggingSessions deletes them, so keeping it means showing the user a
    /// session that quietly disappears on the next launch.
    /// </remarks>
    private SdCardImportResult RemoveEmptySession(SdCardImportResult result, SdCardLogSession logSession)
    {
        _logger.Warning(
            $"No samples found in SD card file '{logSession.FileName}'. " +
            $"DeviceConfig present: {logSession.DeviceConfig != null}. Removing the empty session row.");

        // A log whose every reading was NaN held samples, so "no samples" would be untrue.
        var whyEmpty = result switch
        {
            { ReadingsNotScaled: > 0 } => "The scale expression of the recording gave no valid result for any reading, so nothing could be stored",
            { ReadingsDropped: > 0 } => "Every reading in the log was NaN (it had no numeric value), so nothing could be stored",
            { TruncatedFinalRow: true } or { RowsSkipped: > 0 } => "No complete readings could be recovered",
            _ => "The log contained no samples",
        };

        return result with
        {
            OutcomeGuidance = SdCardImportGuidance.NothingStored(whyEmpty, entryRemoved: _sessions.Remove(result.Session)),
        };
    }

    /// <summary>Marks the session as finished, and says what the user must know about its values.</summary>
    private SdCardImportResult FinishSession(
        SdCardImportResult result, SdCardLogSession logSession, SdCardSampleWriter writer, ImportChannelHints hints,
        CancellationToken ct)
    {
        // Record the sample count on the session so the list view can show it without falling
        // back to the lazy backfill on the next reload — we already have the exact count
        // locally — and, in the same write, retire the Importing marker.
        var session = result.Session;
        var persisted = _sessions.Finish(
            session, writer.Written, SessionStatus.Complete, SessionNameFor(session, writer.AnalogSource), writer.RawCounts,
            result.HasIncompleteData ? logSession.FileName : null);

        IReadOnlyList<LoggingSession> replaced = [];
        if (persisted)
        {
            replaced = _sessions.RemoveIncompleteImportsOf(session, writer.RawCounts, ct);
            if (result.HasIncompleteData) { (session.PartialSourceLogPath, session.SourceLogPath) = (session.SourceLogPath ?? logSession.FileName, null); } // as in the row
        }

        if (writer.RawCounts)
        {
            _logger.Warning(
                $"SD card file '{logSession.FileName}' states no calibration and no connected device " +
                "supplied one, so its analog values were stored as raw ADC counts, not volts.");
        }

        var noRecordOfScaling = hints is { Scales: null, DeviceHasScaling: true } && writer.AnalogSource != AnalogChannelSource.None;
        return result with
        {
            SessionPersisted = persisted,
            ReplacedSessions = replaced,
            GuidanceNamesFile = writer.ScalingNotUsed || noRecordOfScaling || writer.NotScaled > 0 || writer.OtherUnit > 0,
            OutcomeGuidance = SdCardImportGuidance.Join(
                !writer.RawCounts ? null
                    : hints.SameNameInAnotherFolder ? SdCardImportGuidance.SameNameRawCounts
                    : SdCardImportGuidance.CalibrationUnknownRawCounts,
                writer.ScalingNotUsed ? SdCardImportGuidance.RecordedScalingNotUsed
                    : noRecordOfScaling ? SdCardImportGuidance.NoRecordOfScaling : null,
                writer.NotScaled > 0 ? SdCardImportGuidance.ReadingsNotScaledLeftOut : null,
                writer.OtherUnit > 0 ? SdCardImportGuidance.OtherUnitLeftOut : null,
                writer.AnalogSource == AnalogChannelSource.Position ? SdCardImportGuidance.AnalogNamesByPosition : null,
                writer.NaNDropped > 0 ? SdCardImportGuidance.NaNReadingsLeftOut : null,
                SdCardLogPart.Of(logSession.FileName) != null ? SdCardImportGuidance.LaterPartOfARecording : null,
                hints.Source is { LaterParts.Count: > 0 and var later } ? SdCardImportGuidance.PartsJoined(later + 1) : null,
                replaced.Count > 0 ? SdCardImportGuidance.IncompleteImportReplaced : null,
                persisted ? null : SdCardImportGuidance.SessionNotFinished),
        };
    }

    /// <summary>What an import knows about the channels of a log (#777) and about its device.</summary>
    /// <param name="Digital">The digital channel numbers recorded when the log started, or <c>null</c>.</param>
    /// <param name="DeviceAnalogPortCount">
    /// How many analog channels the connected device has, or <c>0</c> without a device.
    /// </param>
    /// <param name="SameNameInAnotherFolder">
    /// Another folder on the card holds a log of the same name, and the app could not tell which
    /// channels this one recorded, so its analog values were kept as raw counts (#1085).
    /// </param>
    /// <param name="Scales">
    /// The scale expressions of the recording by analog channel number (#1345), or <c>null</c> when
    /// its scaling is not known.
    /// </param>
    /// <param name="DeviceHasScaling">Whether a channel of the connected device has scaling on now.</param>
    /// <param name="Names">
    /// The names of the recording by input ("AI5", "DIO0"), or <c>null</c> when they are not known: a
    /// channel then has the name of its input.
    /// </param>
    /// <param name="Colors">
    /// The colours of the recording by input, or <c>null</c> when they are not known: a channel then has
    /// the default colour of its number (#1378).
    /// </param>
    /// <param name="DeviceLabel">
    /// The name of the device for <see cref="SessionDeviceMetadata.DeviceLabel"/>, or <c>null</c> when it
    /// is not known (#1424).
    /// </param>
    /// <param name="Source">The log on the SD card, or <c>null</c> for a file on this computer (#1209).</param>
    internal sealed record ImportChannelHints(
        IReadOnlyList<int>? Digital = null,
        int DeviceAnalogPortCount = 0,
        bool SameNameInAnotherFolder = false,
        IReadOnlyDictionary<int, string>? Scales = null,
        bool DeviceHasScaling = false,
        IReadOnlyDictionary<string, string>? Names = null,
        IReadOnlyDictionary<string, string>? Colors = null,
        string? DeviceLabel = null,
        SdCardLogSource? Source = null);

    /// <summary>
    /// Whether a record of <paramref name="analog"/> channels can be the set that wrote a log whose
    /// entries hold <paramref name="width"/> analog values (from <see cref="AnalogWidthAsync"/>): a
    /// set of another size cannot. A log with no analog value (width 0) does not rule it out.
    /// </summary>
    /// <remarks>
    /// Do not use Core's <see cref="SdCardLogSession.ObservedAnalogValueCount"/> alone: it is 0 when
    /// Core's configuration scan ends before the first analog value, and a stale record must not
    /// pass then (review of PR #970).
    /// </remarks>
    private static bool RecordFits(int width, IReadOnlyList<int> analog) =>
        width == 0 || width == analog.Count;

    /// <summary>Warns that the app's record of a log was set aside because its size does not fit (#777).</summary>
    private void LogRecordDoesNotFit(string fileName, int width, IReadOnlyList<int> analog) =>
        _logger.Warning(
            $"SD card file '{fileName}' was recorded with {analog.Count} analog " +
            $"channel(s), but its entries hold {width} value(s), so the " +
            "record does not name them.");

    /// <summary>
    /// How many analog values an entry of <paramref name="logSession"/> holds, or <c>0</c> when no
    /// entry holds any or the log cannot be read that far.
    /// </summary>
    /// <remarks>
    /// Core measures the width while it scans for the configuration (daqifi-core#1100), but not past
    /// the end of that scan, and not of a CSV log with no header. Then the width is read from the
    /// first entry that holds analog values. To test a record, give this a session that was parsed
    /// without it: with a channel list, Core leaves out the values of an entry that is shorter than
    /// the list. The samples are re-read from the start on each enumeration, so this costs only the
    /// read up to that entry. A file that fails to parse here is reported as width 0; the import that
    /// follows meets the same failure and handles it.
    /// </remarks>
    private static async Task<int> AnalogWidthAsync(SdCardLogSession logSession, CancellationToken ct)
    {
        if (logSession.ObservedAnalogValueCount > 0)
        {
            return logSession.ObservedAnalogValueCount;
        }

        try
        {
            await foreach (var entry in logSession.Samples.WithCancellation(ct))
            {
                if (entry.AnalogValues.Count > 0)
                {
                    return entry.AnalogValues.Count;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // See remarks: the import's own read reports it.
        }

        return 0;
    }

    /// <summary>
    /// Reads all entries of <paramref name="logSession"/> and gives them to <paramref name="writer"/>.
    /// When the read or the write fails, it ends the session (<see cref="EndUnfinished"/>) and throws.
    /// </summary>
    /// <param name="writer">Writes the samples, and counts them.</param>
    /// <param name="logSession">The log.</param>
    /// <param name="session">The session the import created.</param>
    /// <param name="timestampQuality">Sees each entry.</param>
    /// <param name="recordedDigital">The digital channel numbers recorded when the log started, or <c>null</c>.</param>
    /// <param name="ct">Cancels the import.</param>
    /// <remarks>
    /// <para>Digital channels (#777). A digital channel gets rows only if it was enabled. With a record
    /// of the log, that is the recorded set. Without one, a channel that was not logged cannot be told
    /// from a channel that stayed low — the log then holds no digital port and the parser reads
    /// that as 0 — so only the bits that are set somewhere in the log get rows. Those bits are
    /// known only at the end of the log, so their rows are written in a second pass over it, which
    /// runs only when there is such a bit.</para>
    /// <para>Time points (#800). In a log with analog values, an entry with no analog values gets no
    /// digital row either, so no channel has a row between the analog time points. An analog entry
    /// with no digital data gets no digital row, as in a live recording and in the CSV export of Core
    /// (daqifi-core#1290): the log does not say what the lines were.</para>
    /// </remarks>
    private async Task WriteSamplesAsync(
        SdCardSampleWriter writer,
        SdCardLogSession logSession,
        LoggingSession session,
        ImportTimestampQuality timestampQuality,
        IReadOnlyList<int>? recordedDigital,
        CancellationToken ct)
    {
        // The recorded digital channels, or null until the first pass has found the set bits. The
        // entry holds the port in 32 bits, so a channel number past that has no bit to read.
        var digitalChannels = recordedDigital?.Where(bit => bit is >= 0 and < 32).ToList();
        var digitalPortMask = DigitalPortMask(logSession.DeviceConfig?.DigitalPortCount ?? 0);
        uint digitalBitsSeen = 0;

        // A log with no analog values at all is a digital-only log, and every entry is a time point. The
        // width reads only up to the first analog entry, so it costs a full read of a digital-only log.
        // Set inside the try below, so a cancel during that read is handled like any other.
        var logHasAnalog = false;
        bool IsTimePoint(SdCardLogEntry entry) => !logHasAnalog || entry.AnalogValues.Count > 0;
        long digitalOnlyEntries = 0;
        DateTime? firstDigitalOnlyEntry = null;

        // The rate the log was recorded at, from the steps between its time points (#1214).
        var rate = new ImportedSampleRate();
        var entriesRead = 0;

        try
        {
            logHasAnalog = await AnalogWidthAsync(logSession, ct) > 0;

            await foreach (var entry in logSession.Samples.WithCancellation(ct))
            {
                // Log first and second sample for diagnostics (to verify timestamps are spaced correctly)
                if (entriesRead < 2)
                {
                    _logger.Information(
                        $"Sample[{entriesRead}]: AnalogValues.Count={entry.AnalogValues.Count}, " +
                        $"DigitalData=0x{entry.DigitalData:X8}, Timestamp={entry.Timestamp:O}");
                    entriesRead++;
                }

                timestampQuality.Observe(entry);
                writer.AddAnalog(entry);

                if (!IsTimePoint(entry))
                {
                    digitalOnlyEntries++;
                    firstDigitalOnlyEntry ??= entry.Timestamp;
                }
                else
                {
                    rate.Observe(entry.Timestamp);
                    if (digitalChannels != null)
                    {
                        writer.AddDigital(entry, digitalChannels);
                    }
                    else
                    {
                        digitalBitsSeen |= entry.DigitalData & digitalPortMask;
                    }
                }

                writer.CommitFullBatch();
            }

            if (digitalOnlyEntries > 0)
            {
                _logger.Information(
                    $"SD card file '{logSession.FileName}': {digitalOnlyEntries:N0} " +
                    $"entr{(digitalOnlyEntries == 1 ? "y" : "ies")} held digital data " +
                    $"and no analog values (first at {firstDigitalOnlyEntry:O}); they got no digital rows, " +
                    "so no channel has a row between the analog time points.");
            }

            if (digitalChannels == null && digitalBitsSeen != 0)
            {
                var bitsSet = Enumerable.Range(0, 32).Where(bit => (digitalBitsSeen & (1u << bit)) != 0).ToList();
                _logger.Information(
                    $"SD card file '{logSession.FileName}' has no channel record; writing the digital " +
                    $"channels that are set in it ({string.Join(", ", bitsSet.Select(bit => $"DI{bit}"))}) " +
                    "in a second pass.");
                writer.IsSecondPass = true;

                await foreach (var entry in logSession.Samples.WithCancellation(ct))
                {
                    if (IsTimePoint(entry))
                    {
                        writer.AddDigital(entry, bitsSet);
                        writer.CommitFullBatch();
                    }
                }
            }

            writer.Commit();
            writer.ListChannels(RateOf(logSession, rate));
        }
        catch (Exception ex)
        {
            EndUnfinished(ex, writer, logSession, session, rate, ct);
            throw;
        }
    }

    /// <summary>
    /// Ends the session of an import that did not finish: a truncated or garbage file, a refused write,
    /// or a cancel by the user.
    /// </summary>
    /// <remarks>
    /// Batches commit as they go, and what they committed stays: the source log is usually damaged in a
    /// way a re-import cannot get past, and destroying the prefix would be the one outcome the user
    /// cannot undo. What must not survive is the session pretending to be finished. The caller gets the
    /// session that stays with the exception (<see cref="KeptImport"/>).
    /// </remarks>
    private void EndUnfinished(
        Exception ex, SdCardSampleWriter writer, SdCardLogSession logSession, LoggingSession session,
        ImportedSampleRate rate, CancellationToken ct)
    {
        if (ex is OperationCanceledException && ct.IsCancellationRequested)
        {
            // The user stopped the import (#1252). The log itself is not changed, so a new
            // import gets all of it, and a fragment kept here is only a row to delete.
            _logger.Information(
                $"SD card import of '{logSession.FileName}' was cancelled after {writer.Written} samples; " +
                $"removing session {session.ID}");
            if (!_sessions.Remove(session) && writer.Written > 0)
            {
                writer.ListChannels(RateOf(logSession, rate));
                KeepCancelled(ex, session, writer.Written, SessionNameFor(session, writer.AnalogSource), writer.RawCounts);
            }

            return;
        }

        writer.CommitAfterFailure();

        // The parse is lazy, so a row Core refuses arrives here, and not at the ParseAsync call that
        // built the session. That is why the level is decided here too: a refused file is the user's
        // input, not a fault in this app, and an Error line is a Sentry event (#515).
        var parseFailure = SdCardLogParseFailureClassifier.Classify(ex);
        if (writer.Written == 0)
        {
            // Nothing was written, so there is nothing to preserve and nothing for a marker to
            // point at. The failure dialog is the report; the database goes back to how it was.
            LogImportFailure(ex, parseFailure,
                $"SD card import of '{logSession.FileName}' failed before any sample was written; " +
                $"removing session {session.ID}");
            _sessions.Remove(session);
            return;
        }

        LogImportFailure(ex, parseFailure,
            $"SD card import of '{logSession.FileName}' failed after {writer.Written} samples; " +
            $"session {session.ID} keeps them and is flagged as an incomplete import");
        writer.ListChannels(RateOf(logSession, rate));
        if (_sessions.Finish(
                session, writer.Written, SessionStatus.ImportFailed, SessionNameFor(session, writer.AnalogSource), writer.RawCounts))
        {
            KeptImport.Record(ex, session, writer.Written);
        }
    }

    /// <summary>
    /// For a cancelled import whose rows the database did not remove: marks the session, and gives it to the caller, who tells
    /// the user (<see cref="KeptImport"/>). Also when the mark fails, because the rows are there.
    /// </summary>
    private void KeepCancelled(Exception cancel, LoggingSession session, long samples, string name, bool rawCounts)
    {
        _sessions.Finish(session, samples, SessionStatus.ImportFailed, name, rawCounts);
        KeptImport.Record(cancel, session, samples);
    }

    /// <summary>The bits of the digital port that a channel can sit on, for a port of <paramref name="portCount"/> lines.</summary>
    private static uint DigitalPortMask(int portCount) => portCount switch
    {
        <= 0 => 0u,
        >= 32 => uint.MaxValue,
        _ => (1u << portCount) - 1
    };

    /// <summary>
    /// Records an import that did not finish, at the level its cause deserves.
    /// </summary>
    /// <param name="ex">The failure, logged with the line either way.</param>
    /// <param name="parseFailure">
    /// The parser's refusal of the file, or <c>null</c> when the failure was something else.
    /// </param>
    /// <param name="context">What the importer did about it, which is logged unchanged.</param>
    /// <remarks>
    /// Warning for a file the parser refused or a full disk on this computer, Error for everything
    /// else — the same rule <c>DeviceLogsViewModel.LogFailure</c> applies to the device-side
    /// conditions, and the one #412 applies to a NaN reading. The line is still written in full
    /// for either: this decides whether a bad file or a full disk pages the team, not whether it
    /// is recorded (#698).
    /// </remarks>
    private void LogImportFailure(Exception ex, SdCardLogParseFailure? parseFailure, string context)
    {
        if (parseFailure != null)
        {
            _logger.Warning(ex, $"{context}. {parseFailure.Details}");
        }
        else if (SdCardFailureClassifier.ClassifyLocalStorageFault(ex) is { IsExpectedDeviceCondition: true })
        {
            // Not the guidance for the user: it names a computer, and this code runs on a phone too.
            _logger.Warning(ex, $"{context}. The local storage is full.");
        }
        else
        {
            _logger.Error(ex, context);
        }
    }

    /// <summary>The rate of the log from its timestamps (#1214), written to the app log.</summary>
    private int RateOf(SdCardLogSession logSession, ImportedSampleRate rate)
    {
        var hz = rate.Hz;
        _logger.Information(hz > 0
            ? $"SD card file '{logSession.FileName}': {hz} Hz from the steps between its timestamps."
            : $"SD card file '{logSession.FileName}': the steps between its timestamps give no rate, so the session stores none.");
        return hz;
    }

    /// <summary>Appended to the session name when the analog names are positions.</summary>
    internal const string NamesByPositionSuffix = " (channel numbers unknown)";

    /// <summary>
    /// The name an imported session keeps (#777). When its analog names are not known to be the
    /// channel numbers, the name says so, so the doubt stays with the session after the import
    /// result is closed: in the session list, when it is reopened, and in an export.
    /// </summary>
    private static string SessionNameFor(LoggingSession session, AnalogChannelSource source) =>
        source == AnalogChannelSource.Position ? session.Name + NamesByPositionSuffix : session.Name;

}

/// <summary>
/// Outcome of an SD card import: the created logging session plus the
/// timestamp-quality diagnostics gathered while importing, so callers can
/// warn the user when the file's time axis could not be reconstructed.
/// </summary>
public sealed record SdCardImportResult
{
    /// <summary>
    /// The logging session the import created. Persisted only when
    /// <see cref="SessionPersisted"/> says so.
    /// </summary>
    public required LoggingSession Session { get; init; }

    /// <summary>The incomplete imports of the same log that this import removed from the database (#1209).</summary>
    public IReadOnlyList<LoggingSession> ReplacedSessions { get; init; } = [];

    /// <summary>
    /// How many samples the import wrote. Downstream addition.
    /// </summary>
    public required long SamplesImported { get; init; }

    /// <summary>
    /// How many channels the import wrote samples for: <see cref="SamplesImported"/> counts one
    /// sample per channel per time point. Downstream addition (#777).
    /// </summary>
    public int ChannelCount { get; init; }

    /// <summary>
    /// How many readings the import left out because they were NaN (#412). Downstream addition, so
    /// the SD card CSV export can tell a log of NaN readings from an empty one (#334).
    /// </summary>
    public long ReadingsDropped { get; init; }

    /// <summary>
    /// How many readings the import left out because the scale expression of the recording gave no
    /// valid result for them (#1345).
    /// </summary>
    public long ReadingsNotScaled { get; init; }

    /// <summary>
    /// How many readings the import left out because they do not have the unit of the first one: the log has
    /// raw counts and volts, and no calibration (#1345).
    /// </summary>
    public long ReadingsInOtherUnit { get; init; }

    /// <summary>
    /// <see cref="OutcomeGuidance"/> says that values of this log are not scaled or are left out for
    /// their scale or unit (#1345), so an Import All must name the log beside it.
    /// </summary>
    public bool GuidanceNamesFile { get; init; }

    /// <summary>The paths of the later logs of the same recording that the session has too.</summary>
    public IReadOnlyList<string> LaterParts { get; init; } = [];

    /// <summary>
    /// Why the next later log of the recording could not be downloaded, so that the session has only the logs before it, or
    /// <c>null</c>.
    /// </summary>
    internal Exception? LaterPartFailure { get; init; }

    /// <summary>Core discarded an incomplete final record. Keep all preceding complete samples.</summary>
    public bool TruncatedFinalRow { get; init; }

    /// <summary>Unreadable rows reported by Core, excluding a truncated final record.</summary>
    public int RowsSkipped { get; init; }

    /// <summary>
    /// The log has data that the session has not, so the user must keep the file. A NaN (<see cref="ReadingsDropped"/>)
    /// has no value to lose, and a note about names or raw counts is not about lost data.
    /// </summary>
    internal bool HasIncompleteData =>
        TruncatedFinalRow || RowsSkipped > 0 || ReadingsNotScaled > 0 || ReadingsInOtherUnit > 0;

    /// <summary>
    /// Whether <see cref="Session"/> is a finished row in the database. Downstream addition.
    /// </summary>
    /// <remarks>
    /// False in two cases. The log held no samples, so the row the import had already committed
    /// was removed again — every reader of the table filters zero-sample sessions out and the
    /// startup purge deletes them, so persisting one means telling the user an import succeeded
    /// and then having the session vanish at the next launch. Or the samples landed but the
    /// session could not be marked finished, which leaves a row the next launch will flag as an
    /// incomplete import. Callers must not add a non-persisted session to the session list, must
    /// not treat the import as a success — in particular, anything that later disposes of the
    /// source file on the device must not do so on this result — and should show
    /// <see cref="OutcomeGuidance"/>, which says which case it is.
    /// </remarks>
    public required bool SessionPersisted { get; init; }

    /// <summary>
    /// One sentence for the user about anything this import needs to say beyond "it worked".
    /// Empty when it was a plain success. Downstream addition.
    /// </summary>
    /// <remarks>
    /// Non-empty for every <see cref="SessionPersisted"/> of <c>false</c> — an empty log, an empty
    /// row that could not be cleaned up, or samples that could not be recorded as a finished
    /// session — and also for the one case that persists a good session and still owes the user a
    /// word: a log some of whose readings were NaN and were left out (#412). So callers must show
    /// it whenever it has content, not only on failure.
    /// <para>Written here rather than at each of the three import call sites so they cannot drift,
    /// and deliberately free of the file name so <c>ImportAllFiles</c> can dedupe it across a card
    /// full of empty logs — the same reason <c>DatabaseMigrator.DescribeQuarantineForUser</c>
    /// exists.</para>
    /// </remarks>
    public required string OutcomeGuidance { get; init; }

    /// <summary>
    /// Timestamp statistics observed across the imported entries.
    /// </summary>
    public required ImportTimestampQuality TimestampQuality { get; init; }
}

public class ImportProgress
{
    public long SamplesProcessed { get; }
    public long? EstimatedTotal { get; }

    public ImportProgress(long samplesProcessed, long? estimatedTotal)
    {
        SamplesProcessed = samplesProcessed;
        EstimatedTotal = estimatedTotal;
    }

    /// <summary>
    /// How much of the log has arrived from the SD card, or null when the download is over (#1252).
    /// Core 2.2.0 reports no total: the caller has it from the card's list.
    /// </summary>
    public long? BytesDownloaded { get; private init; }

    /// <summary>How much of the log is read, or null when that is not known. It starts again with <see cref="IsSecondPass"/>.</summary>
    public int? PercentRead { get; init; }

    /// <summary>The log is read a second time, for its digital inputs (#777).</summary>
    public bool IsSecondPass { get; init; }

    /// <summary>Whole percents, never more than 100.</summary>
    internal static int PercentOf(long part, long all) => (int)Math.Clamp(100.0 * part / all, 0, 100);

    /// <summary>The log is on its way from the SD card, and this much of it has arrived.</summary>
    public static ImportProgress Downloading(long bytes) => new(0, null) { BytesDownloaded = bytes };
}
