using System.Collections.Concurrent;
using System.Diagnostics;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;

namespace Daqifi.SignalLab;

/// <summary>Names one signal: a channel of a device, or a math channel. The live graph has the same key.</summary>
public readonly record struct SignalKey(string DeviceSerial, string Name)
{
    /// <summary>The key that the samples of <paramref name="channel"/> have.</summary>
    public static SignalKey Of(IChannel channel) => new(channel.DeviceSerialNo, channel.RecordedName);
}

/// <summary>
/// Takes a copy of the live samples and does the work of the signal lab on one thread of its own. See
/// docs/signal-lab.md.
/// </summary>
/// <remarks>
/// The device thread calls <see cref="Log(DataSample)"/>. With no task it returns at once, so a lab that
/// is closed costs nothing. With a task it copies two numbers. All that it does not do is important: it
/// makes no object, calls no other code, and waits for no other thread but the copy of one block.
/// </remarks>
public sealed class SignalLabEngine : ILogger, IDisposable
{
    /// <summary>The samples a ring has room for until a task asks for more: 16 s at 1 kHz.</summary>
    internal const int MinimumCapacity = 1 << 14;

    /// <summary>The time between two looks at the rings. The worker adds this to the age of what the user sees.</summary>
    internal const int CycleMs = 15;

    /// <summary>After this many looks with no new sample the worker sleeps until one comes, so a stopped stream uses no battery.</summary>
    private const int CyclesBeforeSleep = 40;

    private readonly ConcurrentDictionary<SignalKey, SampleRing> _rings = new();
    private readonly object _tasksGate = new();
    private readonly AutoResetEvent _wake = new(false);
    private volatile LabTask[] _tasks = [];
    private volatile bool _hasNewSamples;
    private volatile bool _isAsleep;

    /// <summary>True while the worker waits for a sample with no time limit.</summary>
    internal bool IsAsleep => _isAsleep;
    private Thread? _worker;
    private long _busy;
    private bool _disposed;

    /// <summary>Gets each sample of a math channel, on the worker thread. The app gives them to the live graph.</summary>
    public Action<DataSample>? MathSampleReady { get; set; }

    /// <summary>How long the worker thread has worked, without its waits.</summary>
    public TimeSpan BusyTime => TimeSpan.FromSeconds((double)Interlocked.Read(ref _busy) / Stopwatch.Frequency);

    /// <summary>Whether samples are taken: a task needs them.</summary>
    public bool IsCollecting => _tasks.Length > 0;

    /// <inheritdoc />
    public void Log(DataSample dataSample)
    {
        if (_tasks.Length == 0 || dataSample is null) { return; }
        RingOf(new SignalKey(dataSample.DeviceSerialNo, dataSample.ChannelName))
            .Append(dataSample.TimestampTicks, dataSample.Value);
        if (_hasNewSamples) { return; }
        _hasNewSamples = true;
        // The other half is in Sleep(). With the barriers, one of the two threads sees what the other wrote.
        Interlocked.MemoryBarrier();
        if (_isAsleep) { _wake.Set(); }
    }

    /// <summary>The lab reads channels only.</summary>
    public void Log(DeviceMessage dataSample)
    {
    }

    /// <summary>The samples of <paramref name="key"/>. A signal that has sent nothing yet has an empty ring.</summary>
    public SampleRing RingOf(SignalKey key) =>
        _rings.TryGetValue(key, out var ring) ? ring : _rings.GetOrAdd(key, static _ => new SampleRing(MinimumCapacity));

    /// <summary>
    /// The stream starts again, before its first sample. Nothing of the lab may join two runs: the time between
    /// them can look like one interval when the rate is low. So all the samples from before this are forgotten.
    /// </summary>
    public void StartRun()
    {
        EndRun();
        foreach (var ring in _rings.Values) { ring.StartRun(); }
        foreach (var task in _tasks) { task.StartRun(); }
    }

    /// <summary>
    /// The stream stopped, or starts again. The samples that the worker thread has not seen yet are looked at
    /// now, so that nothing of this run comes out in the next one. When this returns, each task is done with it.
    /// </summary>
    public void EndRun()
    {
        // The math channels first: their last values can be past the limit of an alarm.
        foreach (var task in _tasks.OrderBy(t => t is MathTask ? 0 : 1)) { Try(task, t => t.EndRun(this)); }
    }

    /// <summary>
    /// One device sends no more samples, and the stream goes on with others. Its alarms are over until the next run, also
    /// for a sample that the device thread still has in its hands.
    /// </summary>
    public void EndRunOf(string deviceSerial)
    {
        var tasks = _tasks;
        // The math channels first, as above.
        foreach (var task in tasks.OfType<MathTask>().Where(t => t.Output.DeviceSerial == deviceSerial)) { Try(task, t => t.EndRun(this)); }
        foreach (var task in tasks.OfType<AlarmTask>().Where(t => t.Signal.DeviceSerial == deviceSerial)) { Try(task, _ => task.EndUntilNextRun()); }
    }

    /// <summary>The samples of <paramref name="key"/> from before now are of no use any more.</summary>
    public void Forget(SignalKey key)
    {
        if (_rings.TryGetValue(key, out var ring)) { ring.StartRun(); }
    }

    /// <summary>For a task that has work to do now, without a new sample.</summary>
    internal void Wake() => _wake.Set();

    /// <summary>Starts a task. The first one starts the worker thread.</summary>
    public void Add(LabTask task)
    {
        lock (_tasksGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            task.Start(this);
            _tasks = [.. _tasks, task];
            _wake.Set();
            if (_worker is not null) { return; }
            // Not a lower priority: the device thread waits for the lock of a ring, and this thread must get out of it at once.
            _worker = new Thread(Work) { IsBackground = true, Name = "Signal lab" };
            _worker.Start();
        }
    }

    /// <summary>Ends a task. After this it publishes nothing. The worker thread ends with the last one.</summary>
    public void Remove(LabTask task)
    {
        lock (_tasksGate)
        {
            _tasks = [.. _tasks.Where(t => !ReferenceEquals(t, task))];
            if (_tasks.Length == 0) { _rings.Clear(); }
        }

        task.Stop();
        _wake.Set();
    }

    public void Dispose()
    {
        lock (_tasksGate)
        {
            _disposed = true;
            foreach (var task in _tasks) { task.Stop(); }
            _tasks = [];
        }

        _wake.Set();
    }

    /// <summary>Waits for the next look: a short time, or until a sample comes when none came for a while.</summary>
    private void Sleep(int idleCycles)
    {
        if (idleCycles < CyclesBeforeSleep)
        {
            _wake.WaitOne(CycleMs);
            return;
        }

        _isAsleep = true;
        Interlocked.MemoryBarrier();
        if (!_hasNewSamples) { _wake.WaitOne(); }
        _isAsleep = false;
    }

    private static void Try(LabTask task, Action<LabTask> work)
    {
        try
        {
            work(task);
        }
        catch (Exception ex)
        {
            // One bad task must not stop the others, and must not write this at each cycle.
            task.HasFailed = true;
            task.Stop();
            AppLogger.Instance.Error(ex, $"The signal lab stopped a task: {task.GetType().Name}");
        }
    }

    private void Work()
    {
        var idleCycles = 0;
        while (true)
        {
            var start = Stopwatch.GetTimestamp();
            idleCycles = _hasNewSamples || Array.Exists(_tasks, t => start < t.NextAt) ? 0 : idleCycles + 1;
            _hasNewSamples = false;
            foreach (var task in _tasks)
            {
                Try(task, t => t.RunOnce(this));
            }

            Interlocked.Add(ref _busy, Stopwatch.GetTimestamp() - start);
            lock (_tasksGate)
            {
                if (_tasks.Length == 0)
                {
                    _worker = null;
                    return;
                }
            }

            Sleep(idleCycles);
        }
    }
}

/// <summary>Something that the worker thread of the lab does again and again.</summary>
public abstract class LabTask
{
    private volatile bool _stopped;
    private volatile bool _hasFailed;

    protected bool IsStopped => _stopped;

    /// <summary>An error stopped it. What shows its results must say so.</summary>
    internal bool HasFailed { get => _hasFailed; set => _hasFailed = value; }

    /// <summary>
    /// The time stamp before which the task does no work. The worker does not sleep before that: samples can
    /// wait for the task, and there is possibly none after them to wake it.
    /// </summary>
    internal long NextAt { get; private protected set; }

    internal void RunOnce(SignalLabEngine engine)
    {
        if (!_stopped) { Run(engine); }
    }

    /// <summary>Called one time, before the first <see cref="Run"/>.</summary>
    internal virtual void Start(SignalLabEngine engine)
    {
    }

    internal virtual void Stop() => _stopped = true;

    /// <summary>Finishes what is left of a run. Not on the worker thread, which can be in <see cref="Run"/> now.</summary>
    internal virtual void EndRun(SignalLabEngine engine)
    {
    }

    /// <summary>A new run starts, before its first sample. Not on the worker thread.</summary>
    internal virtual void StartRun()
    {
    }

    /// <summary>Looks at the new samples. On the worker thread, each <see cref="SignalLabEngine.CycleMs"/>.</summary>
    protected abstract void Run(SignalLabEngine engine);
}
