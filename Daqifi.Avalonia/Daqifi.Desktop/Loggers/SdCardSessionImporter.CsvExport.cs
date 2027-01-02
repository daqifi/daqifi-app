using System.Globalization;
using System.IO;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Loggers;

/// <summary>The import of a CSV file that this app (issue #1125) or DAQiFi Live saved.</summary>
public partial class SdCardSessionImporter
{
    /// <summary>
    /// The zone the app stores clock times in, which is the zone an export writes its UTC offsets
    /// from. The machine's zone in the app; a test sets a zone of its own.
    /// </summary>
    internal TimeZoneInfo LocalZone { get; init; } = TimeZoneInfo.Local;

    /// <summary>The start of the name of a session imported from a CSV export.</summary>
    internal const string CsvImportPrefix = "CSV Import - ";

    /// <summary>What the user is told when the file gives times relative to its first row only.</summary>
    internal const string RelativeTimeStart =
        "The file gives each time relative to its first row, so the session starts at the time "
        + "the file was last saved, not at the time of the recording.";

    /// <summary>
    /// Imports <paramref name="filePath"/>, a CSV export with the header <paramref name="file"/>, as a
    /// new session: one sample per cell that holds a value, with the channel name, input and unit of
    /// its column.
    /// </summary>
    /// <remarks>
    /// <para>The same session lifecycle as an SD card import: the row is committed as
    /// <see cref="SessionStatus.Importing"/>, samples are committed in batches, and the end of the
    /// import makes it <see cref="SessionStatus.Complete"/>, removes it (no sample) or marks it
    /// <see cref="SessionStatus.ImportFailed"/> (a failure after the first batch).</para>
    /// <para>No row gets the time of the row before it. A file written by Daqifi.Core 2.1.0 or
    /// earlier can repeat a time: its relative time keeps milliseconds only (#1071), and its averaged
    /// export can end two windows on one time (#997). Core 2.2.0 writes 100 ns and never splits a
    /// timestamp over two windows (daqifi-core#1181, #1183), but those older files stay on disk. Two rows at one time would be one row in the next export, which keeps the last value
    /// of a channel at a time, so a repeated time is moved one tick (100 ns) after the row before it.
    /// Rows, values and their order stay as the file has them.</para>
    /// <para>A row that is earlier than the row before it keeps its time, and the user is told: the file
    /// was sorted, edited or joined. To move it after the latest time would press the rest of the file
    /// together, 100 ns apart. If its time is taken, it gets the next free tick, so no reading is lost in
    /// the next export.</para>
    /// <para>A row with the wrong number of cells, or a time or value that does not read as a number,
    /// is left out and counted in <see cref="SdCardImportResult.RowsSkipped"/>: the file was edited
    /// after the export. A NaN cell is left out as in an SD import (#412).</para>
    /// </remarks>
    private async Task<SdCardImportResult> ImportCsvExportAsync(
        string filePath, CsvExportFile file, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        var fileName = Path.GetFileName(filePath);
        _logger.Information(
            $"'{fileName}' is a CSV export of {(file.IsLive ? "DAQiFi Live" : "this app")} ({file.Columns.Count} channel column(s), " +
            $"{(file.RelativeTime ? "relative" : "absolute")} time, delimiter '{file.Delimiter}'); " +
            "importing it from its header, not as an SD card log.");

        using var lease = _sessions.HoldLease();

        // A relative file states no instant, except in the name of a file of DAQiFi Live. Without it, the rows are
        // placed after the time the file was saved.
        var statedStart = file.StartInName(filePath);
        DateTimeOffset? start = !file.RelativeTime ? null
            : statedStart is { } stated ? TimeZoneInfo.ConvertTime(stated, LocalZone)
            : SavedAt(filePath);
        var relativeStart = start?.DateTime;
        var session = CreateCsvSession(filePath, file, start);
        var clocks = DeviceClocks(file);
        var writer = new CsvSampleWriter(this, session, file, fileName, progress, ct);
        int rowsSkipped;

        try
        {
            rowsSkipped = await WriteRowsAsync(filePath, file, relativeStart, clocks, writer, ct);
        }
        catch (Exception ex)
        {
            writer.CommitAfterFailure();
            EndUnfinishedCsv(ex, session, writer.Written, file, fileName, clocks, ct);
            throw;
        }

        _logger.Information($"Imported {writer.Written} samples for session '{session.Name}' (ID={session.ID})");
        if (writer.Written > 0)
        {
            StoreRates(session, fileName, clocks);
        }

        WarnAboutCsvLosses(fileName, rowsSkipped, writer);

        var persisted = false;
        string guidance;
        if (writer.Written == 0)
        {
            var whyEmpty = writer.ReadingsDropped > 0
                ? "Every reading in the file was NaN (it had no numeric value), so nothing could be stored"
                : rowsSkipped > 0 ? "No complete readings could be recovered" : "The file contained no samples";
            guidance = SdCardImportGuidance.NothingStored(whyEmpty, entryRemoved: _sessions.Remove(session));
        }
        else
        {
            var leftOutOf = rowsSkipped > 0 ? fileName : null;
            persisted = _sessions.Finish(session, writer.Written, SessionStatus.Complete, session.Name, RawCounts(file), leftOutOf);
            if (persisted) { session.PartialSourceLogPath = leftOutOf; }
            guidance = SdCardImportGuidance.Join(
                relativeStart != null && statedStart == null ? RelativeTimeStart : null,
                file.LossesInName(filePath) is { } losses ? SdCardImportGuidance.RecordingHasGaps(losses) : null,
                writer.RowsEarlier > 0 ? SdCardImportGuidance.RowsGoBackInTime : null,
                writer.ReadingsDropped > 0 ? SdCardImportGuidance.NaNReadingsLeftOut : null,
                persisted ? null : SdCardImportGuidance.SessionNotFinished);
        }

        return new SdCardImportResult
        {
            Session = session,
            RowsSkipped = rowsSkipped,
            TimestampQuality = new ImportTimestampQuality(),
            SamplesImported = writer.Written,
            ChannelCount = writer.ChannelCount,
            ReadingsDropped = writer.ReadingsDropped,
            SessionPersisted = persisted,
            OutcomeGuidance = guidance,
        };
    }

    /// <summary>Reads the rows of the file into <paramref name="writer"/>, and gives how many it left out.</summary>
    private async Task<int> WriteRowsAsync(
        string filePath, CsvExportFile file, DateTime? relativeStart, DeviceClock?[] clocks, CsvSampleWriter writer,
        CancellationToken ct)
    {
        var timeline = new CsvExportFile.Timeline(LocalZone);
        var row = new (int Column, double Value)[file.Columns.Count];
        var rowNumber = 0L;
        var rowsSkipped = 0;

        using var reader = new StreamReader(filePath, detectEncodingFromByteOrderMarks: true);
        await reader.ReadLineAsync(ct); // the header

        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            if (ReadRow(file, line, row) is not var (time, ticks, offset, count))
            {
                rowsSkipped++;
                continue;
            }

            if (offset is { } rowOffset)
            {
                ticks = timeline.Stored(ticks, rowOffset);
            }
            else if (relativeStart is { } start && !time.StartsWith("INVALID(", StringComparison.Ordinal))
            {
                ticks += start.Ticks;
            }

            // The time that the file states: a repeated time gives no step, but a time moved by one
            // tick would give a rate of 10 MHz.
            rowNumber++;
            for (var i = 0; i < count; i++)
            {
                clocks[row[i].Column]?.Observe(rowNumber, ticks);
            }

            writer.Add(ticks, row.AsSpan(0, count));
            writer.CommitFullBatch(reader.BaseStream);
        }

        writer.Commit();
        return rowsSkipped;
    }

    /// <summary>
    /// As <see cref="EndUnfinished"/>: keeps what was read and flags it, or leaves nothing. A cancel by the user
    /// leaves nothing.
    /// </summary>
    private void EndUnfinishedCsv(
        Exception ex, LoggingSession session, long written, CsvExportFile file, string fileName, DeviceClock?[] clocks,
        CancellationToken ct)
    {
        if (ex is OperationCanceledException && ct.IsCancellationRequested)
        {
            _logger.Information(
                $"CSV import of '{fileName}' was cancelled after {written} samples; removing session {session.ID}");
            if (!_sessions.Remove(session) && written > 0)
            {
                StoreRates(session, fileName, clocks);
                KeepCancelled(ex, session, written, session.Name, RawCounts(file));
            }

            return;
        }

        if (written == 0)
        {
            LogImportFailure(ex, null,
                $"CSV import of '{fileName}' failed before any sample was written; removing session {session.ID}");
            _sessions.Remove(session);
            return;
        }

        LogImportFailure(ex, null,
            $"CSV import of '{fileName}' failed after {written} samples; " +
            $"session {session.ID} keeps them and is flagged as an incomplete import");
        StoreRates(session, fileName, clocks);
        if (_sessions.Finish(session, written, SessionStatus.ImportFailed, session.Name, RawCounts(file)))
        {
            KeptImport.Record(ex, session, written);
        }
    }

    /// <summary>Warns of what the import left out, or kept although it looks wrong, one line for each kind.</summary>
    private void WarnAboutCsvLosses(string fileName, int rowsSkipped, CsvSampleWriter writer)
    {
        if (rowsSkipped > 0)
        {
            _logger.Warning($"CSV export '{fileName}': {rowsSkipped} row(s) could not be read and were left out.");
        }

        if (writer.RowsEarlier > 0)
        {
            _logger.Warning($"CSV export '{fileName}': {writer.RowsEarlier} row(s) are earlier than the row before them. The times of the file were kept.");
        }

        if (writer.ReadingsDropped > 0)
        {
            _logger.Warning(
                $"CSV export '{fileName}' left out {writer.ReadingsDropped:N0} reading(s) of NaN, which the database cannot store.");
        }
    }

    /// <summary>
    /// The name of the device of each column: one device per label. A file of one device names none, so the file
    /// name stands in, as the SD import does for a log that does not name its device.
    /// </summary>
    private static string[] DeviceNames(CsvExportFile file, string fileName)
    {
        var singleDevice = Path.GetFileNameWithoutExtension(fileName);
        return [.. file.Columns.Select(column => column.Device ?? singleDevice)];
    }

    /// <summary>NotStated and not empty, as the SD import: the rate of a device is found by its serial (#1450).</summary>
    private static string SerialOf(CsvExportFile.Column column) => column.Device ?? DeviceSerials.NotStated;

    /// <summary>
    /// Writes the rows of one CSV export into its session: it gives each row a time of its own, commits the
    /// samples in batches, and counts what it wrote and what it left out. One object is for one import.
    /// </summary>
    private sealed class CsvSampleWriter
    {
        private readonly SdCardSessionImporter _importer;
        private readonly LoggingSession _session;
        private readonly CsvExportFile _file;
        private readonly string _fileName;
        private readonly IProgress<ImportProgress>? _progress;
        private readonly CancellationToken _ct;
        private readonly string[] _deviceNames;
        private readonly RowTimes _times;
        private readonly List<DataSample> _batch = [];
        private readonly Dictionary<string, string> _channelColors = [];
        private bool _commitFailed;
        private int? _percentRead;

        public CsvSampleWriter(
            SdCardSessionImporter importer, LoggingSession session, CsvExportFile file, string fileName,
            IProgress<ImportProgress>? progress, CancellationToken ct)
        {
            (_importer, _session, _file, _fileName, _progress, _ct) = (importer, session, file, fileName, progress, ct);
            _deviceNames = DeviceNames(file, fileName);

            // Flushed first, so that the times are all in the database.
            _times = new RowTimes(() =>
            {
                Flush();
                return importer.ReadUsedTimes(session.ID);
            });
        }

        /// <summary>How many samples are committed.</summary>
        public long Written { get; private set; }

        /// <summary>How many NaN readings were left out.</summary>
        public long ReadingsDropped { get; private set; }

        /// <summary>How many channels got a sample.</summary>
        public int ChannelCount => _channelColors.Count;

        /// <summary>How many rows are earlier than the row before them.</summary>
        public int RowsEarlier => _times.RowsEarlier;

        /// <summary>Adds the readings of a row, which the file says was at <paramref name="stated"/>.</summary>
        public void Add(long stated, ReadOnlySpan<(int Column, double Value)> row)
        {
            var ticks = _times.Place(stated);
            foreach (var (c, value) in row)
            {
                if (double.IsNaN(value))
                {
                    ReadingsDropped++;
                    continue;
                }

                var column = _file.Columns[c];
                _batch.Add(new DataSample
                {
                    LoggingSessionID = _session.ID,
                    ChannelName = column.Name,
                    DeviceName = _deviceNames[c],
                    DeviceSerialNo = SerialOf(column),
                    Color = ColorOf(column, c),
                    Type = column.Type,
                    Value = value,
                    TimestampTicks = ticks,
                });
            }
        }

        private string ColorOf(CsvExportFile.Column column, int position)
        {
            var channel = $"{SerialOf(column)}\n{column.Name}";
            if (!_channelColors.TryGetValue(channel, out var color))
            {
                _channelColors[channel] = color = SdCardSampleWriter.ColorFor(
                    column.Type, ChannelOrder.InputNumber(column.Input) ?? ChannelOrder.InputNumber(column.Name) ?? position);
            }

            return color;
        }

        /// <summary>Commits the batch when it is full. The position in <paramref name="source"/> is the progress.</summary>
        public void CommitFullBatch(Stream source)
        {
            if (_batch.Count >= NextBatchSize(Written))
            {
                _percentRead = ImportProgress.PercentOf(source.Position, Math.Max(1, source.Length));
                Flush();
            }
        }

        /// <summary>Commits what waits.</summary>
        public void Commit()
        {
            if (_batch.Count > 0)
            {
                Flush();
            }
        }

        /// <summary>
        /// As <see cref="SdCardSampleWriter.CommitAfterFailure"/>: a damaged file keeps all that was read before
        /// the damage.
        /// </summary>
        public void CommitAfterFailure()
        {
            if (_commitFailed || _ct.IsCancellationRequested)
            {
                return;
            }

            try
            {
                Commit();
            }
            catch (Exception ex)
            {
                _importer._logger.Warning(ex, $"The last {_batch.Count} samples read from '{_fileName}' could not be stored.");
            }
        }

        private void Flush()
        {
            _commitFailed = true; // until it did not
            _importer._sessions.CommitBatch(_session, _batch, _ct, RawCounts(_file));
            _commitFailed = false;
            Written += _batch.Count;
            _batch.Clear();
            _progress?.Report(new ImportProgress(Written, null) { PercentRead = _percentRead });
        }
    }

    private UsedTimes ReadUsedTimes(int sessionId)
    {
        using var context = _loggingContext.CreateDbContext();
        context.Database.OpenConnection();
        using var chunks = ChunkedSession.TryOpen(context.Database.GetDbConnection(), sessionId);
        return new UsedTimes(chunks is null
            ? context.Samples.Where(s => s.LoggingSessionID == sessionId).Select(s => s.TimestampTicks).Distinct()
            : Times(chunks));

        static IEnumerable<long> Times(ChunkedSession session)
        {
            for (var rows = session.ReadRows(); rows.Read();)
            {
                yield return rows.Ticks;
            }
        }
    }

    /// <summary>
    /// Gives each row of a CSV a time of its own. A repeated time moves one tick after the row before it. An
    /// earlier time stays as the file has it, or moves to the next free tick when a row has it already.
    /// </summary>
    /// <param name="readUsedTimes">
    /// Reads the times of the rows so far. Called at the first row that goes back in time, so that a file in
    /// order of time needs no memory for its times.
    /// </param>
    private sealed class RowTimes(Func<UsedTimes> readUsedTimes)
    {
        private long? _last;
        private long? _lastStated;
        private UsedTimes? _used;

        /// <summary>How many rows are earlier than the row before them.</summary>
        public int RowsEarlier { get; private set; }

        /// <summary>The time to store for the next row, which the file says was at <paramref name="stated"/>.</summary>
        public long Place(long stated)
        {
            if (stated < _lastStated)
            {
                RowsEarlier++;
                _used ??= readUsedTimes();
            }

            var ticks = _used?.Take(stated) ?? (stated <= _last ? _last.Value + 1 : stated);
            _lastStated = stated;
            _last = ticks;
            return ticks;
        }
    }

    /// <summary>The times that the rows of a CSV have, for a file whose times go back.</summary>
    private sealed class UsedTimes(IEnumerable<long> ticks)
    {
        private readonly HashSet<long> _used = [.. ticks];

        /// <summary>Where to look next for a time that was taken, so many equal times do not each search from the start.</summary>
        private readonly Dictionary<long, long> _next = [];

        /// <summary>Gives <paramref name="stated"/>, or the first free tick after it.</summary>
        public long Take(long stated)
        {
            var ticks = _next.GetValueOrDefault(stated, stated);
            while (!_used.Add(ticks))
            {
                ticks++;
            }

            if (ticks != stated)
            {
                _next[stated] = ticks + 1;
            }

            return ticks;
        }
    }

    /// <summary>The time points of one device of a CSV export, for its rate (#1450).</summary>
    private sealed class DeviceClock(string serial)
    {
        private readonly ImportedSampleRate _rate = new();
        private long _row;

        public string Serial => serial;

        public int Hz => _rate.Hz;

        /// <summary>A row is one time point, also when it has a value in many columns of the device.</summary>
        public void Observe(long row, long ticks)
        {
            if (row == _row)
            {
                return;
            }

            _row = row;
            _rate.Observe(ticks);
        }
    }

    /// <summary>
    /// The clock of each column. As in an SD import, the time points of a device are its analog readings.
    /// A digital column has a clock only when the device has no analog column, or else <c>null</c>.
    /// </summary>
    private static DeviceClock?[] DeviceClocks(CsvExportFile file)
    {
        var clocks = new DeviceClock?[file.Columns.Count];
        foreach (var device in file.Columns.Select((column, index) => (column, index)).GroupBy(c => SerialOf(c.column), StringComparer.Ordinal))
        {
            var clock = new DeviceClock(device.Key);
            var hasAnalog = device.Any(c => c.column.Type == ChannelType.Analog);
            foreach (var (column, index) in device)
            {
                clocks[index] = !hasAnalog || column.Type == ChannelType.Analog ? clock : null;
            }
        }

        return clocks;
    }

    /// <summary>
    /// The time cell of <paramref name="line"/>, what it says, and how many values the line put in
    /// <paramref name="row"/>. <c>null</c> when one cell does not read: such a row is left out whole.
    /// </summary>
    private static (string Time, long Ticks, TimeSpan? Offset, int Count)? ReadRow(
        CsvExportFile file, string line, (int Column, double Value)[] row)
    {
        var cells = CsvExportFile.Split(line, file.Delimiter);
        if (cells?.Count != file.Columns.Count + 1 || !file.TryParseTime(cells[0], out var ticks, out var offset))
        {
            return null;
        }

        var count = 0;
        for (var c = 0; c < file.Columns.Count; c++)
        {
            var cell = cells[c + 1];
            if (cell.Length == 0) { continue; }

            if (!double.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) { return null; }
            row[count++] = (c, value);
        }

        return (cells[0], ticks, offset, count);
    }

    private void StoreRates(LoggingSession session, string fileName, DeviceClock?[] clocks)
    {
        var rates = clocks.OfType<DeviceClock>().Distinct().ToDictionary(clock => clock.Serial, clock => clock.Hz, StringComparer.Ordinal);
        _logger.Information(
            $"CSV export '{fileName}': rates from the steps between its times, by device (0 is not known): {string.Join(", ", rates.Values)} Hz.");
        _sessions.StoreRates(session, rates);
    }

    /// <summary>Whether the analog values of <paramref name="file"/> are raw ADC counts (#801): a column says so.</summary>
    private static bool RawCounts(CsvExportFile file) =>
        file.Columns.Any(c => c.Unit == LoggingSessionSampleSource.RAW_COUNTS_UNIT);

    /// <summary>
    /// Commits the <c>Sessions</c> row of a CSV import and one <see cref="SessionDeviceMetadata"/> row
    /// per device, which keeps the input and the unit of each column for the next export: without it
    /// a renamed channel loses its input, and a scaled channel reads as volts.
    /// </summary>
    private LoggingSession CreateCsvSession(string filePath, CsvExportFile file, DateTimeOffset? relativeStart)
    {
        var devices = file.Columns.GroupBy(SerialOf, StringComparer.Ordinal).Select(device => new SessionDeviceMetadata
        {
            DeviceSerialNo = device.Key,
            DeviceName = device.First().Device ?? Path.GetFileNameWithoutExtension(filePath),
            DeviceLabel = device.First().Device,
            Channels = SessionDeviceMetadata.SerializeChannels(device.Select(c =>
                new RecordedChannel(c.Name, c.Input, Scaled: c.Type == ChannelType.Analog && (c.Unit == null || c.HasUserUnit),
                    c.HasUserUnit ? c.Unit : null))),
        });

        // A relative file, or one with no time that reads, starts at the time it was saved, which is known in UTC too.
        var known = relativeStart ?? SavedAt(filePath);
        var (start, utcOffset) = (relativeStart is null ? FirstTime(filePath, file) : null) ?? (known.DateTime, known.Offset);
        return _sessions.Create(
            CsvImportPrefix + Path.GetFileNameWithoutExtension(filePath), start, [.. devices], utcOffset);
    }

    /// <summary>When the file was last saved, on the clock of this computer.</summary>
    private static DateTimeOffset SavedAt(string filePath)
    {
        var saved = File.GetLastWriteTime(filePath);
        return new DateTimeOffset(DateTime.SpecifyKind(saved, DateTimeKind.Unspecified), saved - File.GetLastWriteTimeUtc(filePath));
    }

    /// <summary>
    /// The time of the first row that the import takes from an absolute export, and how much it is ahead of UTC
    /// when the row says it. A bad row before it can be from before a clock change. <c>null</c> without such a row.
    /// </summary>
    private (DateTime Clock, TimeSpan? UtcOffset)? FirstTime(string filePath, CsvExportFile file)
    {
        var row = new (int Column, double Value)[file.Columns.Count];
        foreach (var line in File.ReadLines(filePath).Skip(1))
        {
            if (line.Length == 0 || ReadRow(file, line, row) is not var (_, ticks, offset, _)) { continue; }

            var utc = ticks - offset?.Ticks;
            ticks = offset is { } rowOffset ? new CsvExportFile.Timeline(LocalZone).Stored(ticks, rowOffset) : ticks;
            if (ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks)
            {
                return (new DateTime(ticks), utc is { } instant ? new TimeSpan(ticks - instant) : null);
            }
        }

        return null;
    }
}
