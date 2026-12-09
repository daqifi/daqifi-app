using System.Net;
using System.Reflection;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.ViewModels;
using Xunit;
using DeviceType = Daqifi.Core.Device.DeviceType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// One device has one name in every pane, over USB and over WiFi (issue #816). Before, the same
/// Nyquist showed as "Nq1" (the part number) on the Devices tile, as "DAQiFi-95AC" (the WiFi host
/// name) in the Channels header, and as "Nyquist 1 E898" in the legend and the Device Logs picker.
/// </summary>
/// <remarks>
/// The devices are the app's own <see cref="SerialStreamingDevice"/> and
/// <see cref="DaqifiStreamingDevice"/>, built from what discovery reports, so the part number and the
/// host name are really there to be shown by mistake. Nothing here opens a port: a
/// <see cref="SerialStreamingDevice"/> constructs its <c>SerialPort</c> and never opens it.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DeviceNameConsistencyTests : IDisposable
{
    /// <summary>The bench Nq1's stored decimal serial; its display form is 7E2815916200E898.</summary>
    private const string BenchSerial = "9090539562006014104";

    private const string Label = "Nyquist 1 E898";

    private readonly List<IStreamingDevice> _registered = [];
    private readonly List<IDisposable> _disposables = [];

    public DeviceNameConsistencyTests() => Daqifi.Desktop.App.InitializeMobile();

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            try { disposable.Dispose(); } catch { /* best-effort cleanup */ }
        }
        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
        }
    }

    public static TheoryData<string> Transports => new() { "USB", "WiFi" };

    [Theory]
    [MemberData(nameof(Transports))]
    public void The_tile_the_drawer_title_the_channels_header_and_the_picker_agree(string transport)
    {
        var device = Connect<AbstractStreamingDevice>(transport == "USB" ? DiscoveredUsb() : DiscoveredWifi());

        var tile = Tile(device);
        var pane = Pane();

        // The drawer title binds SelectedTile.Name, so the tile's Name is both.
        Assert.Equal(Label, tile.Name);
        Assert.Equal(Label, pane.DeviceName);
        Assert.Equal(Label, Assert.Single(pane.ConnectedDeviceNames));
        Assert.Equal($"{Label} · {transport}", device.PickerLabel);
    }

    [Fact]
    public void A_rename_reaches_the_tile_and_the_channels_header_without_a_reconnect()
    {
        var device = Connect(DiscoveredUsb());
        var tile = Tile(device);
        var pane = Pane();
        var tileRaised = new List<string?>();
        tile.PropertyChanged += (_, e) => tileRaised.Add(e.PropertyName);

        device.FriendlyName = "Kiln";

        Assert.Contains(nameof(DeviceTileViewModel.Name), tileRaised);
        Assert.Equal("Kiln", tile.Name);
        Assert.Equal("Kiln", pane.DeviceName);
        Assert.Equal("Kiln", Assert.Single(pane.ConnectedDeviceNames));
    }

    [Fact]
    public void A_wifi_row_in_the_connect_dialog_shows_the_label_and_keeps_the_host_name_below()
    {
        var device = DiscoveredWifi();

        Assert.Equal(Label, device.DiscoveryLabel);
        Assert.Equal("DAQiFi-95AC · 192.168.4.50", device.DiscoveryDetail);
    }

    /// <summary>
    /// With no serial, or a type the app does not name, the row keeps the reported name: a label
    /// such as "Device E898" would tell the user less than the host name. The host name is then the
    /// title, so the grey line is the address alone rather than the host name twice.
    /// </summary>
    [Theory]
    [InlineData("", DeviceType.Nyquist1)]
    [InlineData(BenchSerial, DeviceType.Unknown)]
    public void A_wifi_row_without_a_full_label_keeps_todays_text(string serial, DeviceType type)
    {
        var device = DiscoveredWifi(serial, type);

        Assert.Equal("DAQiFi-95AC", device.DiscoveryLabel);
        Assert.Equal("192.168.4.50", device.DiscoveryDetail);
    }

    /// <summary>
    /// daqifi-core#1092: the desktop WiFi row and the mobile card show the same title for one Core
    /// discovery result: the friendly name when the reply gives one, else the type and serial tail.
    /// </summary>
    [Theory]
    [InlineData("Bench Nq1", "Bench Nq1")]
    [InlineData(null, Label)]
    public void A_wifi_row_and_the_mobile_card_show_the_same_discovery_name(string? friendlyName, string expected)
    {
        var info = WifiInfo(BenchSerial, DeviceType.Nyquist1, friendlyName);

        var desktop = new DaqifiStreamingDevice(info);
        var mobile = new Daqifi.Avalonia.Views.MobileDeviceItem(new Daqifi.Avalonia.Views.MobileShellViewModel(), info, "key");

        Assert.Equal(expected, desktop.DiscoveryLabel);
        Assert.Equal(expected, mobile.Name);
    }

    #region Helpers

    /// <summary>The bench Nq1 as the connect dialog builds it from a serial discovery result.</summary>
    private static SerialStreamingDevice DiscoveredUsb() =>
        new("COM9", "Nq1", BenchSerial, "3.9.1") { DeviceType = DeviceType.Nyquist1 };

    /// <summary>The bench Nq1 as the connect dialog builds it from a WiFi discovery result.</summary>
    private static DaqifiStreamingDevice DiscoveredWifi(string serial = BenchSerial, DeviceType type = DeviceType.Nyquist1) =>
        new(WifiInfo(serial, type, friendlyName: null));

    /// <summary>The bench Nq1's WiFi discovery result.</summary>
    private static DeviceInfo WifiInfo(string serial, DeviceType type, string? friendlyName) => new()
    {
        Name = "DAQiFi-95AC",
        SerialNumber = serial,
        FirmwareVersion = "3.9.1",
        IpAddress = IPAddress.Parse("192.168.4.50"),
        Port = 9760,
        Type = type,
        ConnectionType = Daqifi.Core.Device.Discovery.ConnectionType.Wifi,
        FriendlyName = friendlyName,
    };

    private T Connect<T>(T device) where T : IStreamingDevice
    {
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        return device;
    }

    private DeviceTileViewModel Tile(IStreamingDevice device)
    {
        var tile = new DeviceTileViewModel(device);
        _disposables.Add(tile);
        return tile;
    }

    /// <summary>
    /// A Channels pane whose rebuilds run inline: the test project pumps no dispatcher, so a posted
    /// rebuild would never run.
    /// </summary>
    private ChannelsPaneViewModel Pane()
    {
        var pane = new ChannelsPaneViewModel();
        _disposables.Add(pane);
        var field = typeof(ChannelsPaneViewModel).GetField(
            "_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(pane, (Action<Action>)(action => action()));
        return pane;
    }

    #endregion
}
