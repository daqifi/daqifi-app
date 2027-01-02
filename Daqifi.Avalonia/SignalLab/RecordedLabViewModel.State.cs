namespace Daqifi.SignalLab;

/// <summary>The lab shows a recording again as the user left it.</summary>
public sealed partial class RecordedLabViewModel
{
    /// <summary>The wait before a write, so that a drag of a level makes one and not one for each step.</summary>
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(500);

    private readonly RecordedLabStore _store;
    private CancellationTokenSource? _save;
    private RecordedLabState? _unsaved;

    /// <summary>The recording has no settings of its own yet, and the lab has shown none in this run of the app.</summary>
    private bool _isNew = true;

    /// <summary>Puts back what the lab showed for this recording. A new one starts with the settings of the last one, but not with its levels.</summary>
    private void Restore(IRecording recording)
    {
        var own = recording.Id is { } id ? _store.Of(id) : null;
        var state = own ?? (_isNew ? _store.Newest : null);
        _isNew = false;
        if (state is null) { return; }
        Tool = state.IsTest ? RecordedTool.Test : state.IsBands ? RecordedTool.Bands : state.IsPeaks ? RecordedTool.Peaks : state.Tool;
        // Also for a new recording: the user runs one test on many of them.
        Test.Restore(state.TestId);
        Spectrum.Restore(state);
        Bands.Restore(state);
        Peaks.Restore(state);
        Capture.Restore(state, withLevel: own is not null);
        if (own is null) { return; }
        if (Signals.FirstOrDefault(s => s.Identity == own.Signal) is { } signal && signal != SelectedSignal)
        {
            // This takes the levels away, which are of another channel.
            SelectedSignal = signal;
            Capture.Restore(own, withLevel: true);
        }

        if (SelectedSignal?.Identity == own.Signal) { Limits.Restore(own); }
    }

    /// <summary>Writes what the lab shows now, a moment later.</summary>
    private void Keep(IRecording recording, LabSignal signal)
    {
        if (recording.Id is not { } id) { return; }
        _unsaved = new RecordedLabState
        {
            Recording = id, Tool = IsTest ? RecordedTool.Limits : IsBands || IsPeaks ? RecordedTool.Spectrum : Tool,
            IsTest = IsTest, IsBands = IsBands, IsPeaks = IsPeaks, TestId = Test.Selected?.Id, Signal = signal.Identity,
            Window = Spectrum.Window.Value, Length = Spectrum.Length.Value, IsPeakHold = Spectrum.IsPeakHold, IsDecibels = Spectrum.IsDecibels, IsLogFrequency = Spectrum.IsLogFrequency,
            IsOverTime = Spectrum.IsOverTime, SpectrumFromHz = Spectrum.FromHz, SpectrumToHz = Spectrum.ToHz,
            TriggerKind = Capture.Kind.Value, TriggerLevel = Capture.Level, TriggerHysteresis = Capture.Hysteresis,
            CaptureSamples = Capture.Samples.Value, PercentBefore = Capture.Before.Value,
            LimitKind = Limits.Kind.Value, LimitLevel = Limits.Level, LimitHysteresis = Limits.Hysteresis,
            BandKind = Bands.Kind.Value, OwnBands = Bands.OwnText, IsBandsDecibels = Bands.IsDecibels, BandReference = Bands.Reference,
            IsPeaksDecibels = Peaks.IsDecibels,
        };
        _save?.Cancel();
        _save = new CancellationTokenSource();
        var token = _save.Token;
        var state = _unsaved;
        Saving = Task.Run(async () =>
        {
            try { await Task.Delay(SaveDelay, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            _store.Save(state);
        }, CancellationToken.None);
    }

    /// <summary>Writes now what waits: the lab closes, or shows another recording.</summary>
    private void KeepNow()
    {
        _save?.Cancel();
        if (_unsaved is not { } state) { return; }
        _unsaved = null;
        _store.Save(state);
    }

    /// <summary>Keeps a test, and selects it for a recording: the lab shows its result when the person opens it there.</summary>
    internal void KeepTest(Guid recording, LimitSet test)
    {
        test = Test.Keep(test);
        if (_recording?.Id == recording)
        {
            Tool = RecordedTool.Test;
            Test.Selected = test;
            return;
        }

        _store.Save((_store.Of(recording) ?? new RecordedLabState { Recording = recording }) with
        {
            Tool = RecordedTool.Limits, IsTest = true, TestId = test.Id, Signal = new SignalKey(test.Limits[0].DeviceSerial, test.Limits[0].Channel),
        });
    }

    /// <summary>The write that waits, for tests.</summary>
    internal Task Saving { get; private set; } = Task.CompletedTask;
}
