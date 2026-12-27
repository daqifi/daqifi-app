using System.Reflection;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A USB device whose WiFi query answers from a script instead of a transport. The last
/// state in the script stays the answer.
/// </summary>
internal sealed class ScriptedWifiDevice : SerialStreamingDevice
{
    private WifiLinkState _last;
    private int _reads;

    public ScriptedWifiDevice(WifiLinkState first) : base("COM-TEST-775")
    {
        _last = first;
    }

    public Queue<WifiLinkState> Script { get; } = new();

    /// <summary>Addresses that the reads report, one per read, in step with <see cref="Script"/>.</summary>
    private readonly Queue<string> _addresses = new();

    public void Enqueue(WifiLinkState state, string address)
    {
        lock (Script)
        {
            Script.Enqueue(state);
            _addresses.Enqueue(address);
        }
    }

    public Exception? Refusal { get; set; }

    /// <summary>APPLY NETWORK SETTINGS needs a connected device; the query does not.</summary>
    public bool Connected { get; init; }

    public override bool IsConnected => Connected || base.IsConnected;

    /// <summary>Starts an SD card file operation, as a listing or a download does. Dispose ends it.</summary>
    public IDisposable StartSdOperation() => (IDisposable)typeof(AbstractStreamingDevice)
        .GetMethod("TrackSdOperation", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(this, null)!;

    public int Reads => Volatile.Read(ref _reads);

    protected override Task<WifiLinkState?> ReadWifiLinkStateAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reads);
        if (Refusal is not null) throw Refusal;
        lock (Script)
        {
            if (Script.Count > 0) _last = Script.Dequeue();
            if (_addresses.Count > 0) IpAddress = _addresses.Dequeue();
        }

        return Task.FromResult<WifiLinkState?>(_last);
    }
}
