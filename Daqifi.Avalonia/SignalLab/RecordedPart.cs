using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>
/// All the samples of one signal in a part of a recording, however many there are. It keeps them in the memory when they are
/// not too many, so that another setting of the spectrum needs no second read.
/// </summary>
public sealed class RecordedPart
{
    private readonly IRecording _recording;
    private readonly SignalKey _signal;
    private readonly (long From, long To) _range;

    private RecordedPart(IRecording recording, SignalKey signal, (long From, long To) range, SampleParts parts, RecordedSamples? samples)
    {
        _recording = recording;
        _signal = signal;
        _range = range;
        Parts = parts;
        Samples = samples;
    }

    /// <summary>Where the samples have no gap.</summary>
    public SampleParts Parts { get; }

    /// <summary>The samples, or null when they are too many for the memory.</summary>
    public RecordedSamples? Samples { get; }

    /// <summary>Reads the part. Null when the recording is not there any more.</summary>
    /// <param name="most">The most samples to keep.</param>
    public static RecordedPart? Read(IRecording recording, SignalKey signal, long fromTicks, long toTicks, int most, CancellationToken cancellationToken)
    {
        var parts = new SampleParts(RecordedSpectrum.ShortestFrame);
        List<RecordedSamples>? kept = [];
        var isThere = recording.ReadAll(signal, fromTicks, toTicks, block =>
        {
            parts.Feed(block.Ticks);
            kept?.Add(block);
            if (parts.Count > most) { kept = null; }
        }, cancellationToken);
        if (!isThere) { return null; }
        parts.End();
        return new RecordedPart(recording, signal, (fromTicks, toTicks), parts, kept is null ? null : Join(kept, (int)parts.Count));
    }

    /// <summary>The spectrum of all the samples. Null when no frame fits between the gaps.</summary>
    /// <param name="isGone">The recording is not there any more.</param>
    public RecordedSpectrum? Spectrum(SpectrumSettings settings, int columns, FrequencyRange range, out bool isGone, CancellationToken cancellationToken)
    {
        var source = new Reader(this, cancellationToken);
        var spectrum = RecordedSpectrum.Of(Parts, source.Read, settings, cancellationToken, columns, range);
        isGone = source.IsGone;
        return spectrum;
    }

    /// <summary>The levels of all the samples in bands. Null when no frame fits between the gaps.</summary>
    /// <param name="isGone">The recording is not there any more.</param>
    public RecordedBands? Bands(BandChoice choice, int columns, out bool isGone, CancellationToken cancellationToken)
    {
        var source = new Reader(this, cancellationToken);
        var bands = RecordedBands.Of(Parts, source.Read, choice, columns, cancellationToken);
        isGone = source.IsGone;
        return bands;
    }

    /// <summary>The peaks of all the samples and how they change. Null when no frame fits between the gaps.</summary>
    /// <param name="isGone">The recording is not there any more.</param>
    public PeakTracks? Peaks(SpectrumSettings settings, out bool isGone, CancellationToken cancellationToken)
    {
        var source = new Reader(this, cancellationToken);
        var peaks = PeakTracks.Of(Parts, source.Read, settings, PeakTracks.UsualMoments, cancellationToken);
        isGone = source.IsGone;
        return peaks;
    }

    /// <summary>Gives the samples from the memory, or reads them again.</summary>
    private sealed class Reader(RecordedPart part, CancellationToken cancellationToken)
    {
        public bool IsGone { get; private set; }

        public void Read(SampleTaker take)
        {
            if (part.Samples is { } samples) { take(samples.Values, samples.Ticks); }
            else { IsGone = !part._recording.ReadAll(part._signal, part._range.From, part._range.To, block => take(block.Values, block.Ticks), cancellationToken); }
        }
    }

    private static RecordedSamples Join(List<RecordedSamples> blocks, int count)
    {
        if (blocks.Count == 1) { return blocks[0] with { IsCut = false }; }
        var (values, ticks, at) = (new double[count], new long[count], 0);
        foreach (var block in blocks)
        {
            block.Values.CopyTo(values, at);
            block.Ticks.CopyTo(ticks, at);
            at += block.Values.Length;
        }

        return new RecordedSamples(values, ticks, IsCut: false);
    }
}
