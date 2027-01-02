using System.Net;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Device.WiFiDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Two boards behind a router with port forwarding have one address and two ports. The list took the second for the
/// first: it didn't list it, and when the second one went it removed the first.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ConnectionManagerSameAddressTests : IDisposable
{
    private readonly DaqifiStreamingDevice _first = new(IPAddress.Parse("203.0.113.7"), 9760, "DAQiFi @ 203.0.113.7") { DeviceSerialNo = "0001" };
    private readonly DaqifiStreamingDevice _second = new(IPAddress.Parse("203.0.113.7"), 9761, "DAQiFi @ 203.0.113.7") { DeviceSerialNo = "E898" };

    public ConnectionManagerSameAddressTests() => Daqifi.Desktop.App.InitializeMobile();

    public void Dispose()
    {
        ConnectionManager.Instance.UnregisterConnectedDevice(_first);
        ConnectionManager.Instance.UnregisterConnectedDevice(_second);
    }

    [Fact]
    public void Two_boards_with_one_address_and_two_ports_are_two_boards()
    {
        var manager = ConnectionManager.Instance;
        manager.RegisterConnectedDevice(_first);
        manager.RegisterConnectedDevice(_second);
        Assert.Contains(manager.ConnectedDevices, device => ReferenceEquals(device, _second));

        manager.UnregisterConnectedDevice(_second);
        Assert.Contains(manager.ConnectedDevices, device => ReferenceEquals(device, _first));
    }
}
