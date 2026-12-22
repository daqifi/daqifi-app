// Avalonia-only: no upstream counterpart, so no @port marker.

using System.Globalization;
using System.IO;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Loggers;

/// <summary>The import of a CSV file that this app exported (issue #1125).</summary>
public partial class SdCardSessionImporter
{
    /// <summary>
    /// The zone the app stores clock times in, which is the zone an export writes its UTC offsets
    /// from. The machine's zone in the app; a test sets the zone its exporter used.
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
    /// <para>Each row gets a time later than the row before it. A file written by Daqifi.Core 2.1.0 or
    /// earlier can repeat a time: its relative time keeps milliseconds only (#1071), and its averaged
    /// export can end two windows on one time (#997). Core 2.2.0 writes 100 ns and never splits a
    /// timestamp over two windows (daqifi-core#1181, #1183), but those older files stay on disk. Two rows at one time would be one row in the next export, which keeps the last value
    /// of a channel at a time, so a repeated time is moved one tick (100 ns) after the row before it.
    /// Rows, values and their order stay as the file has them.</para>
    /// <para>A row with the wrong number of cells, or a time or value that does not read as a number,
    /// is left out and counted in <see cref="SdCardImportResult.RowsSkipped"/>: the file was edited
    /// after the export. A NaN cell is left out as in an SD import (#412).</para>
    /// </remarks>
    private async Task<SdCardImportResult> ImportCsvExportAsync(
        string filePath, CsvExportFile file, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        var fileName = Path.GetFileName(filePath);
        _logger.Information(
            $"'{fileName}' is a CSV export of this app ({file.Columns.Count} channel column(s), " +
            $"{(file.RelativeTime ? "relative" : "absolute")} time, delimiter '{file.Delimiter}'); " +
            "importing it from its header, not as an SD card log.");

        string? databasePath;
        using (var context = _loggingContext.CreateDbContext())
        {
            databasePath = context.Database.GetDbConnection().DataSource;
        }

        using var lease = ImportLease.HoldLive(databasePath);

        // One device per label. A file of one device names none, so the file name stands in, as
        // the SD import does for a log that does not name its device.
        var singleDevice = Path.GetFileNameWithoutExtension(fileName);
        string DeviceOf(CsvExportFile.Column column) => column.Device ?? singleDevice;
        string SerialOf(CsvExportFile.Column column) => column.Device ?? string.Empty;

        // A relative file states no instant. Its rows are placed after the time it was saved.
        var relativeStart = file.RelativeTime ? File.GetLastWriteTime(filePath) : (DateTime?)null;
        var session = CreateCsvSession(filePath, file, relativeStart, DeviceOf, SerialOf);

        var batch = new List<DataSample>();
        var channelColors = new Dictionary<string, string>();
        var row = new (int Column, double Value)[file.Columns.Count];
        long written = 0;
        long readingsDropped = 0;
        var rowsSkipped = 0;
        long? lastTicks = null;
        var timeline = new CsvExportFile.Timeline(LocalZone);

        async Task FlushAsync()
        {
            await FlushBatchAsync(batch, ct);
            written += batch.Count;
            batch.Clear();
            progress?.Report(new ImportProgress(written, null));
        }

        try
        {
            using var reader = new StreamReader(filePath, detectEncodingFromByteOrderMarks: true);
            await reader.ReadLineAsync(ct); // the header

            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                var cells = CsvExportFile.Split(line, file.Delimiter);
                if (cells?.Count != file.Columns.Count + 1 || !file.TryParseTime(cells[0], out var ticks, out var offset))
                {
                    rowsSkipped++;
                    continue;
                }

                // Read the whole row before any of it is kept, so a row with one bad cell is left
                // out whole rather than in part.
                var count = 0;
                var readable = true;
                for (var c = 0; c < file.Columns.Count && readable; c++)
                {
                    var cell = cells[c + 1];
                    if (cell.Length == 0)
                    {
                        continue;
                    }

                    readable = double.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out var value);
                    row[count++] = (c, value);
                }

                if (!readable)
                {
                    rowsSkipped++;
                    continue;
                }

                if (offset is { } rowOffset)
                {
                    ticks = timeline.Stored(ticks, rowOffset);
                }
                else if (relativeStart is { } start && !cells[0].StartsWith("INVALID(", StringComparison.Ordinal))
                {
                    ticks += start.Ticks;
                }

                if (lastTicks is { } last && ticks <= last)
                {
                    ticks = last + 1;
                }

                lastTicks = ticks;

                for (var i = 0; i < count; i++)
                {
                    var (c, value) = row[i];
                    if (double.IsNaN(value))
                    {
                        readingsDropped++;
                        continue;
                    }

                    var column = file.Columns[c];
                    batch.Add(new DataSample
                    {
                        LoggingSessionID = session.ID,
                        ChannelName = column.Name,
                        DeviceName = DeviceOf(column),
                        DeviceSerialNo = SerialOf(column),
                        Color = ColorFor(channelColors, $"{SerialOf(column)}\n{column.Name}", column.Type,
                            ChannelOrder.InputNumber(column.Input) ?? ChannelOrder.InputNumber(column.Name) ?? c),
                        Type = column.Type,
                        Value = value,
                        TimestampTicks = ticks,
                    });
                }

                if (batch.Count >= BatchSize)
                {
                    await FlushAsync();
                }
            }

            if (batch.Count > 0)
            {
                await FlushAsync();
            }
        }
        catch (Exception ex)
        {
            // As WriteSamplesAsync: keep what was committed and flag it, or leave nothing.
            if (written == 0)
            {
                LogImportFailure(ex, null,
                    $"CSV import of '{fileName}' failed before any sample was written; removing session {session.ID}");
                RemoveSessions([session.ID]);
            }
            else
            {
                LogImportFailure(ex, null,
                    $"CSV import of '{fileName}' failed after {written} samples; " +
                    $"session {session.ID} keeps them and is flagged as an incomplete import");
                FinalizeSession(session, written, SessionStatus.ImportFailed, session.Name, RawCounts(file));
            }

            throw;
        }

        _logger.Information($"Imported {written} samples for session '{session.Name}' (ID={session.ID})");
        if (rowsSkipped > 0)
        {
            _logger.Warning($"CSV export '{fileName}': {rowsSkipped} row(s) could not be read and were left out.");
        }

        if (readingsDropped > 0)
        {
            _logger.Warning(
                $"CSV export '{fileName}' left out {readingsDropped:N0} reading(s) of NaN, which the database cannot store.");
        }

        var guidance = new List<string>();
        bool persisted;
        if (written == 0)
        {
            var whyEmpty = readingsDropped > 0
                ? "Every reading in the file was NaN (it had no numeric value), so nothing could be stored"
                : rowsSkipped > 0 ? "No complete readings could be recovered" : "The file contained no samples";
            persisted = false;
            guidance.Add(RemoveSessions([session.ID])
                ? $"{whyEmpty}, so no session was created."
                : $"{whyEmpty}. The empty session entry it had already created could not be removed, so it "
                  + "will appear in the session list as an incomplete import until you delete it.");
        }
        else
        {
            persisted = FinalizeSession(session, written, SessionStatus.Complete, session.Name, RawCounts(file));
            if (!persisted)
            {
                guidance.Add("The samples were imported, but the session could not be recorded as finished. "
                             + "It will appear in the session list as an incomplete import. Import the file "
                             + "again for a complete session, then delete the incomplete one.");
            }

            if (readingsDropped > 0)
            {
                guidance.Insert(0, SdCardImportGuidance.NaNReadingsLeftOut);
            }

            if (relativeStart != null)
            {
                guidance.Insert(0, RelativeTimeStart);
            }
        }

        return new SdCardImportResult
        {
            Session = session,
            RowsSkipped = rowsSkipped,
            TimestampQuality = new ImportTimestampQuality(),
            SamplesImported = written,
            ChannelCount = channelColors.Count,
            ReadingsDropped = readingsDropped,
            SessionPersisted = persisted,
            OutcomeGuidance = string.Join(" ", guidance),
        };
    }

    /// <summary>Whether the analog values of <paramref name="file"/> are raw ADC counts (#801): a column says so.</summary>
    private static bool RawCounts(CsvExportFile file) =>
        file.Columns.Any(c => c.Unit == LoggingSessionSampleSource.RAW_COUNTS_UNIT);

    /// <summary>
    /// Commits the <c>Sessions</c> row of a CSV import and one <see cref="SessionDeviceMetadata"/> row
    /// per device, which keeps the input and the unit of each column for the next export: without it
    /// a renamed channel loses its input, and a scaled channel reads as volts.
    /// </summary>
    private LoggingSession CreateCsvSession(
        string filePath,
        CsvExportFile file,
        DateTime? relativeStart,
        Func<CsvExportFile.Column, string> deviceOf,
        Func<CsvExportFile.Column, string> serialOf)
    {
        using var context = _loggingContext.CreateDbContext();
        var session = new LoggingSession(
            SessionIdAllocator.NextSessionId(context),
            CsvImportPrefix + Path.GetFileNameWithoutExtension(filePath))
        {
            SessionStart = relativeStart ?? FirstTime(filePath, file) ?? File.GetLastWriteTime(filePath),
            Status = SessionStatus.Importing,
        };
        context.Sessions.Add(session);

        foreach (var device in file.Columns.GroupBy(serialOf, StringComparer.Ordinal))
        {
            context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
            {
                LoggingSessionID = session.ID,
                DeviceSerialNo = device.Key,
                DeviceName = deviceOf(device.First()),
                DeviceLabel = device.First().Device,
                Channels = SessionDeviceMetadata.SerializeChannels(device.Select(c =>
                    new RecordedChannel(c.Name, c.Input, Scaled: c.Type == ChannelType.Analog && c.Unit == null))),
            });
        }

        context.SaveChanges();
        return session;
    }

    /// <summary>The time of the first row of an absolute export, or <c>null</c> when it has none that reads.</summary>
    private DateTime? FirstTime(string filePath, CsvExportFile file)
    {
        foreach (var line in File.ReadLines(filePath).Skip(1))
        {
            var cells = CsvExportFile.Split(line, file.Delimiter);
            if (cells is not { Count: > 0 } || !file.TryParseTime(cells[0], out var ticks, out var offset))
            {
                continue;
            }

            ticks = offset is { } rowOffset ? new CsvExportFile.Timeline(LocalZone).Stored(ticks, rowOffset) : ticks;
            if (ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks)
            {
                return new DateTime(ticks);
            }
        }

        return null;
    }
}
