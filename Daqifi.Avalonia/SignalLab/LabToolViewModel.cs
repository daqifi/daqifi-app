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
    private object? _lastSource;

    /// <summary>The signal that the tool looks at, or null while the tool does not show.</summary>
    [ObservableProperty]
    private LabSignal? _signal;

    /// <summary>The unit of the signal now: it goes when the user turns a scale expression on.</summary>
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

    /// <summary>Starts to look at <paramref name="signal"/>, or stops for null. A tool that does not show computes nothing.</summary>
    public void Show(LabSignal? signal)
    {
        if (signal is not null)
        {
            if (_lastSource is not null && !_lastSource.Equals(signal.Source)) { OnOtherSignal(); }
            _lastSource = signal.Source;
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
        if (_key != Signal.Key)
        {
            Restart();
            return;
        }

        Unit = Signal.Unit;
        var now = nowMs();
        var numbersAreDue = now >= _nextReadoutAt;
        if (Take(_task, numbersAreDue) && numbersAreDue) { _nextReadoutAt = now + ReadoutIntervalMs; }
    }

    /// <summary>The stream starts, before its first sample. The result of the last stream goes.</summary>
    public virtual void StartRun() => Restart(isNewRun: true);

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

        var old = _task;
        var sameSignal = old is not null && Signal is not null && _key == Signal.Key;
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
        if (!sameSignal || isNewRun) { Clear(); }
    }
}
