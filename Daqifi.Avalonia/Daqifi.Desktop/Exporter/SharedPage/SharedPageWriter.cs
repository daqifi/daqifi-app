// Avalonia-only: no upstream counterpart, so no @port marker.

using System.Buffers.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Daqifi.Core.Export;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Exporter.SharedPage;

/// <summary>
/// Writes a recording as one HTML file that holds its data and its own viewer, so that the receiver can
/// open it in a browser with nothing to install and with no network.
/// </summary>
/// <remarks>
/// <para>The samples come from the same <see cref="ISampleSource"/> as the CSV export and are read once,
/// in time order. A row is a timestamp and has one cell for each channel, as in the CSV: of two readings
/// of one channel at one timestamp the last one stays.</para>
/// <para>Each full part of <see cref="SharedPageEncoder.ROWS_PER_PART"/> rows goes to a scratch stream, so
/// the memory does not grow with the recording. The facts, the overview and the viewer come first in the
/// file, and they are only known at the end. The parts are then copied after them.</para>
/// <para>Names are text from a user. They reach the page inside a packed block, or as HTML
/// text through <see cref="Html"/>. The template is cut at its
/// marks and never searched after user text is in it.</para>
/// </remarks>
public sealed class SharedPageWriter
{
    /// <summary>Rows in one step of the overview.</summary>
    private const int ROWS_PER_BUCKET = 256;

    /// <summary>The largest whole number that JavaScript holds exactly.</summary>
    private const long LARGEST_EXACT = 1L << 53;

    private const int PICTURE_COLUMNS = 400;
    private const int PICTURE_LANE = 44;

    private readonly ISampleSource _source;
    private readonly SharedPageOptions _options;
    private readonly IReadOnlyList<ChannelDescriptor> _channels;
    private readonly List<string> _headers;
    private readonly List<string> _names;
    private readonly List<string?> _units;
    private readonly List<(string Label, string? Serial, int Hz)> _boards = [];
    private readonly int[] _boardOf;

    // The part that fills now.
    private readonly long[] _ticks = new long[SharedPageEncoder.ROWS_PER_PART];
    private readonly double[][] _values;
    private readonly bool[][] _present;
    private int _rowsInPart;

    // What the head of the file needs.
    private readonly SharedPageGaps[] _gaps;
    private readonly List<(int Rows, long First, long Last, int Buckets)> _parts = [];
    private readonly List<double> _bucketFirst = [];
    private readonly List<double> _bucketLast = [];
    private readonly List<double>[] _bucketMin;
    private readonly List<double>[] _bucketMax;
    private readonly List<double> _partFacts = [];
    private readonly ChannelFacts[] _facts;
    private long _startTicks = -1;
    private long _rowPeriod;
    private long _rows;
    private long _samples;

    /// <summary>Prepares a page. Reads the channels of <paramref name="source"/> but no samples yet.</summary>
    /// <param name="source">The samples, in time order.</param>
    /// <param name="metadata">What the session stores about its devices.</param>
    /// <param name="options">The title, the privacy choice and the size limit.</param>
    public SharedPageWriter(ISampleSource source, IEnumerable<SessionDeviceMetadata> metadata, SharedPageOptions options)
    {
        _source = source;
        _options = options;
        _channels = source.Channels;
        var count = _channels.Count;

        var stored = metadata.ToList();
        var devices = _channels.Select(c => (Name: c.DeviceName ?? "", Serial: c.DeviceSerialNumber ?? "")).Distinct().ToList();
        _boardOf = [.. _channels.Select(c => devices.IndexOf((c.DeviceName ?? "", c.DeviceSerialNumber ?? "")))];

        // Without the board facts, each device gets a number in the place of its label, and its name and
        // serial number do not leave this method.
        var recordedChannels = new List<IReadOnlyList<RecordedChannel>>();
        foreach (var (device, index) in devices.Select((d, i) => (d, i)))
        {
            var row = stored.Find(m => string.Equals(m.DeviceSerialNo ?? "", device.Serial, StringComparison.Ordinal));
            var label = options.IncludeBoard
                ? row?.ShownLabel ?? DeviceLabels.ForStored(device.Name, device.Serial)
                : $"Board {(index + 1).ToString(CultureInfo.InvariantCulture)}";
            _boards.Add((Shown(label), options.IncludeBoard && DeviceSerials.NamesADevice(device.Serial) ? Shown(DeviceSerials.ToDisplay(device.Serial)) : null, row?.SamplingFrequencyHz ?? 0));
            recordedChannels.Add(row?.ReadChannels() ?? []);
        }

        // With the board facts, the headers of the app's CSV. Else the same with "Board n".
        _headers = options.IncludeBoard ? CsvColumnHeaders.Channels(_channels, stored, source.ValueUnit) : [];
        _names = [];
        _units = [];
        for (var i = 0; i < count; i++)
        {
            var recorded = recordedChannels[_boardOf[i]];
            var record = recorded.FirstOrDefault(r => string.Equals(r.Name, _channels[i].ChannelName, StringComparison.Ordinal));
            var unit = RecordedChannel.UnitOf(_channels[i].ChannelType, record, source.ValueUnit, recorded.Count > 0);
            _units.Add(unit);
            if (!options.IncludeBoard)
            {
                _headers.Add(CsvColumnHeaders.Channel(
                    _channels[i], record, devices.Count > 1 ? _boards[_boardOf[i]].Label : null, source.ValueUnit, recorded.Count > 0));
            }

            var header = _headers[i];
            _names.Add(Shown(unit != null && header.EndsWith($" ({unit})", StringComparison.Ordinal)
                ? header[..^(unit.Length + 3)]
                : header));
        }

        _values = [.. Enumerable.Range(0, count).Select(_ => new double[SharedPageEncoder.ROWS_PER_PART])];
        _present = [.. Enumerable.Range(0, count).Select(_ => new bool[SharedPageEncoder.ROWS_PER_PART])];
        _bucketMin = [.. Enumerable.Range(0, count).Select(_ => new List<double>())];
        _bucketMax = [.. Enumerable.Range(0, count).Select(_ => new List<double>())];
        _facts = [.. Enumerable.Range(0, count).Select(_ => new ChannelFacts())];
        _gaps = [.. _boardOf.Select(b => new SharedPageGaps(_boards[b].Hz))];
    }

    /// <summary>Reads every sample and writes the page.</summary>
    /// <param name="output">The file, which this method only appends to.</param>
    /// <param name="scratch">An empty stream that can be read back. The caller deletes it.</param>
    /// <param name="progress">Gets 0 to 100.</param>
    /// <param name="cancellationToken">Stops the export.</param>
    /// <returns>What was written, or null when the recording has no samples; nothing is written then.</returns>
    /// <exception cref="SharedPageTooLongException">The page got larger than <see cref="SharedPageOptions.MaxBytes"/>.</exception>
    /// <exception cref="SharedPageNotPossibleException">The page could not show the recording correctly.</exception>
    public async Task<SharedPageResult?> WriteAsync(
        Stream output, Stream scratch, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        var total = progress == null ? null : await _source.GetSampleCountAsync(cancellationToken).ConfigureAwait(false);
        await ReadAsync(scratch, long.MaxValue, total, progress, cancellationToken).ConfigureAwait(false);
        if (_rows == 0) { return null; }

        var written = new CountingStream(output);
        await WritePageAsync(written, scratch, cancellationToken).ConfigureAwait(false);
        if (written.Count > _options.MaxBytes) { throw new SharedPageTooLongException(_options.MaxBytes); }

        progress?.Report(100);
        return new SharedPageResult(written.Count, _rows, _samples);
    }

    /// <summary>
    /// The size that the page will have, from its first parts and the sample count of the session. The
    /// samples after them can be quieter or noisier, so this is only a guide; <see cref="WriteAsync"/>
    /// holds the limit.
    /// </summary>
    /// <returns>The size in bytes, or null when the recording has no samples.</returns>
    public async Task<long?> EstimateBytesAsync(int parts = 2, CancellationToken cancellationToken = default)
    {
        using var scratch = new MemoryStream();
        await ReadAsync(scratch, (long)parts * SharedPageEncoder.ROWS_PER_PART, null, null, cancellationToken).ConfigureAwait(false);
        if (_rows == 0) { return null; }

        var total = Math.Max(await _source.GetSampleCountAsync(cancellationToken).ConfigureAwait(false) ?? 0, _samples);
        using var page = new MemoryStream();
        await WritePageAsync(page, new MemoryStream(), cancellationToken).ConfigureAwait(false);

        // The viewer and the texts have one size. The parts and the overview grow with the samples.
        var overview = (_bucketFirst.Count * 16L * (_channels.Count + 1) * 4 / 3) / 2;
        var growing = scratch.Length + overview;
        return page.Length - overview + (long)(growing * ((double)total / _samples));
    }

    #region Reading
    private async Task ReadAsync(
        Stream scratch, long maxRows, long? total, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var columns = new Dictionary<string, int>(StringComparer.Ordinal);
        var keys = new string[_channels.Count];
        for (var i = 0; i < keys.Length; i++)
        {
            keys[i] = _channels[i].Key;
            if (!columns.TryAdd(keys[i], i))
            {
                throw new SharedPageNotPossibleException("Two channels of the recording have the same name, so their values cannot be told apart.");
            }
        }

        var next = 0;
        long? current = null;
        var read = 0L;
        var percent = -1;
        await foreach (var sample in _source.StreamSamplesAsync(cancellationToken).ConfigureAwait(false))
        {
            read++;
            if (sample.TimestampTicks != current)
            {
                if (_rowsInPart == SharedPageEncoder.ROWS_PER_PART) { FlushPart(scratch); }
                if (_rows == maxRows) { break; }

                StartRow(sample.TimestampTicks);
                current = sample.TimestampTicks;
                if (total > 0 && (int)(read * 95 / total.Value) is var now && now > percent)
                {
                    percent = now;
                    progress?.Report(Math.Min(95, now));
                }
            }

            // The channels of a timestamp come in one order nearly always, so look at the next one first.
            var key = sample.ChannelKey;
            if (next >= keys.Length || !string.Equals(keys[next], key, StringComparison.Ordinal))
            {
                // A row of a channel with no column has no place in the CSV either.
                if (!columns.TryGetValue(key, out next)) { next = 0; continue; }
            }

            _values[next][_rowsInPart - 1] = sample.Value;
            _present[next][_rowsInPart - 1] = true;
            next = next + 1 == keys.Length ? 0 : next + 1;
        }

        if (_rowsInPart > 0) { FlushPart(scratch); }
    }

    private void StartRow(long ticks)
    {
        if (ticks < 0 || ticks > DateTime.MaxValue.Ticks)
        {
            throw new SharedPageNotPossibleException("The recording has times that are not valid, which a page cannot show.");
        }

        if (_startTicks < 0) { _startTicks = ticks; }
        if (ticks - _startTicks > LARGEST_EXACT)
        {
            throw new SharedPageNotPossibleException("The recording covers more than 28 years, which a page cannot show.");
        }

        _ticks[_rowsInPart] = ticks - _startTicks;
        foreach (var present in _present) { present[_rowsInPart] = false; }
        _rowsInPart++;
        _rows++;
    }

    private void FlushPart(Stream scratch)
    {
        var ticks = _ticks.AsSpan(0, _rowsInPart);
        if (_rowPeriod == 0 && ticks.Length > 1)
        {
            var steps = new long[ticks.Length - 1];
            for (var i = 1; i < ticks.Length; i++) { steps[i - 1] = ticks[i] - ticks[i - 1]; }
            _rowPeriod = Math.Max(1, SharedPageGaps.MedianStep(steps));
        }

        var buckets = AddBuckets(ticks);
        _parts.Add((_rowsInPart, ticks[0], ticks[^1], buckets));

        var number = (_parts.Count - 1).ToString(CultureInfo.InvariantCulture);
        Ascii(scratch, $"<script type=\"text/plain\" id=\"p{number}\">");
        Block(scratch, SharedPageEncoder.Times(ticks));
        for (var c = 0; c < _channels.Count; c++)
        {
            scratch.WriteByte((byte)'\n');
            Block(scratch, SharedPageEncoder.Values(_values[c].AsSpan(0, _rowsInPart), _present[c].AsSpan(0, _rowsInPart)));

            var facts = new ChannelFacts();
            for (var i = 0; i < _rowsInPart; i++)
            {
                if (!_present[c][i]) { continue; }
                facts.Add(_values[c][i]);
                _gaps[c].Add(ticks[i]);
            }

            _facts[c].Add(facts);
            _samples += facts.Readings;
            _partFacts.AddRange([facts.Readings, facts.Numbers, facts.Min, facts.Max, facts.Sum]);
        }

        Ascii(scratch, "</script>\n");
        if (scratch.Length > _options.MaxBytes) { throw new SharedPageTooLongException(_options.MaxBytes); }

        // A small recording stays in one part, and the picture then uses its rows.
        _rowsInLastPart = _rowsInPart;
        _rowsInPart = 0;
    }

    private int _rowsInLastPart;

    /// <summary>
    /// Adds the lowest and highest value of each channel for each <see cref="ROWS_PER_BUCKET"/> rows. A
    /// pause as long as a bucket starts a new one, so that no bucket covers time without readings.
    /// </summary>
    private int AddBuckets(ReadOnlySpan<long> ticks)
    {
        var buckets = 0;
        for (var first = 0; first < ticks.Length;)
        {
            var end = first + 1;
            while (end < ticks.Length && end - first < ROWS_PER_BUCKET && ticks[end] - ticks[end - 1] <= ROWS_PER_BUCKET * _rowPeriod) { end++; }

            _bucketFirst.Add(ticks[first]);
            _bucketLast.Add(ticks[end - 1]);
            for (var c = 0; c < _channels.Count; c++)
            {
                double min = double.PositiveInfinity, max = double.NegativeInfinity;
                for (var i = first; i < end; i++)
                {
                    if (!_present[c][i] || !double.IsFinite(_values[c][i])) { continue; }
                    min = Math.Min(min, _values[c][i]);
                    max = Math.Max(max, _values[c][i]);
                }

                _bucketMin[c].Add(min <= max ? min : double.NaN);
                _bucketMax[c].Add(min <= max ? max : double.NaN);
            }

            buckets++;
            first = end;
        }

        return buckets;
    }

    /// <summary>The numbers that the page adds up for a long range without reading each sample again.</summary>
    private sealed class ChannelFacts
    {
        internal long Readings { get; private set; }
        internal long Numbers { get; private set; }
        internal double Min { get; private set; } = double.PositiveInfinity;
        internal double Max { get; private set; } = double.NegativeInfinity;
        internal double Sum { get; private set; }

        internal void Add(double value)
        {
            Readings++;
            if (!double.IsFinite(value)) { return; }
            Numbers++;
            Min = Math.Min(Min, value);
            Max = Math.Max(Max, value);
            Sum += value;
        }

        internal void Add(ChannelFacts other)
        {
            Readings += other.Readings;
            Numbers += other.Numbers;
            Min = Math.Min(Min, other.Min);
            Max = Math.Max(Max, other.Max);
            Sum += other.Sum;
        }
    }
    #endregion

    #region Writing
    private async Task WritePageAsync(Stream output, Stream scratch, CancellationToken cancellationToken)
    {
        var style = Resource("page.css");
        var script = Resource("page.js");
        var gaps = _gaps.Select(g => g.Finish()).ToList();
        var parts = Resource("page.html").Split("<!--#", StringSplitOptions.None);
        Text(output, parts[0]);
        foreach (var part in parts.Skip(1))
        {
            var end = part.IndexOf("-->", StringComparison.Ordinal);
            switch (part[..end])
            {
                case "POLICY":
                    Text(output, "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; "
                        + $"script-src '{Hash(script)}'; style-src '{Hash(style)}'; img-src data:; "
                        + "base-uri 'none'; form-action 'none'\">");
                    break;
                case "TITLE": Text(output, Html(Shown(_options.Title))); break;
                case "STYLE": Text(output, $"<style>{style}</style>"); break;
                case "SCRIPT": Text(output, $"<script>{script}</script>"); break;
                case "FACTS": WriteFacts(output, gaps); break;
                case "PICTURE": WritePicture(output, gaps); break;
                case "TABLE": WriteTable(output); break;
                case "OVERVIEW": WriteOverview(output, gaps); break;
                case "PARTS":
                    scratch.Position = 0;
                    await scratch.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                    break;
                default: throw new InvalidOperationException($"The page has an unknown mark: {part[..end]}");
            }

            Text(output, part[(end + 3)..]);
        }
    }

    /// <summary>The facts as JSON. Packed like the numbers, so the browser finds damage in it too.</summary>
    private byte[] Index()
    {
        using var text = new MemoryStream();
        using var json = new Utf8JsonWriter(text);
        json.WriteStartObject();
        json.WriteNumber("version", SharedPageEncoder.VERSION);
        json.WriteString("title", Shown(_options.Title));
        // Text: a tick count is larger than the whole numbers that JavaScript holds exactly.
        json.WriteString("start", _startTicks.ToString(CultureInfo.InvariantCulture));
        json.WriteNumber("offset", (int)_options.UtcOffset.TotalMinutes);
        json.WriteNumber("rows", _rows);
        json.WriteNumber("samples", _samples);
        json.WriteNumber("period", _rowPeriod);
        // The readings per second of each board, or 0 when the boards differ or it is not stored.
        json.WriteNumber("hz", _boards.Select(b => b.Hz).Distinct().Count() == 1 ? Math.Max(0, _boards[0].Hz) : 0);
        json.WriteNumber("boards", _boards.Count);
        json.WriteString("app", _options.AppVersion);
        json.WriteStartObject("csv");
        json.WriteString("separator", _options.CsvDelimiter.ToString());
        json.WriteString("newLine", Environment.NewLine);
        json.WriteStartArray("headers");
        json.WriteStringValue(CsvExporter.EscapeField("Time", _options.CsvDelimiter));
        foreach (var header in _headers) { json.WriteStringValue(Clean(CsvExporter.EscapeField(header, _options.CsvDelimiter))); }
        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteStartArray("channels");
        for (var c = 0; c < _channels.Count; c++)
        {
            json.WriteStartObject();
            json.WriteString("name", _names[c]);
            json.WriteString("unit", _units[c]);
            json.WriteBoolean("digital", _channels[c].ChannelType == ChannelType.Digital);
            json.WriteBoolean("gapsKnown", _gaps[c].AreKnown);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteStartArray("parts");
        foreach (var part in _parts)
        {
            json.WriteStartArray();
            json.WriteNumberValue(part.Rows);
            json.WriteNumberValue(part.First);
            json.WriteNumberValue(part.Last);
            json.WriteNumberValue(part.Buckets);
            json.WriteEndArray();
        }

        json.WriteEndArray();
        json.WriteEndObject();
        json.Flush();
        return SharedPageEncoder.Gzip(text.ToArray());
    }

    /// <summary>
    /// The overview: the index, the times of the buckets, the facts of each part, then for each channel its lowest
    /// values, its highest values and the two sides of its gaps. A "=" in place of the gaps means those of the
    /// channel before it, which for one board are nearly always the same. An empty line means no gap.
    /// </summary>
    private void WriteOverview(Stream output, List<IReadOnlyList<(long Left, long Right)>> gaps)
    {
        Ascii(output, "<script type=\"text/plain\" id=\"overview\">");
        Block(output, Index());
        Line(SharedPageEncoder.Doubles([.. _bucketFirst]));
        Line(SharedPageEncoder.Doubles([.. _bucketLast]));
        Line(SharedPageEncoder.Doubles([.. _partFacts]));
        for (var c = 0; c < _channels.Count; c++)
        {
            Line(SharedPageEncoder.Doubles([.. _bucketMin[c]]));
            Line(SharedPageEncoder.Doubles([.. _bucketMax[c]]));
            if (c > 0 && gaps[c].SequenceEqual(gaps[c - 1])) { Ascii(output, "\n="); }
            else { Line(SharedPageEncoder.Doubles([.. gaps[c].SelectMany(g => new double[] { g.Left, g.Right })])); }
        }

        Ascii(output, "</script>\n");

        void Line(byte[] block)
        {
            output.WriteByte((byte)'\n');
            Block(output, block);
        }
    }

    private void WriteFacts(Stream output, List<IReadOnlyList<(long Left, long Right)>> gaps)
    {
        var start = new DateTime(_startTicks);
        var length = TimeSpan.FromTicks(_parts[^1].Last);
        var sign = _options.UtcOffset < TimeSpan.Zero ? "-" : "+";
        Fact("Start", start.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            + $" (UTC{sign}{_options.UtcOffset:hh\\:mm})");
        // Rounded, as LoggingSession.DurationDisplay is: the last sample is one step before the end.
        var whole = TimeSpan.FromSeconds(Math.Round(length.TotalSeconds, MidpointRounding.AwayFromZero));
        Fact("Length", length.TotalMinutes < 1
            ? $"{length.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s"
            : $"{(long)whole.TotalHours}:{whole.Minutes:00}:{whole.Seconds:00}");
        Fact("Channels", _channels.Count.ToString(CultureInfo.InvariantCulture));
        Fact("Samples", _samples.ToString("N0", CultureInfo.InvariantCulture));
        foreach (var (board, index) in _boards.Select((b, i) => (b, i)))
        {
            Fact(_boards.Count == 1 ? "Board" : $"Board {index + 1}",
                (_options.IncludeBoard
                    ? string.IsNullOrEmpty(board.Serial) ? board.Label : $"{board.Label}, serial number {board.Serial}"
                    : "left out by the sender")
                + (board.Hz > 0 ? $"; {board.Hz.ToString("N0", CultureInfo.InvariantCulture)} readings per second" : ""));
        }

        var known = _gaps.Any(g => g.AreKnown);
        var most = gaps.Max(g => g.Count);
        Fact("Gaps", !known ? "not known, because the recording does not store its rate"
            : most == 0 ? "none"
            : most.ToString("N0", CultureInfo.InvariantCulture) + (most == 1 ? " time" : " times") + " without readings");
        if (_options.IsIncomplete) { Fact("Note", "Only a part of the log: its import did not finish"); }

        void Fact(string name, string value) => Text(output, $"<div><dt>{Html(name)}</dt><dd><bdi>{Html(value)}</bdi></dd></div>\n");
    }

    private void WriteTable(Stream output)
    {
        for (var c = 0; c < _channels.Count; c++)
        {
            var facts = _facts[c];
            var none = facts.Numbers == 0;
            Text(output, $"<tr><th scope=\"row\"><bdi>{Html(_names[c])}</bdi></th><td>{Html(_units[c] ?? "")}</td>"
                + $"<td>{Number(facts.Min)}</td><td>{Number(facts.Max)}</td><td>{Number(facts.Sum / facts.Numbers)}</td>"
                + $"<td>{facts.Readings.ToString("N0", CultureInfo.InvariantCulture)}</td></tr>\n");

            string Number(double value) => none ? "" : value.ToString("G6", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>A plain picture of the whole recording, for a program that shows no JavaScript.</summary>
    private void WritePicture(Stream output, List<IReadOnlyList<(long Left, long Right)>> gaps)
    {
        var last = Math.Max(1, _parts[^1].Last);
        var height = _channels.Count * PICTURE_LANE;
        Text(output, $"<svg viewBox=\"0 0 {PICTURE_COLUMNS} {height}\" preserveAspectRatio=\"none\" role=\"img\" aria-label=\"The whole recording, one lane for each channel\">");
        var useRows = _parts.Count == 1;
        for (var c = 0; c < _channels.Count; c++)
        {
            var min = new double[PICTURE_COLUMNS];
            var max = new double[PICTURE_COLUMNS];
            Array.Fill(min, double.PositiveInfinity);
            Array.Fill(max, double.NegativeInfinity);
            if (useRows)
            {
                for (var i = 0; i < _rowsInLastPart; i++)
                {
                    if (_present[c][i] && double.IsFinite(_values[c][i])) { Put(_ticks[i], _values[c][i], _values[c][i]); }
                }
            }
            else
            {
                for (var b = 0; b < _bucketFirst.Count; b++)
                {
                    if (double.IsNaN(_bucketMin[c][b])) { continue; }
                    // No bucket covers a pause, so its middle is a good place for it, and an edge is drawn once.
                    Put((_bucketFirst[b] + _bucketLast[b]) / 2, _bucketMin[c][b], _bucketMax[c][b]);
                }
            }

            void Put(double at, double low, double high)
            {
                var column = (int)Math.Min(PICTURE_COLUMNS - 1, at / last * PICTURE_COLUMNS);
                min[column] = Math.Min(min[column], low);
                max[column] = Math.Max(max[column], high);
            }

            double lowest = _facts[c].Min, range = _facts[c].Max - _facts[c].Min;
            var path = new StringBuilder();
            var gap = 0;
            var before = -1;
            var yBefore = 0.0;
            for (var x = 0; x < PICTURE_COLUMNS; x++)
            {
                if (min[x] > max[x]) { continue; }

                // The rule of drawLine in page.js: a gap between the last column and this one breaks the line.
                while (gap < gaps[c].Count && gaps[c][gap].Right / (double)last * PICTURE_COLUMNS <= before + 1) { gap++; }
                var broken = before < 0 || (gap < gaps[c].Count && gaps[c][gap].Left / (double)last * PICTURE_COLUMNS < x);
                double y0 = Y(min[x]), y1 = Y(max[x]);
                if (!broken && Math.Abs(yBefore - y1) < Math.Abs(yBefore - y0)) { (y0, y1) = (y1, y0); }
                path.Append(CultureInfo.InvariantCulture, $"{(broken ? 'M' : 'L')}{x} {y0:0.#}V{y1:0.#}");
                before = x;
                yBefore = y1;
            }

            Text(output, $"<path d=\"{path}\"/>");

            double Y(double value)
            {
                var part = range > 0 && double.IsFinite(range) ? (value - lowest) / range : 0.5;
                return ((c + 1) * PICTURE_LANE) - 4 - (part * (PICTURE_LANE - 8));
            }
        }

        Text(output, "</svg>");
    }

    private static string Html(string text) => WebUtility.HtmlEncode(Clean(text));

    /// <summary>
    /// User text as the page shows it. A control character, and one that turns the direction of the text
    /// around it (which can make a name read as another one), becomes U+FFFD. The headers of the CSV keep
    /// the text as it is.
    /// </summary>
    private static string Shown(string text) => Clean(string.Concat(text.Select(c =>
        c is '\r' or '\n' or '\t' ? ' ' : char.IsControl(c) || c is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') ? '\uFFFD' : c)));

    /// <summary>The text without a half of a surrogate pair, which the JSON writer refuses.</summary>
    private static string Clean(string text) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));

    private static string Hash(string text) => "sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // Base64 has no character that can end the script element that holds it.
    private static void Block(Stream output, byte[] block)
    {
        var text = new byte[Base64.GetMaxEncodedToUtf8Length(block.Length)];
        Base64.EncodeToUtf8(block, text, out _, out var written);
        output.Write(text, 0, written);
    }

    private static void Ascii(Stream output, string text) => output.Write(Encoding.ASCII.GetBytes(text));

    private static void Text(Stream output, string text) => output.Write(Encoding.UTF8.GetBytes(text));

    private static string Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("SharedPage." + name)
            ?? throw new InvalidOperationException($"The app does not hold {name}.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        // A browser reads CR LF as LF before it checks the hash in the policy.
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
    #endregion

    /// <summary>Counts the bytes, because not each destination can say its length.</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        internal long Count { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Count;
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); Count += count; }
        public override void Write(ReadOnlySpan<byte> buffer) { inner.Write(buffer); Count += buffer.Length; }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            Count += buffer.Length;
        }
    }
}
