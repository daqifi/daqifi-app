using System.Globalization;

namespace Daqifi.SignalLab;

/// <summary>How a level shows: in the unit of the signal, or in decibels.</summary>
/// <param name="Reference">The RMS value that is 0 dB. Null is 1 in the unit of the signal.</param>
public sealed record LevelScale(bool IsDecibels, double? Reference, string Unit)
{
    /// <summary>A level of 0 has no decibels. This is less than any signal has.</summary>
    private const double Silence = -400;

    public double Of(double rms) => !IsDecibels ? rms : rms > 0 ? Math.Max(Silence, 20 * Math.Log10(rms / (Reference ?? 1))) : Silence;

    /// <summary>"dBV", or only "dB" when the user gave the value of 0 dB.</summary>
    public string DecibelUnit => Reference is null ? $"dB{Unit}" : "dB";

    public string Text(double rms) =>
        !IsDecibels ? LabFormat.Value(rms, Unit) : rms > 0 ? $"{Of(rms).ToString("F1", CultureInfo.CurrentCulture)} {DecibelUnit}" : "—";
}
