using System.Reflection;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.Firmware;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Minimal concrete <see cref="AbstractStreamingDevice"/> over a real Core device, for tests that
/// drive <see cref="MobileShellViewModel"/>. The wrapper's own <c>SendMessage</c> is a no-op:
/// nothing here reads what the wrapper sends, and the silent transport these tests pair it with
/// would not answer it anyway.
/// </summary>
internal sealed class ShellTestDevice : AbstractStreamingDevice, Daqifi.Desktop.Device.IStreamingDevice
{
    public ShellTestDevice(string name)
    {
        Name = name;
    }

    /// <summary>The transport the device reports. WiFi unless a test makes it a USB (OTG) device.</summary>
    public ConnectionType Connection { get; set; } = ConnectionType.Wifi;

    public override ConnectionType ConnectionType => Connection;

    /// <summary>What the device reports after an apply. Unset, it has the settings it was sent.</summary>
    internal Func<ReportedNetworkSettings?>? ReportsNetworkSettings { get; set; }

    public Task<ReportedNetworkSettings?> ReadNetworkSettingsAsync() => Task.FromResult(ReportsNetworkSettings is { } report
        ? report()
        : new ReportedNetworkSettings(NetworkConfiguration.Mode, NetworkConfiguration.Ssid, NetworkConfiguration.SecurityType));

    /// <summary>Whether the device reports a connection. Unset, its Core device says it.</summary>
    internal bool? Connected { get; set; }

    public override bool IsConnected => Connected ?? base.IsConnected;

    /// <summary>What the device answers to the WiFi state query. Unset, it does not know the query.</summary>
    internal Func<WifiLinkState?>? ReportsWifiLink { get; set; }

    protected override Task<WifiLinkState?> ReadWifiLinkStateAsync(CancellationToken cancellationToken) =>
        Task.FromResult(ReportsWifiLink?.Invoke());

    /// <summary>
    /// When true, SD-card commands (an SD log stop) go to the same Core device, as they do for a
    /// USB device. Off by default, so the tests that do not opt in keep the wrapper's own answer.
    /// </summary>
    public bool ServesSd { get; set; }

    protected override DaqifiStreamingDevice? CoreDeviceForSd => ServesSd ? CoreDevice : null;

    private readonly List<string> _sent = [];

    /// <summary>The command text of every message the wrapper sent, in order.</summary>
    public IReadOnlyList<string> Sent
    {
        get { lock (_sent) { return _sent.ToList(); } }
    }

    /// <summary>When set, every message the wrapper sends throws this.</summary>
    public Exception? SendFailure { get; set; }

    protected override void SendMessage(IOutboundMessage<string> message)
    {
        if (SendFailure is { } failure) { throw failure; }
        lock (_sent) { _sent.Add(message.Data); }
    }

    public void AttachCore(DaqifiStreamingDevice coreDevice) => CoreDevice = coreDevice;

    /// <summary>Raises a change of <paramref name="propertyName"/>, as the device does when its state moves.</summary>
    public void RaisePropertyChanged(string propertyName) => OnPropertyChanged(propertyName);

    /// <summary>
    /// Takes the Core device away without a disconnect, so the next streaming command throws
    /// <c>DeviceNotConnectedException</c> while the device still reports what it was doing.
    /// </summary>
    public void DetachCore() => CoreDevice = null;

    private int _disconnectCalls;

    /// <summary>How many times anything called <see cref="Disconnect"/> on this device.</summary>
    public int DisconnectCalls => Volatile.Read(ref _disconnectCalls);

    /// <summary>
    /// When set, <see cref="Disconnect"/> blocks on it after counting the call, so a test can hold
    /// one device's close open the way a board that never answers the close would.
    /// </summary>
    public ManualResetEventSlim? DisconnectGate { get; set; }

    public override bool Disconnect()
    {
        Interlocked.Increment(ref _disconnectCalls);
        DisconnectGate?.Wait(TimeSpan.FromSeconds(30));
        return base.Disconnect();
    }

    /// <summary>
    /// The handler <c>Connect</c> subscribes to Core's <c>StateChanged</c>, for a test that drops the
    /// transport. Its notifications arrive on the calling thread, in the device's own order.
    /// </summary>
    public void ForwardCoreStatus(object? sender, DeviceStateChangedEventArgs e) => OnCoreStatusChanged(sender, e);

    public void SyncFromCore(DaqifiDevice coreDevice) => SyncFromCoreDevice(coreDevice);

    /// <summary>
    /// Hands this device to the shell the way a completed connection does. The shell's adopt step
    /// is private — the public routes into it (WiFi connect, USB connect) each need a live
    /// transport or a platform connector — so it is reached by name, and the test exercises the
    /// shell's real adoption rather than a copy of it.
    /// </summary>
    public void AdoptInto(MobileShellViewModel shell)
    {
        var adopt = typeof(MobileShellViewModel).GetMethod(
            "AdoptConnectedDevice", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(adopt);
        adopt.Invoke(shell, [this]);
    }

    /// <summary>
    /// Makes the start that runs now run at <paramref name="hz"/>, as a start whose enabled
    /// channels cannot sustain the rate that was set does (#980, #1254). The cap writes the rate
    /// of the start, which is private, so it is reached by name.
    /// </summary>
    public void RunAtLoweredRate(int hz)
    {
        var started = typeof(AbstractStreamingDevice).GetField(
            "_startedRateHz", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(started);
        started.SetValue(this, hz);
        Assert.Equal(hz, RunningStreamingFrequency);
    }
}
