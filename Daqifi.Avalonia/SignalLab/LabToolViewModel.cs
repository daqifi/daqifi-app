using CommunityToolkit.Mvvm.ComponentModel;

namespace Daqifi.SignalLab;

/// <summary>One tool of the lab that looks at one signal: its task on the worker thread, and what the view shows of it.</summary>
/// <param name="engine">The live samples, or null for a recording: then <see cref="RecordedLabViewModel"/> gives the results.</param>
public abstract partial class LabToolViewModel(SignalLabEngine? engine, Func<long> nowMs) : ObservableObject
{
    /// <summary>The time between two changes of the numbers, so the user can read them.</summary>
    internal const long ReadoutIntervalMs = 200;

    private LabTask? _task;
    private SignalKey _key;
    private long _nextReadoutAt;
    private SignalKey? _lastIdentity;

    /// <summary>The signal that the tool looks at, or null while the tool does not show.</summary>
    [ObservableProperty]
    private LabSignal? _signal;

    /// <summary>The unit of the samples that the tool has. A new scale expression starts the tool again.</summary>
    [ObservableProperty]
    private string _unit = string.Empty;

    /// <summary>What the tool says in place of a result.</summary>
    [ObservableProperty]
    private string _message = string.Empty;

    /// <summary>The user changed a setting that is kept.</summary>
    public event Action? Changed;

    /// <summary>Whether there is a result to show.</summary>
    public abstract bool HasResult { get; }

    /// <summary>Whether it shows a recording, so nothing comes after this.</summary>
    public bool IsRecorded => engine is null;

    /// <summary>What the message says that the stream will show.</summary>
    protected abstract string WhatItShows { get; }

    /// <summary>The user holds the picture, so it stays when the signal goes away for a time.</summary>
    protected virtual bool IsPictureToKeep => false;

    /// <summary>
    /// The tool does not show any more, and computes nothing. Its last result stays: the user can come back to it.
    /// </summary>
    public void Hide()
    {
        OnSignalGone();
        Signal = null;
        if (engine is not null && _task is not null) { engine.Remove(_task); }
        _task = null;
    }

    /// <summary>Starts to look at <paramref name="signal"/>. Null when there is no signal.</summary>
    /// <param name="isChosen">False when the lab took this signal because the one of the user went away or came back.</param>
    public void Show(LabSignal? signal, bool isChosen = true)
    {
        var isInPlaceOfAnother = !isChosen && signal is not null && _lastIdentity is { } gone && gone != signal.Identity;
        if (isInPlaceOfAnother) { OnSignalGone(); }
        // The picture that the user keeps is still of the signal that went away, which can come back.
        if (signal is not null && !(isInPlaceOfAnother && IsPictureToKeep))
        {
            // Not its source: a channel that comes back, or a math channel with another formula, is the same signal.
            if (_lastIdentity is { } last && last != signal.Identity)
            {
                OnOtherSignal();
                if (!IsRecorded) { Clear(); }
            }

            _lastIdentity = signal.Identity;
        }
        else if (signal is null)
        {
            OnSignalGone();
        }

        if (IsRecorded && signal != Signal)
        {
            Message = string.Empty;
            Clear();
        }

        Signal = signal;
        Restart();
    }

    /// <summary>Takes the newest result of the worker thread. On the UI thread, while the tool shows.</summary>
    public void Refresh()
    {
        if (_task is null || Signal is null) { return; }
        if (_task.HasFailed)
        {
            Clear();
            Message = "This tool stopped because of an error. Select it again to start it.";
            return;
        }

        if (_key != Signal.Key)
        {
            Restart();
            return;
        }

        var now = nowMs();
        var numbersAreDue = now >= _nextReadoutAt;
        if (Take(_task, numbersAreDue) && numbersAreDue) { _nextReadoutAt = now + ReadoutIntervalMs; }
    }

    /// <summary>The stream starts, before its first sample. The result of the last stream goes.</summary>
    public virtual void StartRun() => Restart(isNewRun: true);

    /// <summary>The tool has no signal now, or does not show.</summary>
    protected virtual void OnSignalGone()
    {
    }

    /// <summary>The user chose another signal. A setting that belongs to one signal goes here.</summary>
    protected virtual void OnOtherSignal()
    {
    }

    protected abstract LabTask CreateTask(SignalKey key);

    /// <summary>Shows the newest result of <paramref name="task"/>. Returns whether the numbers changed.</summary>
    protected abstract bool Take(LabTask task, bool withNumbers);

    /// <summary>Forgets the result, for another signal.</summary>
    protected abstract void Clear();

    /// <summary>A setting changed: computes again with it, and keeps it.</summary>
    protected void RestartAndSave()
    {
        Restart();
        Save();
    }

    protected void Save() => Changed?.Invoke();

    /// <summary>Starts the task again with the settings of now.</summary>
    protected void Restart(bool isNewRun = false)
    {
        if (engine is null)
        {
            Unit = Signal?.Unit ?? string.Empty;
            return;
        }

        if (isNewRun && Signal is { } signal && _lastIdentity is { } last && last != signal.Identity)
        {
            // The user goes on, from a picture of a signal that went away, with the one that is there.
            _lastIdentity = signal.Identity;
            OnOtherSignal();
        }

        var old = _task;
        var sameSignal = Signal is not null && _key == Signal.Key;
        _task = null;
        if (Signal is not null)
        {
            _key = Signal.Key;
            _task = CreateTask(_key);
            engine.Add(_task);
            Unit = Signal.Unit;
        }

        // After the add: the engine forgets its samples when it has no task.
        if (old is not null) { engine.Remove(old); }
        _nextReadoutAt = 0;
        Message = Signal is null ? "Turn on an analog channel to see it here." : $"Start the stream to see {WhatItShows}.";
        // Another setting for the same signal: the old picture stays until the new one is there.
        if ((!sameSignal || isNewRun) && !IsPictureToKeep) { Clear(); }
    }
}
