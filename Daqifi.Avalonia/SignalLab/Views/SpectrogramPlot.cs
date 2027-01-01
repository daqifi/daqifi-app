using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Daqifi.Desktop.Helpers;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab.Views;

/// <summary>
/// Draws a <see cref="Spectrogram"/>: the time to the right, the frequency up, and the power as a colour. The desktop and the
/// phone use the same control.
/// </summary>
public sealed class SpectrogramPlot : LabPlot
{
    public static readonly StyledProperty<Spectrogram?> SpectrogramProperty = AvaloniaProperty.Register<SpectrogramPlot, Spectrogram?>(nameof(Spectrogram));
    public static readonly StyledProperty<SpectrumFrame?> FrameProperty = AvaloniaProperty.Register<SpectrogramPlot, SpectrumFrame?>(nameof(Frame));
    public static readonly StyledProperty<bool> IsLogFrequencyProperty = AvaloniaProperty.Register<SpectrogramPlot, bool>(nameof(IsLogFrequency));
    public static readonly StyledProperty<long?> OriginProperty = AvaloniaProperty.Register<SpectrogramPlot, long?>(nameof(Origin));

    /// <summary>The span of the colours in decibels, below the highest cell.</summary>
    private const double LeastDecibels = 60;
    private const double MostDecibels = 120;

    /// <summary>A narrower plot has no scale of the colours. The readout has the number too.</summary>
    private const double WidthForScale = 480;

    // Dark to bright in even steps, also for an eye that does not see red and green apart.
    private static readonly uint[] Palette = MakePalette(0x03030A, 0x1B0C41, 0x4A0C6B, 0x781C6D, 0xA52C60, 0xCF4446, 0xED6925, 0xFB9B06, 0xF7D13D, 0xFCFFA4);

    /// <summary>From <see cref="Spectrogram.Silence"/> up, one for each decibel.</summary>
    private const int LevelCount = 800;

    private readonly SteadyRange _range = new();
    private readonly int[] _levels = new int[LevelCount];
    private float[] _cells = [];
    private float[] _shown = [];
    private uint[] _pixels = [];
    private WriteableBitmap? _bitmap;
    private (Spectrogram?, long Version, bool IsLog, double Low, double High, PixelSize Size) _drawn;
    private (long EndTicks, FrequencyScale Scale) _extent;

    static SpectrogramPlot()
    {
        AffectsRender<SpectrogramPlot>(SpectrogramProperty, FrameProperty, IsLogFrequencyProperty, OriginProperty);
        TraceProperty.Changed.AddClassHandler<SpectrogramPlot>((plot, _) => plot._range.Reset());
    }

    public Spectrogram? Spectrogram { get => GetValue(SpectrogramProperty); set => SetValue(SpectrogramProperty, value); }

    /// <summary>The newest frame: the <see cref="Spectrogram"/> has a new column with it, and stays the same object.</summary>
    public SpectrumFrame? Frame { get => GetValue(FrameProperty); set => SetValue(FrameProperty, value); }

    public bool IsLogFrequency { get => GetValue(IsLogFrequencyProperty); set => SetValue(IsLogFrequencyProperty, value); }

    /// <summary>The time that is 0 on the axis, for a recording. Null for live samples: the newest column is 0 then.</summary>
    public long? Origin { get => GetValue(OriginProperty); set => SetValue(OriginProperty, value); }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _bitmap?.Dispose();
        _bitmap = null;
        _drawn = default;
    }

    protected override void Draw(DrawingContext context)
    {
        if (Spectrogram is not { } spectrogram) { return; }
        var axis = Layout("888.8 kHz", AxisFontSize, AxisBrush).Width;
        var left = Math.Ceiling(axis) + 14;
        var hasScale = Bounds.Width >= WidthForScale;
        var right = hasScale ? 64 : RightMargin;
        var area = new Rect(left, TopMargin, Math.Max(0, Bounds.Width - left - right), Math.Max(0, Bounds.Height - TopMargin - BottomMargin));
        if (area.Width < 40 || area.Height < 30) { return; }

        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        // One pixel of the screen for each pixel of the picture, or the draw leaves out rows, and a pure tone is one row high.
        Paint(spectrogram, new PixelSize(
            Math.Min(spectrogram.Columns, (int)Math.Ceiling(area.Width * scaling)), Math.Min(Spectrogram.Rows, (int)Math.Ceiling(area.Height * scaling))));
        if (_bitmap is null || _extent.Scale.ToHz <= 0) { return; }

        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.LowQuality }))
        {
            context.DrawImage(_bitmap, new Rect(_bitmap.Size), area);
        }

        DrawAxes(context, spectrogram, area);
        if (hasScale) { DrawScale(context, new Rect(area.Right + 12, area.Top, 8, area.Height)); }
        if (Pointer is { } pointer && area.Contains(pointer)) { DrawReadout(context, spectrogram, area, pointer); }
    }

    /// <summary>
    /// The axis. The rows of live samples have equal steps, so a logarithmic axis picks from them and can start only at the first one.
    /// </summary>
    private FrequencyScale Axis => _extent.Scale.IsLog == IsLogFrequency ? _extent.Scale
        : new FrequencyScale(IsLogFrequency ? Math.Max(_extent.Scale.FromHz, _extent.Scale.ToHz / Spectrogram.Rows) : _extent.Scale.FromHz, _extent.Scale.ToHz, IsLogFrequency);

    /// <summary>The row of the cells at a part of the height, 0 at the bottom.</summary>
    private int RowAt(double part) => Math.Clamp((int)(_extent.Scale.PartOf(Axis.Hz(part)) * Spectrogram.Rows), 0, Spectrogram.Rows - 1);

    /// <summary>
    /// Makes a smaller picture of the cells, with its top row first. Each pixel has the highest cell of its place, so a thin line
    /// and a short sound stay.
    /// </summary>
    /// <param name="rows">The first and the last row of the cells in each row of the picture.</param>
    internal static void Shrink(ReadOnlySpan<float> cells, int columns, ReadOnlySpan<(int First, int Last)> rows, int width, Span<float> picture)
    {
        picture.Fill(float.NaN);
        for (var column = 0; column < columns; column++)
        {
            var x = (int)((long)column * width / columns);
            for (var y = 0; y < rows.Length; y++)
            {
                ref var highest = ref picture[y * width + x];
                for (var row = rows[y].First; row <= rows[y].Last; row++)
                {
                    var cell = cells[column * Spectrogram.Rows + row];
                    // Also when there is no number yet.
                    if (!(highest >= cell) && !float.IsNaN(cell)) { highest = cell; }
                }
            }
        }
    }

    /// <summary>The rows of the cells in each row of a picture of this height. The part of a pixel keeps a row at its edge out.</summary>
    private (int First, int Last)[] RowsOf(int height) =>
        [.. Enumerable.Range(0, height).Select(y => (RowAt(1 - (y + 0.999) / height), RowAt(1 - (y + 0.001) / height)))];

    /// <summary>Makes the picture again when there is a new column, another range, another axis or another size.</summary>
    private void Paint(Spectrogram spectrogram, PixelSize size)
    {
        var version = spectrogram.Version;
        var hasNew = _drawn.Item1 != spectrogram || _drawn.Version != version;
        if (hasNew)
        {
            // Another part of a recording, or other frequencies. Nothing draws it again later, when the old range may go.
            if (_drawn.Item1 != spectrogram) { _range.Reset(); }
            if (_cells.Length != spectrogram.Columns * Spectrogram.Rows)
            {
                _cells = new float[spectrogram.Columns * Spectrogram.Rows];
            }

            _extent = spectrogram.Copy(_cells);
        }

        FitRange();
        var wanted = (spectrogram, version, IsLogFrequency, _range.Low, _range.High, size);
        if (_bitmap is not null && _drawn == wanted) { return; }
        _drawn = wanted;

        if (_bitmap?.PixelSize != size)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            _shown = new float[size.Width * size.Height];
            _pixels = new uint[_shown.Length];
        }

        Shrink(_cells, spectrogram.Columns, RowsOf(size.Height), size.Width, _shown);
        var factor = (Palette.Length - 1) / (_range.High - _range.Low);
        for (var i = 0; i < _shown.Length; i++)
        {
            _pixels[i] = float.IsNaN(_shown[i]) ? 0 : Palette[(int)Math.Clamp((_shown[i] - _range.Low) * factor, 0, Palette.Length - 1)];
        }

        using var target = _bitmap.Lock();
        unsafe
        {
            for (var y = 0; y < size.Height; y++)
            {
                _pixels.AsSpan(y * size.Width, size.Width).CopyTo(new Span<uint>((byte*)target.Address + y * target.RowBytes, size.Width));
            }
        }
    }

    private void FitRange()
    {
        // The highest cell, and the level that one cell of ten is below: the noise. Its deepest dips would make all of it bright.
        Array.Clear(_levels);
        var (highest, count) = (double.NegativeInfinity, 0);
        for (var i = 0; i < _cells.Length; i++)
        {
            // Row 0 can have 0 Hz, which is always empty.
            if (i % Spectrogram.Rows == 0 || float.IsNaN(_cells[i])) { continue; }
            highest = Math.Max(highest, _cells[i]);
            _levels[LevelOf(_cells[i])]++;
            count++;
        }

        if (count == 0) { highest = 0; }
        var lowest = 0;
        for (var seen = 0; lowest < _levels.Length - 1 && seen + _levels[lowest] <= count / 10; lowest++) { seen += _levels[lowest]; }
        // Not -0, which has a sign when it is text.
        var high = Math.Ceiling(highest / 10) * 10 + 0.0;
        var low = Math.Floor((lowest + Spectrogram.Silence) / 10) * 10;
        _range.Fit(Math.Clamp(low, high - MostDecibels, high - LeastDecibels), high, NowSeconds);

        static int LevelOf(float decibels) => (int)Math.Clamp(decibels - Spectrogram.Silence, 0, LevelCount - 1);
    }

    private void DrawAxes(DrawingContext context, Spectrogram spectrogram, Rect area)
    {
        var axis = Axis;
        var lines = IsLogFrequency
            ? LogLines(axis)
            : AxisScale.Lines(axis.FromHz, axis.ToHz, AxisScale.Step(axis.ToHz - axis.FromHz, (int)Math.Clamp(area.Height / 40, 2, 8)));
        foreach (var hz in lines) { DrawValueLine(context, area, area.Bottom - area.Height * axis.PartOf(hz), SpectrumPlot.ShortFrequency(hz), withLine: hz > axis.FromHz); }

        // The same clock as the plot of a recording has.
        var from = StartMs(spectrogram);
        var span = spectrogram.Columns * spectrogram.SecondsPerColumn * ElapsedTimeFormat.MS_PER_SECOND;
        var step = ElapsedTimeFormat.ChooseMajorStep(span, area.Width, maxIntervalSize: 90);
        var hasHours = ElapsedTimeFormat.NeedsHours(from, from + span);
        DrawPlaces(context, area, AxisScale.Lines(from, from + span, step)
            .Select(ms => (area.Left + area.Width * (ms - from) / span, ElapsedTimeFormat.Format(ms, step, hasHours, CultureInfo.CurrentCulture), false)));
    }

    /// <summary>The decades, or also the lines between them when the axis is too short for two decades.</summary>
    private static IEnumerable<double> LogLines(FrequencyScale axis)
    {
        var lines = AxisScale.LogLines(axis.FromHz, axis.ToHz).ToList();
        return lines.Where(l => l.IsDecade || lines.Count(x => x.IsDecade) < 2).Select(l => l.Value);
    }

    /// <summary>The time of the left edge, in milliseconds from the 0 of the axis.</summary>
    private double StartMs(Spectrogram spectrogram) =>
        (Origin is { } origin ? (_extent.EndTicks - origin) / (double)TimeSpan.TicksPerMillisecond : 0)
        - spectrogram.Columns * spectrogram.TicksPerColumn / (double)TimeSpan.TicksPerMillisecond;

    private void DrawScale(DrawingContext context, Rect bar)
    {
        var stops = Enumerable.Range(0, 9).Select(i => new ImmutableGradientStop(i / 8.0, Color.FromUInt32(Palette[(Palette.Length - 1) * (8 - i) / 8])));
        context.FillRectangle(new ImmutableLinearGradientBrush([.. stops],
            startPoint: new RelativePoint(0, bar.Top, RelativeUnit.Absolute), endPoint: new RelativePoint(0, bar.Bottom, RelativeUnit.Absolute)), bar);
        var top = Layout(_range.High.ToString("F0", CultureInfo.CurrentCulture), AxisFontSize, AxisBrush);
        var unit = Layout($"dB{Unit}", AxisFontSize, AxisBrush);
        var bottom = Layout(_range.Low.ToString("F0", CultureInfo.CurrentCulture), AxisFontSize, AxisBrush);
        context.DrawText(top, new Point(bar.Right + 6, bar.Top - top.Height / 2));
        context.DrawText(unit, new Point(bar.Right + 6, bar.Center.Y - unit.Height / 2));
        context.DrawText(bottom, new Point(bar.Right + 6, bar.Bottom - bottom.Height / 2));
    }

    private void DrawReadout(DrawingContext context, Spectrogram spectrogram, Rect area, Point pointer)
    {
        var column = Math.Clamp((int)((pointer.X - area.Left) / area.Width * spectrogram.Columns), 0, spectrogram.Columns - 1);
        // The highest cell close to the pointer, so the user need not hit a thin line exactly.
        var (from, to) = (RowAt((area.Bottom - pointer.Y - 6) / area.Height), RowAt((area.Bottom - pointer.Y + 6) / area.Height));
        var row = from;
        for (var r = from; r <= to; r++) { if (Cell(r) > Cell(row)) { row = r; } }

        var line = new Pen(AxisText);
        context.DrawLine(line, new Point(pointer.X, area.Top), new Point(pointer.X, area.Bottom));
        var scale = _extent.Scale;
        var hz = scale.Hz((row + 0.5) / Spectrogram.Rows);
        var height = scale.Hz((row + 1.0) / Spectrogram.Rows) - scale.Hz((double)row / Spectrogram.Rows);
        var y = Math.Clamp(area.Bottom - area.Height * Axis.PartOf(hz), area.Top, area.Bottom);
        context.DrawLine(line, new Point(area.Left, y), new Point(area.Right, y));

        var interval = spectrogram.TicksPerColumn / (double)TimeSpan.TicksPerMillisecond;
        var ms = StartMs(spectrogram) + (column + 0.5) * interval;
        var value = Cell(row);
        var power = float.IsNaN(value) ? "no samples" : $"{value.ToString("F0", CultureInfo.CurrentCulture)} dB{Unit}";
        // A row is as wide as this, so more digits would say too much.
        var label = Layout($"{LabFormat.Frequency(hz, 10 * height)}   {power}   {ElapsedTimeFormat.FormatPrecise(ms, CultureInfo.CurrentCulture, sampleIntervalMs: interval)}", LabelFontSize, TextBrush);
        var chip = ChipFor(label, new Point(pointer.X + 10, area.Top + 4), area);
        if (pointer.X + 10 + chip.Width > area.Right) { chip = ChipFor(label, new Point(pointer.X - 10 - chip.Width, area.Top + 4), area); }
        DrawChip(context, label, chip);

        float Cell(int r) => _cells[column * Spectrogram.Rows + r];
    }

    private static uint[] MakePalette(params uint[] stops)
    {
        var colors = new uint[256];
        for (var i = 0; i < colors.Length; i++)
        {
            var place = i / (colors.Length - 1.0) * (stops.Length - 1);
            var from = Math.Min((int)place, stops.Length - 2);
            var share = place - from;
            uint Mix(int shift) => (uint)Math.Round((stops[from] >> shift & 0xFF) * (1 - share) + (stops[from + 1] >> shift & 0xFF) * share);
            colors[i] = 0xFF000000 | Mix(16) << 16 | Mix(8) << 8 | Mix(0);
        }

        return colors;
    }
}
