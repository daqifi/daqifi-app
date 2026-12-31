using Daqifi.Desktop.Logger;
using Daqifi.SignalLab;

namespace Daqifi.Desktop.ViewModels;

// Downstream-only: no upstream counterpart. A recording that stops after a time, or starts at an alarm.
public partial class DaqifiViewModel
{
    /// <summary>What the clock button beside REC sets.</summary>
    public RecordingPlan RecordingPlan { get; } = new();

    /// <summary>
    /// The clock tick: ends a recording that is as long as the user asked for. It is the same as a click on REC, so a
    /// recording that started during a preview goes back to the preview.
    /// </summary>
    internal void StopRecordingAtItsLength()
    {
        // The clock counts from the first sample. A log on the SD card is the device's, and has no plan.
        if (!IsRecording || !_elapsedCountsStream || !CanToggleRecording || _runClock is not { IsWaiting: false } clock
            || !RecordingPlan.IsOver(clock.Elapsed))
        {
            return;
        }

        _appLogger.Information($"The recording stops after {RecordingPlan.Summary}, as planned.");
        IsRecording = false;
    }

    /// <summary>A click on REC, or its shortcut. After the user switched it off, no alarm switches it on again by itself.</summary>
    private void SwitchRecording()
    {
        if (IsRecording)
        {
            RecordingPlan.StartsOnAlarm = false;
            SignalLab?.Alarms.HoldRecording();
        }

        IsRecording = !IsRecording;
    }

    /// <summary>An alarm during a preview starts the recording, if the user asked for that in the plan or in the alarm.</summary>
    internal void StartRecordingAtAlarm(AlarmViewModel alarm)
    {
        if (!(RecordingPlan.StartsOnAlarm || alarm.CanStartRecording) || !IsPreviewing || !CanToggleRecording) { return; }
        _appLogger.Information($"An alarm starts the recording: {alarm.Limit}.");
        IsRecording = true;
        // Refused, for example by a full disk, and the user was told. A signal with noise raises its alarm many times
        // in a second, and each would tell it again.
        if (IsRecording || IsStartingRun) { return; }
        RecordingPlan.StartsOnAlarm = false;
        alarm.IsRecordingHeld = true;
    }
}
