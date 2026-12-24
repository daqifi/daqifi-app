using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Daqifi.SignalLab;

/// <summary>The triggers in the part of the recording, and the step from one to the next.</summary>
public sealed partial class RecordedLabViewModel
{
    /// <summary>What the last search read, so that a drag of the level reads the samples one time and not two times.</summary>
    private (Part Part, RecordedStatistics Samples)? _lastStatistics;
    private (Part Part, CaptureSettings Settings, RecordedTriggers Triggers)? _found;
    private int _triggerIndex;

    /// <summary>The time of the trigger that shows, or null.</summary>
    private long? _shownTicks;

    /// <summary>Which trigger shows, and how many there are: <c>3 / 57</c>.</summary>
    [ObservableProperty]
    private string _triggerPosition = string.Empty;

    [RelayCommand(CanExecute = nameof(HasPreviousTrigger))]
    private void PreviousTrigger() => StepTo(_triggerIndex - 1);

    [RelayCommand(CanExecute = nameof(HasNextTrigger))]
    private void NextTrigger() => StepTo(_triggerIndex + 1);

    private bool HasPreviousTrigger => _found is not null && _triggerIndex > 0;

    private bool HasNextTrigger => _found is { } found && _triggerIndex < found.Triggers.Places.Count - 1;

    private void FindTriggers(Part part)
    {
        var settings = Capture.Settings;
        var known = _found is { } found && found.Part == part && found.Settings == settings ? found.Triggers : null;
        var statistics = _lastStatistics is { } last && last.Part == part ? last.Samples : (RecordedStatistics?)null;
        // The user drags the level or zooms in: the picture stays at the place that it showed.
        var shown = _shownTicks;
        var others = OtherSignals();
        Run(isFast: known is not null, token =>
        {
            var triggers = known ?? RecordedTriggers.Find(part.Recording, part.Signal, part.From, part.To, settings, statistics, token);
            if (triggers is null) { return ShowGone; }
            if (triggers.Places.Count == 0)
            {
                return () =>
                {
                    ForgetTriggers();
                    _lastStatistics = (part, triggers.Samples);
                    ShowTriggerRange(triggers);
                    Capture.ShowRecorded(null, triggers.Samples.Count == 0
                        ? "This part of the recording has no samples."
                        : "Nothing triggers in this part of the recording. Change the level, or zoom out.");
                };
            }

            var index = shown is { } ticks ? NearestTo(triggers, ticks) : 0;
            if (triggers.Take(triggers.Places[index], others, token) is not { } capture) { return ShowGone; }
            return () =>
            {
                _lastStatistics = (part, triggers.Samples);
                _found = (part, settings, triggers);
                _triggerIndex = index;
                ShowTriggerRange(triggers);
                ShowTrigger(capture);
            };
        });
    }

    private void StepTo(int index)
    {
        if (_found is not { } found || index < 0 || index >= found.Triggers.Places.Count) { return; }
        // The position changes at once, so a quick user can step on while the samples come.
        _triggerIndex = index;
        TellTriggers();
        var others = OtherSignals();
        Run(isFast: true, token => found.Triggers.Take(found.Triggers.Places[index], others, token) is { } capture ? () => ShowTrigger(capture) : ShowGone);
    }

    private List<SignalKey> OtherSignals() => [.. Signals.Select(s => s.Identity)];

    private static int NearestTo(RecordedTriggers triggers, long ticks)
    {
        var (low, high) = (0, triggers.Places.Count - 1);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (triggers.Places[middle].Ticks < ticks) { low = middle + 1; }
            else { high = middle; }
        }

        return low > 0 && ticks - triggers.Places[low - 1].Ticks < triggers.Places[low].Ticks - ticks ? low - 1 : low;
    }

    private void ShowTriggerRange(RecordedTriggers triggers)
    {
        Range = triggers.Samples.Count == 0 ? string.Empty : RangeOf(triggers.Samples.Count, triggers.Samples.FirstTicks, triggers.Samples.LastTicks);
        Warning = triggers.IsCut
            ? $"These are only the first {triggers.Places.Count.ToString("N0", CultureInfo.CurrentCulture)} triggers. Zoom in on the rest to see them."
            : string.Empty;
    }

    private void ShowTrigger(Capture capture)
    {
        Capture.ShowRecorded(capture);
        _shownTicks = capture.TriggerTicks;
        MarkerAt = (capture.TriggerTicks - _origin) / (double)TimeSpan.TicksPerMillisecond;
        TellTriggers();
    }

    private void ForgetTriggers()
    {
        _found = null;
        _triggerIndex = 0;
        _shownTicks = null;
        MarkerAt = double.NaN;
        TellTriggers();
    }

    private void TellTriggers()
    {
        TriggerPosition = _found is { } found
            ? $"{(_triggerIndex + 1).ToString("N0", CultureInfo.CurrentCulture)} / {found.Triggers.Places.Count.ToString("N0", CultureInfo.CurrentCulture)}"
            : string.Empty;
        PreviousTriggerCommand.NotifyCanExecuteChanged();
        NextTriggerCommand.NotifyCanExecuteChanged();
    }
}
