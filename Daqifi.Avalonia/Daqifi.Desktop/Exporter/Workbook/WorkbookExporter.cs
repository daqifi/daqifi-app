using System.Globalization;
using System.IO;
using Daqifi.Core.Export;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Exporter.Workbook;

/// <summary>
/// The recording has more values than a spreadsheet opens. <paramref name="averageWindow"/> is the smallest average
/// that fits.
/// </summary>
public sealed class WorkbookTooLongException(int averageWindow)
    : Exception($"The recording fits in a workbook only with an average of {averageWindow} samples or more.")
{
    public int AverageWindow { get; } = averageWindow;
}

/// <summary>
/// Exports a stored session as one Excel workbook, which Google Sheets, LibreOffice and Numbers open too. It reads
/// the session through <see cref="LoggingSessionSampleSource"/> and has the rows, the columns and the averages of
/// the CSV export.
/// </summary>
/// <remarks>
/// <para>A CSV file opens wrong in a spreadsheet: Excel shows its time as text, and splits its columns by the
/// settings of the computer. Here the time is a date and the values are numbers on each computer.</para>
/// <para>The data is the first sheet, because other programs read the first sheet when nobody tells them which.
/// A recording that is longer than a sheet goes on in the next one. The last sheet says what was recorded.</para>
/// </remarks>
public sealed class WorkbookExporter(IDbContextFactory<LoggingContext> contexts)
{
    /// <summary>
    /// The most cells of data. Google Sheets opens 20 million, and Excel needs some GB of memory for so many.
    /// </summary>
    internal const long DEFAULT_MAX_CELLS = 10_000_000;

    /// <summary>The columns before the channels: the time and the seconds.</summary>
    private const int TIME_COLUMNS = 2;

    /// <summary>The rows between two looks at the cancel and at the progress.</summary>
    private const int ROWS_BETWEEN_LOOKS = 1024;

    /// <summary>The zone of a session that does not store its UTC offset. A test sets a fixed one.</summary>
    internal TimeZoneInfo LocalZone { get; init; } = TimeZoneInfo.Local;

    /// <summary>See <see cref="DEFAULT_MAX_CELLS"/>. A test sets a small one.</summary>
    internal long MaxCells { get; init; } = DEFAULT_MAX_CELLS;

    /// <summary>The rows of one sheet, with the header. A test sets a small one.</summary>
    internal int MaxRows { get; init; } = WorkbookFile.MAX_ROWS;

    /// <summary>
    /// Writes the workbook of <paramref name="session"/> to <paramref name="path"/>. The file appears there in one
    /// step at the end, so a failure or a cancel leaves what was there before.
    /// </summary>
    /// <param name="averageWindow">Null for all samples, or the rows of that export that make one row.</param>
    /// <returns>False when the session has no samples. Then there is no file.</returns>
    /// <exception cref="WorkbookTooLongException">There are too many values. No file is left.</exception>
    public async Task<bool> ExportAsync(
        LoggingSession session, string path, int? averageWindow, bool replaceExisting,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (averageWindow is { } window) { ArgumentOutOfRangeException.ThrowIfNegativeOrZero(window); }

        var source = session.DataSamples?.Count > 0
            ? new LoggingSessionSampleSource(session, session.DataSamples)
            : new LoggingSessionSampleSource(session, contexts);
        if (source.LoadChannels(cancellationToken, fromChannelLists: true).Count == 0) { return false; }

        // Beside the destination: the last step is then a rename, not a second copy.
        var staging = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, "daqifi-exporting-" + Path.GetRandomFileName());
        try
        {
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 20))
            {
                try
                {
                    await WriteAsync(source, session, output, averageWindow ?? 1, progress, cancellationToken).ConfigureAwait(false);
                }
                catch (UnlistedChannelException)
                {
                    // As in the CSV export: a row has a channel that the session does not list.
                    source.ScanChannelsAgain(cancellationToken);
                    output.SetLength(0);
                    await WriteAsync(source, session, output, averageWindow ?? 1, progress, cancellationToken).ConfigureAwait(false);
                }
            }

            if (replaceExisting) { File.Move(staging, path, overwrite: true); }
            else { OptimizedLoggingSessionExporter.PublishWithoutReplacing(staging, path); }

            return true;
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception ex) { AppLogger.Instance.Warning(ex, $"Could not remove the partial export file '{staging}'."); }
        }
    }

    private async Task WriteAsync(
        LoggingSessionSampleSource source, LoggingSession session, Stream output, int window,
        IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var channels = source.Channels;
        var samples = await source.GetSampleCountAsync(cancellationToken).ConfigureAwait(false) ?? 0;
        var maxDataRows = MaxCells / (channels.Count + TIME_COLUMNS);
        // Each time has at most one sample of each channel, so there are at least so many times.
        if (samples / channels.Count / window > maxDataRows) { throw await TooLongAsync(source, maxDataRows, cancellationToken).ConfigureAwait(false); }

        progress?.Report(0);

        var headers = CsvColumnHeaders.Channels(channels, source.LoadDeviceMetadata(), source.ValueUnit);
        using var file = new WorkbookFile(output);
        var data = new DataSheets(file, headers, MaxRows);
        var columns = channels.Select((c, i) => (c.Key, i)).ToDictionary(c => c.Key, c => c.i, StringComparer.Ordinal);
        var row = new double?[channels.Count];
        var averages = new Average[channels.Count];
        var statistics = new Average[channels.Count];
        long? first = null;
        long last = 0;
        long processed = 0;
        var timesInWindow = 0;

        void EndTime()
        {
            for (var c = 0; c < row.Length; c++)
            {
                if (row[c] is not { } value) { continue; }

                statistics[c].Add(value);
                averages[c].Add(value);
                row[c] = null;
            }

            if (++timesInWindow == window) { EndWindow(); }
        }

        void EndWindow()
        {
            data.Add(last, first!.Value, averages);
            Array.Clear(averages);
            timesInWindow = 0;
            if (data.Rows % ROWS_BETWEEN_LOOKS != 0) { return; }

            cancellationToken.ThrowIfCancellationRequested();
            if (samples > 0) { progress?.Report((int)Math.Min(99, processed * 100 / samples)); }
        }

        await foreach (var sample in source.StreamSamplesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (first == null) { first = sample.TimestampTicks; }
            else if (sample.TimestampTicks != last)
            {
                EndTime();
                // Channels that do not share their times: more rows than the count of the samples promised.
                if (data.Rows == maxDataRows)
                {
                    throw await TooLongAsync(source, maxDataRows, cancellationToken).ConfigureAwait(false);
                }
            }

            last = sample.TimestampTicks;
            processed++;
            // As in the CSV export, the last of two values at one time counts.
            if (columns.TryGetValue(sample.ChannelKey, out var column) && double.IsFinite(sample.Value)) { row[column] = sample.Value; }
        }

        if (first is { } start)
        {
            EndTime();
            if (timesInWindow > 0) { EndWindow(); }

            WriteRecordingSheet(file, source, session, headers, statistics, start, last, processed, window, data.Sheets);
        }

        cancellationToken.ThrowIfCancellationRequested();
        file.Finish();
        progress?.Report(100);
    }

    /// <summary>
    /// The exception with an average that fits. Its times are counted from the chunks of the recording, because a read
    /// of a day of 16 channels at 1 kHz takes 45 s. Only a recording that is not in chunks is read.
    /// </summary>
    private static async Task<WorkbookTooLongException> TooLongAsync(
        LoggingSessionSampleSource source, long maxDataRows, CancellationToken cancellationToken)
    {
        if (source.CountTimesAtMost(cancellationToken) is not { } times)
        {
            long? last = null;
            times = 0;
            await foreach (var sample in source.StreamSamplesAsync(cancellationToken).ConfigureAwait(false))
            {
                if (sample.TimestampTicks == last) { continue; }

                last = sample.TimestampTicks;
                times++;
            }
        }

        return new WorkbookTooLongException((int)Math.Min(int.MaxValue, (times + maxDataRows - 1) / maxDataRows));
    }

    private void WriteRecordingSheet(
        WorkbookFile file, LoggingSessionSampleSource source, LoggingSession session, List<string> headers,
        Average[] statistics, long first, long last, long samples, int window, int sheets)
    {
        file.BeginSheet("Recording", [30, 26, 16, 16, 16], freezeHeader: false);

        void Line(string label, Action value)
        {
            file.BeginRow();
            file.Text(label, CellStyle.Header);
            value();
            file.EndRow();
        }

        void Note(string text)
        {
            file.BeginRow();
            file.Text(text);
            file.EndRow();
        }

        Line("Name", () => file.Text(session.Name));
        Line("Start", () => file.DateTime(first));
        Line("End", () => file.DateTime(last));
        if (source.UtcOffsetAtStart(LocalZone) is { } offset)
        {
            Line("Time zone", () => file.Text($"UTC{(offset < TimeSpan.Zero ? '-' : '+')}{offset.Duration():hh\\:mm}"));
        }

        Line("Length (s)", () => file.Number((double)((decimal)last - first) / TimeSpan.TicksPerSecond));
        Line("Samples", () => file.Number(samples));
        Line("Written by", () => file.Text($"DAQiFi {AppVersion.Semantic}"));

        file.BeginRow();
        file.EndRow();
        if (window > 1)
        {
            Note(string.Create(CultureInfo.InvariantCulture,
                $"Each data row is the average of {window} rows of the recording, at the time of the last one. The table below is from all samples."));
        }

        if (sheets > 1) { Note($"The recording is longer than one sheet, so it goes on in the sheets up to “{DataSheets.Name(sheets)}”."); }
        if (session.HasGaps) { Note(session.GapsTooltip); }
        if (session.IsIncompleteImport) { Note("The import of this recording did not finish, so its end is missing."); }

        file.BeginRow();
        foreach (var title in new[] { "Channel", "Samples", "Minimum", "Maximum", "Average" }) { file.Text(title, CellStyle.Header); }
        file.EndRow();
        for (var c = 0; c < headers.Count; c++)
        {
            file.BeginRow();
            file.Text(headers[c]);
            file.Number(statistics[c].Count);
            file.Number(statistics[c].Minimum);
            file.Number(statistics[c].Maximum);
            file.Number(statistics[c].Mean);
            file.EndRow();
        }
    }

    private struct Average
    {
        private double _sum, _minimum, _maximum;

        public long Count { get; private set; }

        public readonly double Minimum => Count == 0 ? double.NaN : _minimum;

        public readonly double Maximum => Count == 0 ? double.NaN : _maximum;

        /// <summary>NaN without a value, which leaves the cell empty.</summary>
        public readonly double Mean => _sum / Count;

        public void Add(double value)
        {
            _minimum = Count == 0 ? value : Math.Min(_minimum, value);
            _maximum = Count == 0 ? value : Math.Max(_maximum, value);
            _sum += value;
            Count++;
        }
    }

    /// <summary>The rows of the data, over as many sheets as they need. Each sheet has the header.</summary>
    private sealed class DataSheets(WorkbookFile file, List<string> headers, int maxRows)
    {
        private readonly double[] _widths = [24, 14, .. headers.Select(h => Math.Clamp(h.Length + 2, 12, 40))];

        public long Rows { get; private set; }

        public int Sheets { get; private set; }

        public static string Name(int sheet) => sheet == 1 ? "Data" : $"Data {sheet}";

        public void Add(long ticks, long firstTicks, Average[] values)
        {
            if (Sheets == 0 || file.Row == maxRows) { BeginSheet(); }

            file.BeginRow();
            file.DateTime(ticks);
            file.Number((double)(((decimal)ticks - firstTicks) / TimeSpan.TicksPerSecond), CellStyle.Seconds);
            foreach (var value in values) { file.Number(value.Mean); }
            file.EndRow();
            Rows++;
        }

        private void BeginSheet()
        {
            file.BeginSheet(Name(++Sheets), _widths, freezeHeader: true);
            file.BeginRow();
            file.Text("Time", CellStyle.Header);
            file.Text("Seconds", CellStyle.Header);
            foreach (var header in headers) { file.Text(header, CellStyle.Header); }
            file.EndRow();
        }
    }
}
