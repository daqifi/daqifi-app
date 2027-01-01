using System.Globalization;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>The levels of the recorded signal in bands of frequencies.</summary>
public sealed partial class RecordedLabViewModel
{
    private (Part Part, BandChoice Choice, SampleParts Samples, RecordedBands? Bands)? _lastBands;

    private void FindBands(Part part)
    {
        if (Bands.Choice is not { } choice)
        {
            Range = RangeHint = Warning = string.Empty;
            Bands.ShowNothing(Bands.WhyNoChoice);
            return;
        }

        // Another way to show the levels computes nothing.
        if (_lastBands is { } known && known.Part == part && known.Choice == choice)
        {
            ShowBands(known.Samples, known.Bands);
            return;
        }

        Bands.IsStale = true;
        var read = _last is { } last && last.Part == part ? last.Samples : null;
        Run(isFast: read is not null, token =>
        {
            if ((read ?? RecordedPart.Read(part.Recording, part.Signal, part.From, part.To, MostSamples, token)) is not { } samples) { return ShowGone; }
            var bands = samples.Bands(choice, ColumnsOverTime, out var isGone, token);
            if (isGone) { return ShowGone; }
            return () =>
            {
                _last = (part, samples);
                _lastBands = (part, choice, samples.Parts, bands);
                ShowBands(samples.Parts, bands);
            };
        });
    }

    private void ShowBands(SampleParts samples, RecordedBands? bands)
    {
        if (bands is null)
        {
            ShowNothing(WhyNoFrame(samples, "A band needs"));
            return;
        }

        Bands.Show(bands, _origin);
        Range = RangeOf(samples.Count, samples.FirstTicks, samples.LastTicks);
        RangeHint = $"{bands.Used.ToString("N0", CultureInfo.CurrentCulture)} samples are in the levels";
        Warning = !Bands.HasRows ? string.Empty
            : string.Join(' ', ((string[])[BandsViewModel.LeftOut(bands), LeftOut(samples, bands.Used, bands.AtOtherRates, "their levels")]).Where(w => w.Length > 0));
    }
}
