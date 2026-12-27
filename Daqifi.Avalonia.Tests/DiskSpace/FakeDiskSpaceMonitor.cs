using Daqifi.Desktop.DiskSpace;

namespace Daqifi.Avalonia.Tests.DiskSpace;

/// <summary>A disk with the free space that a test sets. It counts the calls of the monitor.</summary>
internal sealed class FakeDiskSpaceMonitor : IDiskSpaceMonitor
{
    private EventHandler<DiskSpaceEventArgs>? _low;
    private EventHandler<DiskSpaceEventArgs>? _critical;

    public DiskSpaceCheckResult PreLoggingResult { get; set; } = new(1000L * 1024 * 1024, DiskSpaceLevel.Ok);
    public List<bool> StartCalls { get; } = [];
    public int StopCalls { get; private set; }
    public int DisposeCalls { get; private set; }
    public int LowSubscribers => _low?.GetInvocationList().Length ?? 0;
    public int CriticalSubscribers => _critical?.GetInvocationList().Length ?? 0;

    public event EventHandler<DiskSpaceEventArgs> LowSpaceWarning
    {
        add => _low += value;
        remove => _low -= value;
    }

    public event EventHandler<DiskSpaceEventArgs> CriticalSpaceReached
    {
        add => _critical += value;
        remove => _critical -= value;
    }

    public bool IsMonitoring => false;

    public DiskSpaceCheckResult CheckPreLoggingSpace() => PreLoggingResult;

    public void StartMonitoring(bool suppressInitialWarning = false) => StartCalls.Add(suppressInitialWarning);

    public void StopMonitoring() => StopCalls++;

    public void Dispose() => DisposeCalls++;

    public void RaiseLow(long bytes) => _low?.Invoke(this, new DiskSpaceEventArgs(bytes, DiskSpaceLevel.Warning));

    public void RaiseCritical(long bytes) => _critical?.Invoke(this, new DiskSpaceEventArgs(bytes, DiskSpaceLevel.Critical));
}
