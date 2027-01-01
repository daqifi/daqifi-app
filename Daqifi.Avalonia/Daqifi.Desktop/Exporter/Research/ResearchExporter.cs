using System.IO;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Exporter.Research;

/// <summary>A file format of the programs that analyze data. Its writer knows the format and where its programs look for what.</summary>
internal interface IResearchFile : IDisposable
{
    /// <summary>The rows of one block. Only the last block of a table can have fewer.</summary>
    int BlockRows { get; }

    /// <summary>True for a format with one table: the channels of all devices are then the columns of table 0.</summary>
    bool IsOneTable => false;

    /// <summary>Writes the next rows of a table of the recording.</summary>
    /// <param name="ticks">The clock reading of each row.</param>
    /// <param name="columns">The values of each channel of the table. NaN where a channel has no value at that time.</param>
    void Add(int table, ReadOnlyMemory<long> ticks, IReadOnlyList<ReadOnlyMemory<double>> columns);

    /// <summary>Writes what only the end of the recording tells. Without this call the file cannot be read.</summary>
    /// <param name="lastTicks">The clock reading of the last sample.</param>
    /// <param name="samples">All the samples that were read, also when the file has averages of them.</param>
    void Finish(long lastTicks, long samples);
}

/// <summary>The recording is longer than the chosen format can hold.</summary>
internal sealed class ResearchFileTooLongException(string message) : Exception(message);

/// <summary>
/// Exports a stored session as a data file for analysis programs. It reads the session through
/// <see cref="LoggingSessionSampleSource"/>, as the CSV export does, and holds only one block of rows in memory.
/// </summary>
internal sealed class ResearchExporter(IDbContextFactory<LoggingContext> contexts)
{
    /// <summary>The samples between two looks at the cancel and at the progress.</summary>
    private const int SAMPLES_BETWEEN_LOOKS = 1 << 16;

    /// <summary>The zone of a session that does not store its UTC offset. A test sets a fixed one.</summary>
    internal TimeZoneInfo LocalZone { get; init; } = TimeZoneInfo.Local;

    /// <summary>Writes <paramref name="session"/> to <paramref name="path"/>, where it appears in one step at the end.</summary>
    /// <param name="create">Starts a file of the chosen format.</param>
    /// <param name="averageWindow">Null for all samples, or the times of a device that make one row.</param>
    /// <returns>False when the session has no samples. Then there is no file.</returns>
    public async Task<bool> ExportAsync(
        Func<Stream, ResearchRecording, IResearchFile> create, LoggingSession session, string path, int? averageWindow,
        bool replaceExisting, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (averageWindow is { } window) { ArgumentOutOfRangeException.ThrowIfNegativeOrZero(window); }

        var source = session.DataSamples?.Count > 0
            ? new LoggingSessionSampleSource(session, session.DataSamples)
            : new LoggingSessionSampleSource(session, contexts);
        return await StagedExport.WriteAsync(source, path, replaceExisting,
            output => WriteAsync(create, source, session, output, averageWindow ?? 1, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteAsync(
        Func<Stream, ResearchRecording, IResearchFile> create, LoggingSessionSampleSource source, LoggingSession session, Stream output,
        int window, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var count = await source.GetSampleCountAsync(cancellationToken).ConfigureAwait(false) ?? 0;
        var recording = ResearchRecording.Read(source, session, LocalZone, window);
        progress?.Report(0);

        using var file = create(output, recording);
        List<List<ResearchChannel>> channels = file.IsOneTable
            ? [[.. recording.Tables.SelectMany(t => t.Channels)]]
            : [.. recording.Tables.Select(t => t.Channels.ToList())];
        var tables = channels.Select((c, i) => new TableRows(file, i, c.Count, window)).ToList();
        var places = channels.SelectMany((t, i) => t.Select((c, column) => (c.Key, Table: tables[i], Column: column)))
            .ToDictionary(p => p.Key, p => (p.Table, p.Column), StringComparer.Ordinal);
        long last = 0;
        long samples = 0;
        await foreach (var sample in source.StreamSamplesAsync(cancellationToken).ConfigureAwait(false))
        {
            last = sample.TimestampTicks;
            if (++samples % SAMPLES_BETWEEN_LOOKS == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (count > 0) { progress?.Report((int)Math.Min(99, samples * 100 / count)); }
            }

            if (places.TryGetValue(sample.ChannelKey, out var place)) { place.Table.Add(last, place.Column, sample.Value); }
        }

        foreach (var table in tables) { table.Finish(); }
        cancellationToken.ThrowIfCancellationRequested();
        file.Finish(last, samples);
        progress?.Report(100);
    }

    /// <summary>Makes the rows of one table out of its samples, and gives them to the file block by block.</summary>
    private sealed class TableRows(IResearchFile file, int table, int channels, int window)
    {
        private readonly long[] _ticks = new long[file.BlockRows];
        private readonly double[][] _columns = [.. Enumerable.Range(0, channels).Select(_ => new double[file.BlockRows])];
        private readonly double[] _row = NoValues(channels);
        private readonly double[] _sums = new double[channels];
        private readonly int[] _counts = new int[channels];
        private long _rowTicks;
        private bool _hasRow;
        private int _rows;
        private int _timesInWindow;

        public void Add(long ticks, int column, double value)
        {
            if (!_hasRow || ticks != _rowTicks)
            {
                EndTime();
                _rowTicks = ticks;
                _hasRow = true;
            }

            _row[column] = value; // As in the CSV export, the last of two values at one time counts.
        }

        public void Finish()
        {
            EndTime();
            if (_timesInWindow > 0) { EndWindow(); }
            if (_rows > 0) { Flush(); }
        }

        private void EndTime()
        {
            if (!_hasRow) { return; }

            if (window == 1)
            {
                for (var c = 0; c < channels; c++) { _columns[c][_rows] = _row[c]; }
                EndRow();
            }
            else
            {
                for (var c = 0; c < channels; c++)
                {
                    if (!double.IsFinite(_row[c])) { continue; }

                    _sums[c] += _row[c];
                    _counts[c]++;
                }

                if (++_timesInWindow == window) { EndWindow(); }
            }

            Array.Fill(_row, double.NaN);
        }

        private void EndWindow()
        {
            for (var c = 0; c < channels; c++) { _columns[c][_rows] = _sums[c] / _counts[c]; } // NaN without a value.
            Array.Clear(_sums);
            Array.Clear(_counts);
            _timesInWindow = 0;
            EndRow();
        }

        private void EndRow()
        {
            _ticks[_rows] = _rowTicks;
            if (++_rows == _ticks.Length) { Flush(); }
        }

        private void Flush()
        {
            file.Add(table, _ticks.AsMemory(0, _rows), [.. _columns.Select(c => (ReadOnlyMemory<double>)c.AsMemory(0, _rows))]);
            _rows = 0;
        }

        private static double[] NoValues(int channels)
        {
            var row = new double[channels];
            Array.Fill(row, double.NaN);
            return row;
        }
    }
}
