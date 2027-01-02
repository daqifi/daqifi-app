using System.ComponentModel;
using System.Linq;
using Android.Content;
using Android.Net;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device.WiFiDevice;

namespace Daqifi.Avalonia.Android;

// NOTE: never write `Android.*`-qualified names inside this namespace; see MulticastDiscoveryScope.

/// <summary>
/// Binds the process to WiFi while the app looks for a board, connects to one, or has one connected,
/// but only while mobile data is the default network (#1281).
/// </summary>
/// <remarks>
/// <para>
/// Android sends an unbound socket through the default network. A WiFi network with no internet, as
/// the one of a new board, does not become the default while mobile data is on.
/// </para>
/// <para>
/// The binding is for the whole process, because Core opens the sockets. While it lasts, an error
/// report cannot leave the phone and waits. So it ends with the last hold, and it is never set when
/// WiFi or a VPN is the default network: then the system's own choice is right.
/// </para>
/// </remarks>
internal sealed class WifiBoardNetwork : IBoardNetwork
{
    private readonly object _gate = new();
    private readonly ConnectivityManager? _connectivity;
    private readonly List<ConnectivityManager.NetworkCallback> _callbacks = [];
    private int _holds;
    private Network? _bound;
    private IDisposable? _connectedHold;

    public WifiBoardNetwork(Context context)
    {
        // ApplicationContext, not the activity: this outlives any single activity.
        _connectivity = (context.ApplicationContext ?? context)
            .GetSystemService(Context.ConnectivityService) as ConnectivityManager;

        // Core reconnects a lost WiFi board by itself, on a new socket. So the hold lasts as long as
        // the board is in the list, and not only while it is connected.
        ConnectionManager.Instance.PropertyChanged += OnConnectionManagerPropertyChanged;
    }

    public IDisposable Hold()
    {
        lock (_gate)
        {
            if (_holds++ == 0) { Watch(); }
            Apply();
        }

        return new Release(this);
    }

    public bool IsOnWifi
    {
        get
        {
            if (_connectivity is null) { return true; }

            try
            {
                return FindWifi() is not null;
            }
            catch (Java.Lang.Exception ex)
            {
                AppLogger.Instance.Warning(ex, "The networks of the phone could not be read");
                return true;
            }
        }
    }

    private void OnConnectionManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ConnectionManager.ConnectedDevices)) { return; }

        var hasWifiBoard = ConnectionManager.Instance.ConnectedDevices.ToArray()
            .Any(device => device is DaqifiStreamingDevice wifi && BoardNetwork.IsLocalAddress(wifi.IpAddress));
        lock (_gate)
        {
            if (hasWifiBoard) { _connectedHold ??= Hold(); }
            else
            {
                _connectedHold?.Dispose();
                _connectedHold = null;
            }
        }
    }

    private void EndHold()
    {
        lock (_gate)
        {
            if (--_holds > 0) { return; }
            Unwatch();
            Bind(null);
        }
    }

    /// <summary>
    /// Binds to WiFi, or removes the binding, as the networks are now. A network that comes back is a
    /// new one for Android, and sockets on a binding to the old one fail, so this runs at each change.
    /// </summary>
    private void Apply()
    {
        lock (_gate)
        {
            if (_connectivity is null || _holds == 0) { return; }

            try
            {
                var isMobileDataDefault =
                    _connectivity.GetNetworkCapabilities(_connectivity.ActiveNetwork) is { } active
                    && active.HasTransport(TransportType.Cellular)
                    && !active.HasTransport(TransportType.Vpn);
                Bind(isMobileDataDefault ? FindWifi() : null);
            }
            catch (Java.Lang.Exception ex)
            {
                AppLogger.Instance.Warning(ex, "The networks of the phone could not be read");
            }
        }
    }

    private Network? FindWifi()
    {
        // Deprecated since Android 12 in favor of a callback, which would not have answered yet when
        // the first socket opens. It still works.
#pragma warning disable CA1422
        var networks = _connectivity!.GetAllNetworks();
#pragma warning restore CA1422
        return networks.FirstOrDefault(network =>
            _connectivity.GetNetworkCapabilities(network) is { } capabilities
            && capabilities.HasTransport(TransportType.Wifi)
            && !capabilities.HasTransport(TransportType.Vpn));
    }

    private void Bind(Network? network)
    {
        if (_connectivity is null || Equals(_bound, network)) { return; }

        // A null network removes the binding. False: the network is gone; the callback comes next.
        var isDone = _connectivity.BindProcessToNetwork(network);
        _bound = isDone ? network : null;
        AppLogger.Instance.Information(network is null
            ? "Connections use the network that the phone chooses"
            : isDone
                ? "Mobile data is the default network: connections use WiFi while the app talks to a board"
                : "The app could not choose WiFi for the connection to a board");
    }

    private void Watch()
    {
        if (_connectivity is null) { return; }

        try
        {
            var defaultNetwork = new ChangeCallback(Apply);
            _connectivity.RegisterDefaultNetworkCallback(defaultNetwork);
            _callbacks.Add(defaultNetwork);

            // Without the internet capability, which the network of a board does not have.
            using var builder = new NetworkRequest.Builder();
            builder.AddTransportType(TransportType.Wifi);
            builder.RemoveCapability(NetCapability.Internet);
            using var request = builder.Build();
            var wifi = new ChangeCallback(Apply);
            _connectivity.RegisterNetworkCallback(request!, wifi);
            _callbacks.Add(wifi);
        }
        catch (Java.Lang.Exception ex)
        {
            // Then the binding follows the networks only when a hold begins.
            AppLogger.Instance.Warning(ex, "Changes of the phone's networks cannot be followed");
        }
    }

    private void Unwatch()
    {
        foreach (var callback in _callbacks)
        {
            _connectivity?.UnregisterNetworkCallback(callback);
        }

        _callbacks.Clear();
    }

    private sealed class ChangeCallback(Action changed) : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network) => changed();

        public override void OnLost(Network network) => changed();

        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities) =>
            changed();
    }

    private sealed class Release(WifiBoardNetwork owner) : IDisposable
    {
        private int _isReleased;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isReleased, 1) == 0) { owner.EndHold(); }
        }
    }
}
