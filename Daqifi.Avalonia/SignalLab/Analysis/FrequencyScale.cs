namespace Daqifi.SignalLab.Analysis;

/// <summary>The frequencies that the user wants to see. An end that is not given is that of the signal.</summary>
public readonly record struct FrequencyRange(double? FromHz = null, double? ToHz = null, bool IsLog = false)
{
    /// <summary>The axis for a signal.</summary>
    /// <param name="maximumHz">Half of the sample rate.</param>
    /// <param name="lowestHz">Where a logarithmic axis starts, which has no 0.</param>
    /// <returns>The whole axis when the signal has nothing in this range.</returns>
    public FrequencyScale Of(double maximumHz, double lowestHz)
    {
        var least = IsLog ? lowestHz : 0;
        var (from, to) = (Math.Max(FromHz ?? least, least), Math.Min(ToHz ?? maximumHz, maximumHz));
        return from < to ? new FrequencyScale(from, to, IsLog) : new FrequencyScale(least, maximumHz, IsLog);
    }

    /// <summary>Whether the user asked for frequencies that a signal with this rate does not have.</summary>
    public bool IsOutside(double maximumHz) => FromHz >= maximumHz;
}

/// <summary>Where a frequency is on an axis, from 0 at its start to 1 at its end.</summary>
public readonly record struct FrequencyScale(double FromHz, double ToHz, bool IsLog)
{
    public double Hz(double part) => IsLog ? FromHz * Math.Pow(ToHz / FromHz, part) : FromHz + part * (ToHz - FromHz);

    public double PartOf(double hz) => IsLog ? Math.Log(hz / FromHz) / Math.Log(ToHz / FromHz) : (hz - FromHz) / (ToHz - FromHz);
}
