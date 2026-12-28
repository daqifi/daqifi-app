using System.Globalization;
using System.Text;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.SignalLab.Analysis;
using SkiaSharp;

namespace Daqifi.SignalLab;

/// <summary>The recording was deleted while the report was made.</summary>
internal sealed class RecordingGoneException : Exception;

/// <summary>The two weights of the font of a report.</summary>
internal sealed record ReportFonts(SKTypeface Regular, SKTypeface Bold) : IDisposable
{
    public void Dispose()
    {
        Regular.Dispose();
        Bold.Dispose();
    }
}

/// <summary>
/// The lowest and the highest value of a signal in each column of a plot. A line through some of the samples could leave out
/// the one that failed the test.
/// </summary>
/// <param name="Columns">NaN where a column has no sample.</param>
/// <param name="Breaks">The columns that start after a gap.</param>
internal sealed record PlotColumns((double Low, double High)[] Columns, IReadOnlySet<int> Breaks)
{
    /// <returns>Null when the recording is not there any more.</returns>
    public static PlotColumns? Read(IRecording recording, SignalKey signal, long fromTicks, long toTicks, int count)
    {
        var columns = Enumerable.Repeat((Low: double.NaN, High: double.NaN), count).ToArray();
        var breaks = new HashSet<int>();
        var width = Math.Max(1.0, toTicks - fromTicks);
        var reader = new RunReader((value, tick, isStart) =>
        {
            var at = Math.Clamp((int)((tick - fromTicks) / width * count), 0, count - 1);
            if (isStart) { breaks.Add(at); }
            var (low, high) = columns[at];
            columns[at] = double.IsNaN(low) ? (value, value) : (Math.Min(low, value), Math.Max(high, value));
        });
        if (!recording.ReadAll(signal, fromTicks, toTicks, block => reader.Feed(block.Values, block.Ticks), CancellationToken.None)) { return null; }
        reader.End();
        return new PlotColumns(columns, breaks);
    }
}

/// <summary>The PDF of a test: the verdict, the limits with what was measured, and a plot of each channel.</summary>
internal sealed class TestReport
{
    private const float Margin = 48;
    private const float PlotHeight = 120;
    private const int PlotColumnsCount = 600;

    private static readonly SKColor Ink = new(0x1A, 0x1D, 0x21);
    private static readonly SKColor Faint = new(0x5F, 0x66, 0x70);
    private static readonly SKColor Rule = new(0xD5, 0xD9, 0xDE);
    private static readonly SKColor Line = new(0x0B, 0x6F, 0x9C);
    private static readonly SKColor Limit = new(0xC6, 0x28, 0x28);

    private readonly ReportFonts _fonts;
    private readonly SKSize _size;
    private readonly List<List<Action<SKCanvas>>> _pages = [[]];

    /// <summary>The fonts for what the font of the app does not have, by their name.</summary>
    private readonly Dictionary<string, SKTypeface> _others = [];
    private float _y = Margin;

    private TestReport(ReportFonts fonts, SKSize size) => (_fonts, _size) = (fonts, size);

    private float Width => _size.Width - 2 * Margin;

    /// <param name="withSerial">Whether the report names the device by its serial number. A report is often sent to others.</param>
    /// <exception cref="RecordingGoneException">The recording is not there any more.</exception>
    public static byte[] Create(IRecording recording, RecordedTest result, long origin, DateTime now, ReportFonts fonts, bool isA4, bool withSerial)
    {
        var report = new TestReport(fonts, isA4 ? new SKSize(595, 842) : new SKSize(612, 792));
        try
        {
            report.AddHead(result, now, withSerial);
            report.AddTable(result, origin);
            report.AddPlots(recording, result, origin);
            return report.Write(result.Test.Name, now);
        }
        finally
        {
            foreach (var other in report._others.Values) { other.Dispose(); }
        }
    }

    internal static IReadOnlyList<string> SerialsOf(RecordedTest result) =>
        [.. result.Channels.Where(c => c.Signal is not null)
            .Select(c => $"{result.Test.BoardOf(c.Limit)} {DeviceSerials.ToDisplay(c.Signal!.Value.DeviceSerial)}".Trim()).Distinct()];

    private void AddHead(RecordedTest result, DateTime now, bool withSerial)
    {
        var verdict = TestText.Of(result.Verdict);
        var badge = Measure(verdict, 15, isBold: true) + 24;
        var top = _y;
        Draw(c =>
        {
            using var paint = new SKPaint { Color = ColorOf(result.Verdict), IsAntialias = true };
            c.DrawRoundRect(_size.Width - Margin - badge, top, badge, 28, 4, 4, paint);
        });
        Text(verdict, _size.Width - Margin - badge + 12, top + 19.5f, 15, SKColors.White, isBold: true);
        foreach (var line in Wrap(result.Test.Name, 20, Width - badge - 16, isBold: true))
        {
            Text(line, Margin, _y + 20, 20, Ink, isBold: true);
            _y += 26;
        }

        _y = Math.Max(_y, top + 28) + 14;
        var culture = CultureInfo.CurrentCulture;
        if (result.Facts is { } facts)
        {
            Fact("Recording", facts.Name);
            Fact("Recorded", facts.Start.ToString("f", culture));
        }

        var channels = result.Channels.Where(c => c.Samples.Count > 0).ToArray();
        if (withSerial && SerialsOf(result) is { Count: > 0 } serials)
        {
            Fact(serials.Count == 1 ? "Device" : "Devices", string.Join(", ", serials));
        }

        if (channels.Length > 0)
        {
            var length = channels.Max(c => c.Samples.LastTicks) - channels.Min(c => c.Samples.FirstTicks);
            Fact("Checked", $"{channels.Sum(c => c.Samples.Count).ToString("N0", culture)} samples, {TestText.Length(length)}");
        }

        Fact("Report made", $"{now.ToString("f", culture)}, DAQiFi {AppVersion.Semantic}");
        if (TestText.Recording(result.Facts) is { Length: > 0 } note)
        {
            _y += 4;
            Paragraph(note, 9.5f, Ink);
        }

        _y += 12;

        void Fact(string name, string value)
        {
            var isFirst = true;
            foreach (var line in Wrap(value, 9.5f, Width - 90))
            {
                Need(15);
                if (isFirst) { Text(name, Margin, _y + 10, 9.5f, Faint); }
                Text(line, Margin + 90, _y + 10, 9.5f, Ink);
                (_y, isFirst) = (_y + 15, false);
            }
        }
    }

    private void AddTable(RecordedTest result, long origin)
    {
        float[] at = [Margin, Margin + Width * 0.24f, Margin + Width * 0.41f, Margin + Width * 0.58f];
        var right = _size.Width - Margin;
        Head();
        foreach (var channel in result.Channels)
        {
            var details = Wrap(TestText.Detail(channel, origin), 8.5f, Width).ToArray();
            string[][] cells =
            [
                Wrap(result.Test.NameOf(channel.Limit), 9.5f, at[1] - at[0] - 8).ToArray(),
                Wrap(RecordedTest.TextOf(channel.Limit.Low, channel.Limit.Unit), 9.5f, at[2] - at[1] - 8).ToArray(),
                Wrap(RecordedTest.TextOf(channel.Limit.High, channel.Limit.Unit), 9.5f, at[3] - at[2] - 8).ToArray(),
                Wrap(TestText.Measured(channel), 9.5f, right - at[3] - 78).ToArray(),
            ];
            var lines = cells.Max(c => c.Length);
            if (Need(14 * lines + 12 * details.Length + 10)) { Head(); }
            for (var column = 0; column < cells.Length; column++)
            {
                for (var n = 0; n < cells[column].Length; n++) { Text(cells[column][n], at[column], _y + 14 + 14 * n, 9.5f, Ink); }
            }

            var verdict = TestText.Of(channel.Verdict);
            Text(verdict, right - Measure(verdict, 9.5f, isBold: true), _y + 14, 9.5f, ColorOf(channel.Verdict), isBold: true);
            _y += 14 * lines + 5;
            foreach (var line in details)
            {
                Text(line, Margin, _y + 9, 8.5f, Faint);
                _y += 12;
            }

            _y += 4;
            HorizontalRule(_y);
        }

        _y += 18;

        void Head()
        {
            string[] names = ["Channel", "Lowest allowed", "Highest allowed", "Measured"];
            for (var n = 0; n < names.Length; n++) { Text(names[n], at[n], _y + 9, 8.5f, Faint); }
            Text("Result", right - Measure("Result", 8.5f), _y + 9, 8.5f, Faint);
            _y += 15;
            HorizontalRule(_y);
        }
    }

    private void AddPlots(IRecording recording, RecordedTest result, long origin)
    {
        var channels = result.Channels.Where(c => c is { Samples.Count: > 1, Signal: not null }).ToArray();
        if (channels.Length == 0) { return; }
        var (from, to) = (channels.Min(c => c.Samples.FirstTicks), channels.Max(c => c.Samples.LastTicks));
        foreach (var channel in channels)
        {
            var columns = PlotColumns.Read(recording, channel.Signal!.Value, from, to, PlotColumnsCount) ?? throw new RecordingGoneException();
            Need(PlotHeight + 46);
            Text(result.Test.NameOf(channel.Limit), Margin, _y + 10, 10, Ink, isBold: true);
            _y += 18;
            AddPlot(channel, columns, (from - origin) / (double)TimeSpan.TicksPerMillisecond, (to - origin) / (double)TimeSpan.TicksPerMillisecond);
            _y += PlotHeight + 28;
        }
    }

    private void AddPlot(ChannelResult channel, PlotColumns columns, double fromMs, double toMs)
    {
        const float axis = 70;
        var limit = channel.Limit;
        double[] levels = [.. new[] { limit.Low, limit.High }.OfType<double>()];
        var (low, high) = (Math.Min(channel.Samples.Minimum, levels.Min()), Math.Max(channel.Samples.Maximum, levels.Max()));
        var room = high > low ? (high - low) * 0.08 : Math.Max(Math.Abs(high) * 0.01, 1e-9);
        (low, high) = (low - room, high + room);
        var area = new SKRect(Margin + axis, _y, _size.Width - Margin, _y + PlotHeight);
        var step = area.Width / columns.Columns.Length;
        float PlaceOf(double value) => (float)(area.Bottom - (value - low) / (high - low) * area.Height);

        Draw(c =>
        {
            using var frame = new SKPaint { Color = Rule, Style = SKPaintStyle.Stroke, StrokeWidth = 0.75f };
            c.DrawRect(area, frame);
            using var path = PathOf(columns);
            using var trace = new SKPaint
            {
                Color = Line, Style = SKPaintStyle.Stroke, StrokeWidth = 0.8f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true,
            };
            c.DrawPath(path, trace);
            using var dashes = SKPathEffect.CreateDash([4, 3], 0);
            using var line = new SKPaint { Color = Limit, Style = SKPaintStyle.Stroke, StrokeWidth = 1, PathEffect = dashes, IsAntialias = true };
            foreach (var level in levels) { c.DrawLine(area.Left, PlaceOf(level), area.Right, PlaceOf(level), line); }
        });

        // The limits have their names first. A value that would lie over one of them is in the table.
        var taken = new List<float>();
        foreach (var (value, color) in levels.Select(l => (l, Limit)).Append((channel.Samples.Maximum, Ink)).Append((channel.Samples.Minimum, Ink)))
        {
            var place = PlaceOf(value);
            if (taken.Any(t => Math.Abs(t - place) < 10)) { continue; }
            taken.Add(place);
            var text = Fit(color == Limit ? RecordedTest.TextOf((double?)value, limit.Unit) : RecordedTest.TextOf(value, limit), 8, axis - 8);
            Text(text, area.Left - 6 - Measure(text, 8), place + 3, 8, color);
        }

        var culture = CultureInfo.CurrentCulture;
        var interval = (toMs - fromMs) / 1000;
        var (start, end) = (ElapsedTimeFormat.FormatPrecise(fromMs, culture, sampleIntervalMs: interval), ElapsedTimeFormat.FormatPrecise(toMs, culture, sampleIntervalMs: interval));
        Text(start, area.Left, area.Bottom + 11, 8, Faint);
        Text(end, area.Right - Measure(end, 8), area.Bottom + 11, 8, Faint);

        SKPath PathOf(PlotColumns plot)
        {
            var path = new SKPath();
            var isNew = true;
            var last = double.NaN;
            for (var n = 0; n < plot.Columns.Length; n++)
            {
                var (first, second) = plot.Columns[n];
                if (double.IsNaN(first)) { continue; }
                // The end that is nearer to the last point comes first, so the line does not cross the column two times.
                if (Math.Abs(second - last) < Math.Abs(first - last)) { (first, second) = (second, first); }
                var x = area.Left + (n + 0.5f) * step;
                if (isNew || plot.Breaks.Contains(n)) { path.MoveTo(x, PlaceOf(first)); }
                else { path.LineTo(x, PlaceOf(first)); }
                // Also when the two are the same: the round end makes a dot of a single sample.
                path.LineTo(x, PlaceOf(second));
                (last, isNew) = (second, false);
            }

            return path;
        }
    }

    private static SKColor ColorOf(TestVerdict verdict) => verdict switch
    {
        TestVerdict.Pass => new SKColor(0x1B, 0x7F, 0x3B),
        TestVerdict.Fail => Limit,
        _ => new SKColor(0x9A, 0x5B, 0x00),
    };

    /// <summary>Starts a new page when the rest of this one has no room.</summary>
    /// <returns>Whether it did.</returns>
    private bool Need(float height)
    {
        if (_y + height <= _size.Height - Margin) { return false; }
        _pages.Add([]);
        _y = Margin;
        return true;
    }

    private void Draw(Action<SKCanvas> draw) => _pages[^1].Add(draw);

    private void HorizontalRule(float y) => Draw(c =>
    {
        using var paint = new SKPaint { Color = Rule, StrokeWidth = 0.75f };
        c.DrawLine(Margin, y, _size.Width - Margin, y, paint);
    });

    private void Paragraph(string text, float size, SKColor color)
    {
        foreach (var line in Wrap(text, size, Width))
        {
            Need(size + 4);
            Text(line, Margin, _y + size, size, color);
            _y += size + 4;
        }
    }

    private void Text(string text, float x, float y, float size, SKColor color, bool isBold = false) =>
        Draw(c => TextOn(c, text, x, y, size, color, isBold));

    private void TextOn(SKCanvas canvas, string text, float x, float y, float size, SKColor color, bool isBold = false)
    {
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        foreach (var (part, face) in Parts(text, isBold))
        {
            using var font = new SKFont(face, size);
            canvas.DrawText(part, x, y, font, paint);
            x += font.MeasureText(part);
        }
    }

    private float Measure(string text, float size, bool isBold = false)
    {
        var width = 0f;
        foreach (var (part, face) in Parts(text, isBold))
        {
            using var font = new SKFont(face, size);
            width += font.MeasureText(part);
        }

        return width;
    }

    /// <summary>The text in parts of one font each. A name in Japanese needs another font than the one of the app.</summary>
    private IEnumerable<(string Text, SKTypeface Face)> Parts(string text, bool isBold)
    {
        var own = isBold ? _fonts.Bold : _fonts.Regular;
        var (part, face) = (new StringBuilder(), own);
        foreach (var rune in text.EnumerateRunes())
        {
            var next = own.ContainsGlyph(rune.Value) ? own : Other(rune.Value) ?? own;
            if (next != face && part.Length > 0)
            {
                yield return (part.ToString(), face);
                part.Clear();
            }

            face = next;
            part.Append(rune.ToString());
        }

        if (part.Length > 0) { yield return (part.ToString(), face); }
    }

    private SKTypeface? Other(int character)
    {
        if (_others.Values.FirstOrDefault(f => f.ContainsGlyph(character)) is { } known) { return known; }
        if (SKFontManager.Default.MatchCharacter(character) is not { } face) { return null; }
        return _others.TryAdd(face.FamilyName, face) ? face : _others[face.FamilyName];
    }

    /// <summary>The text in lines that are not wider than <paramref name="width"/>. A long word breaks in the middle.</summary>
    private IEnumerable<string> Wrap(string text, float size, float width, bool isBold = false)
    {
        var line = string.Empty;
        foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var rest = word;
            if (line.Length > 0)
            {
                if (Measure($"{line} {rest}", size, isBold) <= width)
                {
                    line = $"{line} {rest}";
                    continue;
                }

                yield return line;
            }

            while (Measure(rest, size, isBold) > width)
            {
                var most = StringInfo.ParseCombiningCharacters(rest).Skip(1).TakeWhile(n => Measure(rest[..n], size, isBold) <= width).LastOrDefault();
                // Not one character fits: it is wider than the column, and there is nothing to break.
                if (most == 0) { break; }
                yield return rest[..most];
                rest = rest[most..];
            }

            line = rest;
        }

        if (line.Length > 0) { yield return line; }
    }

    private string Fit(string text, float size, float width) =>
        Measure(text, size) <= width ? text : Wrap(text, size, width - Measure("…", size)).First() + "…";

    private byte[] Write(string title, DateTime now)
    {
        using var memory = new MemoryStream();
        using (var document = SKDocument.CreatePdf(memory, new SKDocumentPdfMetadata { Title = title, Creator = "DAQiFi", Producer = "DAQiFi", Creation = now }))
        {
            for (var n = 0; n < _pages.Count; n++)
            {
                var canvas = document.BeginPage(_size.Width, _size.Height);
                foreach (var draw in _pages[n]) { draw(canvas); }
                var number = $"Page {n + 1} of {_pages.Count}";
                TextOn(canvas, Fit(title, 8, Width - 80), Margin, _size.Height - 26, 8, Faint);
                TextOn(canvas, number, _size.Width - Margin - Measure(number, 8), _size.Height - 26, 8, Faint);
                document.EndPage();
            }

            document.Close();
        }

        return memory.ToArray();
    }
}
