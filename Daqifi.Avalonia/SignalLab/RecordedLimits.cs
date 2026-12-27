using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>A limit of one signal, with the rule of an alarm.</summary>
public sealed record LimitSettings(AlarmKind Kind, double Level, double Hysteresis);

/// <summary>All the times that a signal was past a limit, in a part of a recording.</summary>
public sealed record RecordedLimits(LimitSettings Settings, LimitSearch Search, RecordedStatistics Samples)
{
    /// <summary>
    /// Looks at each sample from <paramref name="fromTicks"/> to <paramref name="toTicks"/>. Null when the
    /// recording is not there any more.
    /// </summary>
    public static RecordedLimits? Find(
        IRecording recording, SignalKey signal, long fromTicks, long toTicks, LimitSettings settings, CancellationToken cancellationToken)
    {
        var search = new LimitSearch(settings.Kind, settings.Level, settings.Hysteresis);
        if (RecordedStatistics.Read(recording, signal, fromTicks, toTicks, cancellationToken, block => search.Feed(block.Values, block.Ticks)) is not { } samples)
        {
            return null;
        }

        search.End();
        return new RecordedLimits(settings, search, samples);
    }
}
