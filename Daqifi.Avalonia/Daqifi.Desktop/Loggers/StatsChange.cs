namespace Daqifi.Desktop.Logger;

/// <summary>
/// What changed in one channel from the compared recording to the open one, in the range that shows: the statistics of
/// the open one minus those of the other, each with its sign, both over the time that the two have in common. "≈" stands before a change of which one side is an estimate.
/// </summary>
// Downstream-only: no upstream counterpart.
public sealed record StatsChange(VisibleRangeStats Open, VisibleRangeStats Compared)
{
    public string MinText => Format(Open.Min - Compared.Min);

    public string MaxText => Format(Open.Max - Compared.Max);

    public string MeanText => Format(Open.Mean - Compared.Mean);

    public string PeakToPeakText => Format(Open.PeakToPeak - Compared.PeakToPeak);

    /// <summary>The numbers of the compared recording, for the tooltip.</summary>
    public string ToolTipText =>
        "The open session minus the compared one, over the time that both have.\n" +
        $"Compared session: min {Compared.MinText}, max {Compared.MaxText}, mean {Compared.MeanText}, peak-to-peak {Compared.PeakToPeakText}\n" +
        $"Open session: min {Open.MinText}, max {Open.MaxText}, mean {Open.MeanText}, peak-to-peak {Open.PeakToPeakText}";

    private string Format(double value)
    {
        if (Open.IsPending) { return string.Empty; }
        if (!Open.HasValues || !Compared.HasValues || !double.IsFinite(value)) { return VisibleRangeStats.NO_VALUE; }

        // One format for the row, as in the row above. The largest change sets it, not the largest value: a change of
        // 0.3 mV on 5 V must not read 0.000 V.
        var largest = new[] { Open.Min - Compared.Min, Open.Max - Compared.Max, Open.Mean - Compared.Mean, Open.PeakToPeak - Compared.PeakToPeak }
            .Where(double.IsFinite).Max(Math.Abs);
        var text = VisibleRangeStats.Text(value, largest, Open.Unit);
        var sign = value > 0 && text.Any(c => c is >= '1' and <= '9') ? "+" : string.Empty;
        return (Open.IsExact && Compared.IsExact ? string.Empty : "≈") + sign + text;
    }
}
