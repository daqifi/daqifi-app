using Daqifi.Demo;
using System.ComponentModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using WifiDeviceFinder = Daqifi.Core.Device.Discovery.WifiDeviceFinder;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// What the WiFi of one device does now, in words (issue #775), and whether the device joined the
/// network after an apply (issue #1457). The desktop's device drawer and the phone's Device sheet each
/// have one.
/// </summary>
/// <remarks>
/// It only reads from the device: once when it gets the device, and after an apply each
/// <see cref="Interval"/> for at most <see cref="Duration"/>. A stream, an SD card operation and a
/// firmware update keep the connection for themselves.
/// </remarks>
// Downstream-only: no upstream counterpart.
public sealed class WifiStatusMonitor : ObservableObject, IDisposable
{
    /// <summary>
    /// Shown when a device has no link, or no address, at the end of the reads after an apply. The
    /// device does not report the reason, so the text names the usual ones. Its WiFi module has only the 2.4 GHz band.
    /// </summary>
    internal const string JoinFailedText =
        "Not connected to WiFi. The device did not join the network. Check the network name and the password, " +
        "and that the network is in range and uses 2.4 GHz.";

    internal const string JoiningText = "The device joins the network now. This can take one minute.";

    /// <summary>How long the reachability probe waits for the device to answer.</summary>
    private static readonly TimeSpan ReachabilityProbeTimeout = TimeSpan.FromSeconds(2);

    private enum Join { None, InProgress, Failed, Ended }

    private readonly NetworkSettingsEditor? _settings;
    private readonly string _here;
    private IStreamingDevice? _device;
    private CancellationTokenSource? _reads;
    private Join _join;

    /// <summary>True from the start of an apply until the next read, which can be of another device.</summary>
    private bool _isReadDue;

    /// <summary>The answer of the last reachability probe, for one address of the device.</summary>
    private (string Address, bool Reachable)? _reachability;

    /// <param name="settings">Its applies are followed; null for none.</param>
    /// <param name="here">What the texts call the computer or phone that the app runs on.</param>
    public WifiStatusMonitor(NetworkSettingsEditor? settings, string here = "this computer")
    {
        _settings = settings;
        _here = here;
        if (_settings is not null) { _settings.PropertyChanged += OnSettingsPropertyChanged; }
    }

    /// <summary>How long the reads go on after an apply, while the device joins or starts the network.</summary>
    internal TimeSpan Duration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The time between two of those reads.</summary>
    internal TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Asks the address a USB device reports whether it answers this computer, and gives the TCP
    /// data port of the answer. The default sends one unicast UDP discovery query (Daqifi.Core
    /// <c>WifiDeviceFinder.ProbeTcpDataPortAsync</c>, port 30303) and waits for the reply. It does
    /// not open TCP 9760: the device accepts one TCP client only. Settable so tests send no packet.
    /// </summary>
    /// <remarks>
    /// Null means only that discovery did not confirm the address: Core returns no port for a lost
    /// UDP reply, and for a reply without a usable port, and the firmware on the bench board
    /// accepts connections only some of the time. A manual connect to the address can still work,
    /// so the line names the discovery result and does not call the board unreachable (review of
    /// PR #786).
    /// </remarks>
    internal Func<IPAddress, CancellationToken, Task<int?>> ProbeReachableAsync { get; set; } =
        static (address, token) => WifiDeviceFinder.ProbeTcpDataPortAsync(address, ReachabilityProbeTimeout, token);

    /// <summary>
    /// Where an address that the probe confirmed is remembered as a recent WiFi device (issue
    /// #1132); <c>null</c> for nowhere. Settable so tests use their own file.
    /// </summary>
    internal Func<DaqifiSettings?> RecentWifiDeviceMemory { get; set; } = static () => DaqifiSettings.Instance;

    /// <summary>The device on the screen, or null. A new one is read once.</summary>
    public IStreamingDevice? Device
    {
        get => _device;
        set
        {
            Follow(value);
            Read(untilLinked: false);
        }
    }

    /// <summary>What the device's WiFi does now, or null when that is not known.</summary>
    public string? Text => IsJoinFailed ? JoinFailedText : Describe(_device, Reachable, _here);

    /// <summary>
    /// How the device joins the network of the last apply: in progress, then the result. It goes with
    /// the other results of that apply (an edit, the next apply), and it is null when the device does
    /// not report its state.
    /// </summary>
    public string? JoinText =>
        _join == Join.None || _device?.WifiLinkState is null || _settings is { Applied: false, Note: null } ? null
        : _join == Join.InProgress ? JoiningText : Text;

    /// <summary>True when the device did not join the network of the last apply.</summary>
    public bool IsJoinFailed => _join == Join.Failed && _device is not null && IsOffNetwork(_device);

    /// <summary>
    /// True when the device joined the network of the last apply and is still on it. A device that gets
    /// its address after the time limit joined too.
    /// </summary>
    public bool IsJoined =>
        _join is Join.Ended or Join.Failed && JoinText is not null
        && _device is { WifiLinkState: WifiLinkState.Connected } && UsableAddress(_device) is not null;

    /// <summary>
    /// True when the device joined and the app found it over WiFi. A device can report a joined network and
    /// an address where nothing answers, so its own report is not shown as a success.
    /// </summary>
    public bool IsJoinConfirmed => IsJoined && Reachable == true;

    /// <summary>
    /// <see cref="NetworkSettingsEditor.Note"/>, without "if it does not join the network, check the
    /// password" after the device joined. Another note stays: a join does not answer it.
    /// </summary>
    public string? ApplyNote =>
        _settings?.Note is { } note && !(IsJoined && note == NetworkSettingsEditor.PasswordNotConfirmedText) ? note : null;

    private static bool IsOffNetwork(IStreamingDevice device) =>
        device.WifiLinkState == WifiLinkState.NoLink
        || (device.WifiLinkState == WifiLinkState.Connected && UsableAddress(device) is null);

    /// <summary>The probe answer for the address that the device reports now, or null for none.</summary>
    private bool? Reachable =>
        _device is not null && _reachability is { } probe && probe.Address == UsableAddress(_device) ? probe.Reachable : null;

    /// <summary>The text of <see cref="Text"/> for <paramref name="device"/>.</summary>
    /// <remarks>
    /// <para>
    /// A device on WiFi is connected: the app speaks to it at its address now. A device on USB
    /// reports its own state (<see cref="IStreamingDevice.RefreshWifiLinkStateAsync"/>), and the
    /// text says only that. A board that reports a joined network and an address can still be
    /// unreachable from this computer: on the bench it answered no UDP discovery and no TCP on
    /// port 9760 while it reported 192.168.1.30 (real-device check of PR #786). So a self-report
    /// never reads "Connected", and the address is marked as reported by the device.
    /// </para>
    /// <para>
    /// The address is shown only when the device has one; firmware reports <c>0.0.0.0</c> when the
    /// link is down.
    /// </para>
    /// <para>
    /// <paramref name="reachable"/> is the answer of the reachability probe for a joined device:
    /// true when WiFi discovery from this computer found the address, false when it did not confirm
    /// it, null when no probe answered yet.
    /// </para>
    /// </remarks>
    internal static string? Describe(IStreamingDevice? device, bool? reachable = null, string here = "this computer")
    {
        // The demo board is in the app and has no WiFi (#1737).
        if (device is null or DemoDevice) return null;

        var address = UsableAddress(device);
        if (device.ConnectionType == ConnectionType.Wifi)
        {
            return address is null ? "Connected over WiFi" : $"Connected over WiFi · {address}";
        }

        var reported = address is null ? string.Empty : $" · {address} (reported by the device)";

        return device.WifiLinkState switch
        {
            WifiLinkState.Connected => (address, reachable) switch
            {
                (not null, true) => $"Joined WiFi · {address} · Found by WiFi discovery from {here}",
                (not null, false) => $"Joined WiFi{reported} · Not confirmed by WiFi discovery from {here}",
                _ => $"Joined WiFi{reported}",
            },
            WifiLinkState.AccessPointIdle => $"Own network on, nobody joined{reported}",
            WifiLinkState.NoLink => "Not connected to WiFi",
            WifiLinkState.Initializing => "WiFi is starting",
            WifiLinkState.InitializationFault => "WiFi module fault: it does not start",
            WifiLinkState.Unavailable => "WiFi is off",
            _ => null,
        };
    }

    /// <summary>The device's address, or null when it has none (firmware reports <c>0.0.0.0</c>).</summary>
    private static string? UsableAddress(IStreamingDevice device) =>
        string.IsNullOrWhiteSpace(device.IpAddress) || device.IpAddress == "0.0.0.0" ? null : device.IpAddress;

    /// <summary>The address of a link that is up, or null.</summary>
    private static string? LinkedAddress(IStreamingDevice device) =>
        device.WifiLinkState is WifiLinkState.Connected or WifiLinkState.AccessPointIdle ? UsableAddress(device) : null;

    private void Follow(IStreamingDevice? device)
    {
        if (_device is INotifyPropertyChanged before) { before.PropertyChanged -= OnDevicePropertyChanged; }
        _device = device;
        if (_device is INotifyPropertyChanged after) { after.PropertyChanged += OnDevicePropertyChanged; }
    }

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IStreamingDevice.WifiLinkState) or nameof(IStreamingDevice.IpAddress))
        {
            RaiseTextChanged();
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            // The device restarts its WiFi with the new settings, so follow it until it has a link.
            case nameof(NetworkSettingsEditor.Applied) when _settings!.Applied:
            case nameof(NetworkSettingsEditor.Note) when _settings!.Note is not null:
                Read(untilLinked: true);
                break;
            case nameof(NetworkSettingsEditor.Applied):
            case nameof(NetworkSettingsEditor.Note):
                RaiseTextChanged();
                break;
            // An apply ends the join before it. When it fails, one read shows what the WiFi does now.
            case nameof(NetworkSettingsEditor.IsApplying) when _settings!.IsApplying:
                StopReads();
                _join = Join.None;
                _isReadDue = true;
                RaiseTextChanged();
                break;
            case nameof(NetworkSettingsEditor.IsApplying) when _isReadDue:
                Read(untilLinked: false);
                break;
        }
    }

    private void RaiseTextChanged()
    {
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(JoinText));
        OnPropertyChanged(nameof(IsJoinFailed));
        OnPropertyChanged(nameof(IsJoined));
        OnPropertyChanged(nameof(IsJoinConfirmed));
        OnPropertyChanged(nameof(ApplyNote));
    }

    /// <summary>
    /// Reads the WiFi state of the device again: once, or until the new link has settled and at most
    /// for <see cref="Duration"/>. A new call stops the previous one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// After an apply, one "Connected" is not enough to stop (review of PR #786). The firmware
    /// latches Connected from an association event, and it can report it for the old link while
    /// the new one is not up yet (daqifi-nyquist-firmware#1060). The address can also still be
    /// <c>0.0.0.0</c>. So the reads stop only when two in a row report a link with the same
    /// address. Otherwise they go on to the end of the window, and the line ends on the last state.
    /// </para>
    /// <para>
    /// The address from before the apply can be of the old link, for more than two reads. It counts
    /// only after a read with no link, or at the end of the window.
    /// </para>
    /// <para>
    /// No read occurs during a firmware update (<see cref="DeviceCommandAvailability"/>): the
    /// update owns the device's connection, as for every other drawer command.
    /// </para>
    /// </remarks>
    private void Read(bool untilLinked)
    {
        StopReads();
        _isReadDue = false;
        _reachability = null;
        _join = untilLinked && _device?.NetworkConfiguration.Mode == WifiMode.ExistingNetwork ? Join.InProgress : Join.None;
        RaiseTextChanged();
        if (_device is null) return;

        _reads = new CancellationTokenSource();
        _ = ReadAsync(_device, untilLinked, _reads.Token);
    }

    private void StopReads()
    {
        _reads?.Cancel();
        _reads?.Dispose();
        _reads = null;
    }

    private async Task ReadAsync(IStreamingDevice device, bool untilLinked, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + Duration;
        var isTimeUp = false;
        var oldAddress = LinkedAddress(device);
        string? linkedAddress = null;
        try
        {
            while (DeviceCommandAvailability.IsAvailable(device))
            {
                if (!device.IsConnectionBusy)
                {
                    await device.RefreshWifiLinkStateAsync(token);
                    // After the read: the phone can sleep between two reads, and the result needs a new one.
                    isTimeUp = DateTime.UtcNow >= deadline;
                    if (!untilLinked || isTimeUp) break;

                    var address = LinkedAddress(device);
                    if (address is null) { oldAddress = null; }
                    else if (address == linkedAddress && address != oldAddress) { break; }
                    linkedAddress = address;
                }

                await Task.Delay(Interval, token);
            }

            token.ThrowIfCancellationRequested();
            if (_join == Join.InProgress)
            {
                _join = isTimeUp && IsOffNetwork(device) ? Join.Failed : Join.Ended;
                RaiseTextChanged();
            }

            await ProbeReachabilityAsync(device, token);
        }
        catch (OperationCanceledException)
        {
            // The screen shows another device or closed, or a new read started.
        }
    }

    /// <summary>
    /// For a USB device that reports a joined network and an address, asks that address whether it
    /// answers this computer, and shows the answer (real-device check of PR #786).
    /// </summary>
    /// <remarks>
    /// Only <see cref="WifiLinkState.Connected"/> is probed. A device that hosts its own network
    /// (<see cref="WifiLinkState.AccessPointIdle"/>) is reachable only from a computer that joined
    /// that network, so a failed probe would say nothing useful. A probe that faults (for example,
    /// this computer has no network) gives no answer, and the line stays as the device reports it.
    /// </remarks>
    private async Task ProbeReachabilityAsync(IStreamingDevice device, CancellationToken token)
    {
        if (device.ConnectionType != ConnectionType.Usb
            || device.WifiLinkState != WifiLinkState.Connected
            || !DeviceCommandAvailability.IsAvailable(device)
            || UsableAddress(device) is not { } address
            || !IPAddress.TryParse(address, out var ip))
        {
            return;
        }

        int? port;
        try
        {
            port = await ProbeReachableAsync(ip, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;
        }

        token.ThrowIfCancellationRequested();
        _reachability = (address, port is not null);
        RaiseTextChanged();

        if (port is { } tcpPort)
        {
            RememberConfirmedAddress(device, address, tcpPort);
        }
    }

    /// <summary>
    /// Remembers a USB device whose reported address answered the probe as a recent WiFi device, so
    /// the WiFi tab of ADD DEVICE asks that address by unicast and finds the board also on a
    /// network that drops broadcast (issue #1132). Only a WiFi connect added one before, so on a new
    /// install the WiFi tab found nothing until the user typed the address.
    /// </summary>
    /// <remarks>
    /// Only an address that the probe confirmed is kept, never the device's own report (a board
    /// once reported an address that answered nothing, real-device check of PR #786). The WiFi tab
    /// still lists the board only when it answers there. A device without a serial number is not
    /// kept: the serial number is what a later WiFi connect replaces the entry by. Best effort: a
    /// failure is logged, and the drawer goes on.
    /// </remarks>
    private void RememberConfirmedAddress(IStreamingDevice device, string address, int port)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(device.DeviceSerialNo)
                || RecentWifiDeviceMemory() is not { } settings)
            {
                return;
            }

            settings.RememberRecentWifiDevice(new RecentWifiDevice(
                device.DeviceSerialNo, device.ShortLabel, address, port, DateTime.UtcNow));
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not remember {device.DeviceDisplayName} as a recent WiFi device.");
        }
    }

    public void Dispose()
    {
        StopReads();
        Follow(null);
        if (_settings is not null) { _settings.PropertyChanged -= OnSettingsPropertyChanged; }
    }
}
