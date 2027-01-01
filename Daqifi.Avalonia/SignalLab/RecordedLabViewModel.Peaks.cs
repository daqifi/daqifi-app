using System.Globalization;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>The peaks of the recorded signal over time, and those of the recording that the plot compares with.</summary>
public sealed partial class RecordedLabViewModel
{
    private ComparedPart? _compared;
    private (Part Part, SpectrumSettings Settings, SampleParts Samples, PeakTracks? Peaks)? _lastPeaks;
    private (Part Part, SpectrumSettings Settings, ComparedPart Compared, long Origin, PeakTracks? Peaks, string Note)? _lastEarlier;

    /// <summary>The recording that the plot compares with, or null.</summary>
    internal ComparedPart? Compared => _compared;

    /// <summary>The plot shows another recording under this one, moved it, or shows none any more.</summary>
    internal void SetCompared(ComparedPart? compared)
    {
        if (compared == _compared) { return; }
        _compared = compared;
        _lastEarlier = null;
        if (IsPeaks) { Compute(); }
    }

    private void FindPeaks(Part part)
    {
        // The peaks are always those of a mean. The highest value of each bin makes peaks of the noise.
        var settings = Spectrum.Settings with { Averaging = SpectrumAveraging.Average, AverageFrames = 1 };
        var (compared, origin) = (_compared, _origin);
        var known = _lastPeaks is { } last && last.Part == part && last.Settings == settings ? _lastPeaks : null;
        var earlier = _lastEarlier is { } other && other.Part == part && other.Settings == settings && other.Compared == compared && other.Origin == origin
            ? _lastEarlier : null;
        if (known is { } shown && (compared is null || earlier is not null))
        {
            ShowPeaks(shown.Samples, shown.Peaks, earlier?.Peaks, compared?.Name, earlier?.Note ?? string.Empty);
            return;
        }

        Peaks.IsStale = true;
        var read = _last is { } kept && kept.Part == part ? kept.Samples : null;
        Run(isFast: read is not null && compared is null, token =>
        {
            var (samples, peaks) = (known?.Samples, known?.Peaks);
            if (known is null)
            {
                read ??= RecordedPart.Read(part.Recording, part.Signal, part.From, part.To, MostSamples, token);
                if (read is null) { return ShowGone; }
                (samples, peaks) = (read.Parts, read.Peaks(settings, out var isGone, token));
                if (isGone) { return ShowGone; }
            }

            var (before, note) = compared is null ? (null, string.Empty) : Earlier(compared, part, origin, settings, peaks, token);
            return () =>
            {
                if (read is not null) { _last = (part, read); }
                _lastPeaks = (part, settings, samples!, peaks);
                _lastEarlier = compared is null ? null : (part, settings, compared, origin, before, note);
                ShowPeaks(samples!, peaks, before, compared?.Name, note);
            };
        });
    }

    /// <summary>The peaks of the same part of the other recording, on the clock of this one, and what the user must know of them.</summary>
    private static (PeakTracks? Peaks, string Note) Earlier(
        ComparedPart compared, Part part, long origin, SpectrumSettings settings, PeakTracks? now, CancellationToken token)
    {
        if (!compared.Signals.TryGetValue(part.Signal, out var signal)) { return (null, $"{compared.Name} does not have this channel in the same unit."); }
        var move = origin - compared.FirstTicks;
        var read = RecordedPart.Read(compared.Recording, signal, part.From - move, part.To - move, MostSamples, token);
        var isGone = read is null;
        var peaks = read?.Peaks(settings, out isGone, token);
        if (isGone) { return (null, $"{compared.Name} is not in the app any more."); }
        if (peaks is null) { return (null, $"{compared.Name} has too few samples at this time to compare."); }
        // Two rates that differ by a clock only are the same.
        var note = now is null || Math.Abs(now.BinWidthHz / peaks.BinWidthHz - 1) < 0.01 ? string.Empty
            : $"The peaks of {compared.Name} are {Width(peaks)} wide and those here {Width(now)}, so a weak one can be in one recording only.";
        return (peaks.Moved(move), note);

        static string Width(PeakTracks tracks) => $"{tracks.BinWidthHz.ToString("G3", CultureInfo.CurrentCulture)} Hz";
    }

    private void ShowPeaks(SampleParts samples, PeakTracks? peaks, PeakTracks? earlier, string? name, string note)
    {
        if (peaks is null)
        {
            ShowNothing(WhyNoFrame(samples, "A peak needs"));
            return;
        }

        Peaks.Show(new FoundPeaks(peaks, earlier, name, _origin, (samples.FirstTicks, samples.LastTicks)));
        Range = RangeOf(samples.Count, samples.FirstTicks, samples.LastTicks);
        RangeHint = $"Each point is the mean of {LabFormat.Seconds(peaks.MomentSeconds)}";
        Warning = string.Join(' ', ((string[])[note, LeftOut(samples, peaks.Used, peaks.AtOtherRates, "their peaks")]).Where(w => w.Length > 0));
    }
}
