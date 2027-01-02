using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Demo;
using Daqifi.Desktop.Device;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Brush = Avalonia.Media.IBrush;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// View-model for a single device tile. All presentation (stripe, labels,
/// tile colors) is computed from the underlying device's current state so a
/// device that reconnects or updates its firmware updates in place.
/// </summary>
public sealed class DeviceTileViewModel : ObservableObject, IDisposable
{
    private readonly INotifyPropertyChanged? _deviceNotifier;

    /// <summary>The underlying streaming device this tile represents.</summary>
    public IStreamingDevice Device { get; }

    // Upstream's FriendlyName and IsWifiFirmwareOutdated relays were removed: no view binds them
    // and no code reads them. The drawer binds Shell.SelectedDevice.IsWifiFirmwareOutdated (#448).

    /// <summary>
    /// Primary display name, on the tile and as the drawer title: the device's
    /// <see cref="IStreamingDevice.ShortLabel"/> ("Nyquist 1 E898", or the friendly name), the name
    /// the legend, the Device Logs picker and the Channels pane use too (issue #816). Upstream shows
    /// the part number ("Nq1"), which is the same for every board of one model.
    /// </summary>
    public string Name => Device.ShortLabel;

    /// <summary><see cref="Name"/> in its two pieces, which the tile shows (#1429).</summary>
    // Downstream-only: no upstream counterpart.
    public DeviceLabel Label => DeviceLabels.InPieces(Device);

    /// <summary>Serial number as shown on the tile.</summary>
    public string SerialNumber => Device.DeviceSerialNo;

    /// <summary>Firmware version as shown on the tile.</summary>
    public string Version => Device.DeviceVersion;

    /// <summary>
    /// User-friendly device type — "Nyquist 1/2/3" for the recognized family, what a custom board calls
    /// itself, else its part number, and "Unknown" before detection completes.
    /// </summary>
    public string DeviceTypeDisplay => Device.ProductName is { Length: > 0 } name ? name : "Unknown";

    /// <summary>COM port (USB) or IP address (WiFi).</summary>
    public string Identifier => Device.DisplayIdentifier;

    /// <summary>
    /// The label of <see cref="Identifier"/> in the drawer: "PORT" for USB, "ADDRESS" for WiFi
    /// (issue #1150). "IDENTIFIER" did not say what the value is.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string IdentifierLabel => IsDemo ? "SOURCE" : IsUsb ? "PORT" : "ADDRESS";

    /// <summary>Whether this is the demo board of the app, which has no network settings and no firmware.</summary>
    // Downstream-only: no upstream counterpart.
    public bool IsDemo => Device is DemoDevice;

    /// <summary>"USB", "WIFI" or "DEMO" label for the connection chip.</summary>
    public string ConnectionLabel => IsDemo ? "DEMO" : Device.ConnectionType == ConnectionType.Usb ? "USB" : "WIFI";

    /// <summary>Whether the device is on a USB connection.</summary>
    public bool IsUsb => Device.ConnectionType == ConnectionType.Usb;

    /// <summary>Whether the device needs a firmware update.</summary>
    public bool IsFirmwareOutdated => Device.IsFirmwareOutdated;

    /// <summary>
    /// Whether the tile shows the UPDATE pill: the firmware is outdated, and no update runs on this
    /// device. During an update the UPDATING pill replaces it (issue #643); the tile showed both.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public bool ShowsUpdateAvailable => IsFirmwareOutdated && !IsUpdatingFirmware;

    /// <summary>WiFi module firmware version as read from the device (or "Unknown").</summary>
    public string WifiVersion => Device.WifiFirmwareVersion;

    /// <summary>
    /// Whether to show the WiFi firmware version line — only for USB-connected Nyquist (WINC1500)
    /// devices. ESP32-based devices have no separate WiFi firmware version to display.
    /// </summary>
    public bool ShowWifiVersion => IsUsb && Device.HasWincWifiModule;

    /// <summary>Whether the device is currently connected.</summary>
    public bool IsConnected => Device.IsConnected;

    /// <summary>
    /// Whether a firmware update is running on this device. The tile shows an UPDATING pill while
    /// it is true (issue #570): during the write the device is in its bootloader, and the green
    /// "connected" dot and the old version told the user nothing about that.
    /// </summary>
    /// <remarks>
    /// Set by <see cref="DevicesPaneViewModel"/> from <c>ConnectionManager.DeviceBeingUpdated</c>,
    /// which is one value for the whole app; the device itself carries no such flag.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public bool IsUpdatingFirmware
    {
        get => _isUpdatingFirmware;
        set
        {
            if (SetProperty(ref _isUpdatingFirmware, value))
            {
                OnPropertyChanged(nameof(ShowsUpdateAvailable));
            }
        }
    }

    private bool _isUpdatingFirmware;

    /// <summary>
    /// Type-coded stripe color — cyan for USB, purple for WiFi. Connection
    /// type is a meaningful dimension operators sort by, so it earns a
    /// dedicated hue.
    /// </summary>
    public Brush StripeBrush => IsUsb ? UsbAccent : WifiAccent;

    /// <summary>Background color for the tile.</summary>
    public Brush TileBackground => SurfaceRaised;

    /// <summary>Border color — stripe color when connected, dim otherwise.</summary>
    public Brush TileBorderBrush => IsConnected ? StripeBrush : BorderDim;

    /// <summary>Creates a tile bound to the given device.</summary>
    public DeviceTileViewModel(IStreamingDevice device)
    {
        Device = device;
        _deviceNotifier = device as INotifyPropertyChanged;
        if (_deviceNotifier != null)
        {
            _deviceNotifier.PropertyChanged += OnDevicePropertyChanged;
        }
    }

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Null/empty PropertyName is the INotifyPropertyChanged "everything changed" convention;
        // re-raise all of this tile's derived properties so a bulk notification isn't silently dropped.
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(string.Empty);
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(IStreamingDevice.ShortLabel):
                OnPropertyChanged(nameof(Name));
                OnPropertyChanged(nameof(Label));
                break;
            case nameof(IStreamingDevice.IsConnected):
                OnPropertyChanged(nameof(IsConnected));
                OnPropertyChanged(nameof(TileBorderBrush));
                break;
            case nameof(IStreamingDevice.IsFirmwareOutdated):
                OnPropertyChanged(nameof(IsFirmwareOutdated));
                OnPropertyChanged(nameof(ShowsUpdateAvailable));
                break;
            case nameof(IStreamingDevice.DeviceType):
            case nameof(IStreamingDevice.ProductName):
                OnPropertyChanged(nameof(DeviceTypeDisplay));
                break;
            case nameof(IStreamingDevice.WifiFirmwareVersion):
                OnPropertyChanged(nameof(WifiVersion));
                break;
            case nameof(IStreamingDevice.HasWincWifiModule):
                OnPropertyChanged(nameof(ShowWifiVersion));
                break;
            case nameof(IStreamingDevice.DeviceSerialNo):
                OnPropertyChanged(nameof(SerialNumber));
                break;
            case nameof(IStreamingDevice.DeviceVersion):
                OnPropertyChanged(nameof(Version));
                break;
            case nameof(IStreamingDevice.IpAddress):
            case nameof(IStreamingDevice.DisplayIdentifier):
                OnPropertyChanged(nameof(Identifier));
                break;
        }
    }

    /// <summary>Detaches the device subscription.</summary>
    public void Dispose()
    {
        if (_deviceNotifier != null)
        {
            _deviceNotifier.PropertyChanged -= OnDevicePropertyChanged;
        }
    }

    private static readonly Brush SurfaceRaised = MakeBrush("#171A20");
    private static readonly Brush BorderDim = MakeBrush("#2A2F38");
    private static readonly Brush UsbAccent = MakeBrush("#06B6D4");
    private static readonly Brush WifiAccent = MakeBrush("#A855F7");

    private static ImmutableSolidColorBrush MakeBrush(string hex)
    {
        // WPF BrushConverter + Freeze() → ImmutableSolidColorBrush (born frozen).
        return new ImmutableSolidColorBrush(Color.Parse(hex));
    }
}
