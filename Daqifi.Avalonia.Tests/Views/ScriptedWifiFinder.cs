using System.Net;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// A WiFi finder that binds no socket. Each pass reports the device the script names for that
/// pass (or none), then listens until its window closes — the shape of Core's real pass.
/// </summary>
internal sealed class ScriptedWifiFinder(Func<int, IDeviceInfo?> replyForPass) : WifiDeviceFinder
{
    /// <summary>The board that a script answers with.</summary>
    public static readonly IDeviceInfo Board = new DeviceInfo
    {
        Name = "DAQiFi-95AC",
        SerialNumber = "9090539562006014104",
        FirmwareVersion = "3.8.0",
        IpAddress = IPAddress.Parse("192.168.1.30"),
        MacAddress = "F8-F0-05-A4-95-AC",
        // Deliberately NOT Core's default 9760: the connect must use the port the board advertises.
        Port = 9761,
        Type = DeviceType.Nyquist1,
        ConnectionType = ConnectionType.Wifi,
    };

    private int _passes;
    private int _disposed;

    public int Passes => Volatile.Read(ref _passes);
    public new bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>End each pass by throwing <see cref="OperationCanceledException"/>.</summary>
    public bool ThrowWhenWindowCloses { get; init; }

    /// <summary>Throw this from every pass instead of listening.</summary>
    public Exception? Fault { get; init; }

    protected override async Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken)
    {
        var pass = Interlocked.Increment(ref _passes) - 1;
        if (Fault != null) { throw Fault; }

        var reply = replyForPass(pass);
        if (reply != null) { OnDeviceDiscovered(reply); }

        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ThrowWhenWindowCloses)
        {
            // Core's receive loops end quietly when the window closes.
        }

        return reply == null ? [] : [reply];
    }

    protected override void Dispose(bool disposing)
    {
        Interlocked.Exchange(ref _disposed, 1);
        base.Dispose(disposing);
    }
}
