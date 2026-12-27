using System.Globalization;

namespace Daqifi.SignalLab;

/// <summary>The times that the recorded signal was past a limit.</summary>
public sealed partial class RecordedLabViewModel
{
    private (Part Part, RecordedLimits Limits)? _foundLimits;

    private void FindLimits(Part part)
    {
        if (Limits.Settings is not { } settings)
        {
            _foundLimits = null;
            Range = Warning = string.Empty;
            Limits.ShowNothing("Give a level to find each time that the signal was past it.");
            return;
        }

        var known = _foundLimits is { } found && found.Part == part && found.Limits.Settings == settings ? found.Limits : null;
        Run(isFast: known is not null, token =>
        {
            if ((known ?? RecordedLimits.Find(part.Recording, part.Signal, part.From, part.To, settings, token)) is not { } limits) { return ShowGone; }
            return () =>
            {
                _foundLimits = (part, limits);
                Range = limits.Samples.Count == 0 ? string.Empty : RangeOf(limits.Samples.Count, limits.Samples.FirstTicks, limits.Samples.LastTicks);
                Warning = limits.Search.Count > limits.Search.Events.Count
                    ? $"The table has only the first {limits.Search.Events.Count.ToString("N0", CultureInfo.CurrentCulture)} times. The sums are of all."
                    : string.Empty;
                Limits.Show(limits, _origin);
                MarkLimit();
            };
        });
    }

    /// <summary>Shows on the plot which row the user selected.</summary>
    private void MarkLimit()
    {
        if (!IsLimits) { return; }
        if (!IsOpen || Limits.Selected is not { Event: var limitEvent })
        {
            Unmark();
            return;
        }

        MarkerAt = PlaceOf(limitEvent.FromTicks);
        MarkerTo = PlaceOf(limitEvent.ToTicks);
    }

    private void Unmark() => MarkerAt = MarkerTo = double.NaN;

    /// <summary>The place of a time on the time axis of the plot.</summary>
    private double PlaceOf(long ticks) => (ticks - _origin) / (double)TimeSpan.TicksPerMillisecond;

    /// <summary>
    /// The alarm that the user has on this channel in the live graph. The recording has the name that the channel had then, and the alarm
    /// has the name that does not change and the one that shows.
    /// </summary>
    private static AlarmDefinition? KeptAlarmOf(SignalKey signal) => SignalLabSettingsStore.CreateDefault().Load().Alarms
        .FirstOrDefault(a => a.Signal == signal || (a.Signal.DeviceSerial == signal.DeviceSerial && a.Name == signal.Name));
}
