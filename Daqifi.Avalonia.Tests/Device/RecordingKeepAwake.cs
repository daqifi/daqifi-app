using Daqifi.Desktop.Device;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>Counts the calls. Thread-safe, because Core reports a drop on its own thread.</summary>
internal sealed class RecordingKeepAwake : IKeepAwake
{
    private int _acquired;
    private int _released;

    public int Acquired => Volatile.Read(ref _acquired);

    public int Released => Volatile.Read(ref _released);

    /// <summary>Requests not yet released.</summary>
    public int Held => Acquired - Released;

    public void Acquire() => Interlocked.Increment(ref _acquired);

    public void Release() => Interlocked.Increment(ref _released);
}
