namespace Daqifi.SignalLab.Analysis;

/// <summary>
/// How a spectrum changes with time: a row for each part of the frequencies, and a column for each part of the time. The
/// newest columns push out the oldest ones. One thread writes, and any thread can read.
/// </summary>
/// <remarks>
/// A cell has the highest power of its frequencies and times, so a thin line or a short sound does not go away. A frame is at
/// the time of its middle. The number of rows is the same for each length of a frame.
/// </remarks>
public sealed class Spectrogram
{
    public const int Rows = 256;

    private readonly Lock _gate = new();

    // Column after column, each from its lowest frequency up, in decibels. A ring: the column of time c is at c % Columns.
    private readonly float[] _cells;
    private long _newest = -1;
    private double _rate;
    private long _version;

    // The bins of each row, for the rate and the length of the newest frame.
    private readonly (int First, int End)[] _bins = new (int, int)[Rows];
    private readonly FrequencyRange _range;
    private FrequencyScale _scale;
    private (double Rate, int Bins) _binsAreFor;

    /// <param name="range">The frequencies of the rows. Without one they go from 0 Hz to half of the sample rate in equal steps.</param>
    public Spectrogram(int columns, long ticksPerColumn, FrequencyRange range = default)
    {
        _range = range;
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(ticksPerColumn, 1);
        Columns = columns;
        TicksPerColumn = ticksPerColumn;
        _cells = new float[columns * Rows];
        Array.Fill(_cells, float.NaN);
    }

    public int Columns { get; }

    public long TicksPerColumn { get; }

    public double SecondsPerColumn => TicksPerColumn / (double)TimeSpan.TicksPerSecond;

    /// <summary>It changes with each frame.</summary>
    public long Version { get { lock (_gate) { return _version; } } }

    /// <summary>Adds the frame with its middle at <paramref name="ticks"/>.</summary>
    /// <param name="ticks">The device time of the middle of the frame.</param>
    /// <param name="power">The square of the RMS value in each bin.</param>
    /// <param name="sampleRateHz">The rate of the samples.</param>
    /// <param name="isContinuous">
    /// There is no gap between this frame and the one before it. The columns between them get this frame too: at a low sample
    /// rate a column can have no frame of its own.
    /// </param>
    public void Add(long ticks, ReadOnlySpan<double> power, double sampleRateHz, bool isContinuous)
    {
        var column = ticks / TicksPerColumn;
        lock (_gate)
        {
            // Another rate has other frequencies in the rows. A clock that went back is a new run.
            var isOther = Math.Abs(sampleRateHz - _rate) > _rate * 0.001;
            if (_newest >= 0 && (isOther || column <= _newest - Columns || (!isContinuous && column < _newest))) { Clear(); }
            if (isOther) { _rate = sampleRateHz; }
            FindBins(power.Length - 1);

            if (_newest < 0) { _newest = column; }
            else if (column > _newest)
            {
                var first = Math.Max(_newest + 1, column - Columns + 1);
                for (var c = first; c <= column; c++)
                {
                    CellsOf(c).Fill(float.NaN);
                    if (isContinuous && c < column) { Merge(CellsOf(c), power); }
                }

                _newest = column;
            }

            Merge(CellsOf(column), power);
            _version++;
        }
    }

    /// <summary>Moves the end to <paramref name="ticks"/>. The time from the newest frame to there is empty.</summary>
    public void EndAt(long ticks)
    {
        lock (_gate)
        {
            var column = ticks / TicksPerColumn;
            for (var c = Math.Max(_newest + 1, column - Columns + 1); c <= column; c++) { CellsOf(c).Fill(float.NaN); }
            _newest = Math.Max(_newest, column);
            _version++;
        }
    }

    /// <summary>
    /// Copies the cells, the oldest column first, each column from its lowest frequency up, in decibels. A cell without a frame
    /// is not a number.
    /// </summary>
    /// <returns>The time of the end of the newest column, and the frequencies of the rows.</returns>
    public (long EndTicks, FrequencyScale Scale) Copy(Span<float> cells)
    {
        lock (_gate)
        {
            if (_newest < 0)
            {
                cells.Fill(float.NaN);
                return default;
            }

            var oldest = (int)((_newest + 1) % Columns) * Rows;
            _cells.AsSpan(oldest).CopyTo(cells);
            _cells.AsSpan(0, oldest).CopyTo(cells[(_cells.Length - oldest)..]);
            return ((_newest + 1) * TicksPerColumn, _scale);
        }
    }

    private void Clear()
    {
        Array.Fill(_cells, float.NaN);
        _newest = -1;
    }

    private Span<float> CellsOf(long column) => _cells.AsSpan((int)(column % Columns) * Rows, Rows);

    private void FindBins(int bins)
    {
        if (_binsAreFor == (_rate, bins)) { return; }
        _binsAreFor = (_rate, bins);
        _scale = _range.Of(_rate / 2, _rate / 2 / bins);
        var binsPerHz = bins / (_rate / 2);
        for (var row = 0; row < Rows; row++)
        {
            // The bins with their middle in the row. A short frame has fewer bins than there are rows: then the nearest one.
            var first = FirstBinFrom(row);
            var end = row < Rows - 1 ? FirstBinFrom(row + 1) : Math.Min(bins, (int)Math.Floor(BinAt(Rows) + Rounding)) + 1;
            _bins[row] = first < end ? (first, end) : (Nearest(row), Nearest(row) + 1);
        }

        double BinAt(double row) => _scale.Hz(row / Rows) * binsPerHz;
        int FirstBinFrom(int row) => Math.Max(0, (int)Math.Ceiling(BinAt(row) - Rounding));
        int Nearest(int row) => Math.Clamp((int)Math.Round(BinAt(row + 0.5)), 0, bins);
    }

    private void Merge(Span<float> cells, ReadOnlySpan<double> power)
    {
        for (var row = 0; row < Rows; row++)
        {
            var (first, end) = _bins[row];
            var highest = 0.0;
            for (var k = first; k < end; k++) { highest = Math.Max(highest, power[k]); }
            // A silent frame is not the same as no frame.
            var decibels = (float)Math.Max(10 * Math.Log10(highest), Silence);
            if (!(cells[row] >= decibels)) { cells[row] = decibels; }
        }
    }

    /// <summary>A bin at the edge of two rows must not go to the lower one because of the last digit of a number.</summary>
    private const double Rounding = 1e-9;

    /// <summary>The lowest value of a cell, in decibels.</summary>
    public const double Silence = -400;
}
