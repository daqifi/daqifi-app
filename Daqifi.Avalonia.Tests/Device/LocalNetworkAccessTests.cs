using System.Net;
using System.Net.Sockets;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A Mac or an iPhone that blocks the local network gives "No route to host", the same error as an address
/// that nobody has. So the message names the setting beside the other steps, and only there.
/// </summary>
public sealed class LocalNetworkAccessTests
{
    private const string OnMac = " Also open System Settings, Privacy & Security, Local Network, and check that " +
                                 "DAQiFi is on. If it is on already, restarting the app can help.";
    private const string OnIos = " Also open Settings, Privacy & Security, Local Network, and check that " +
                                 "DAQiFi is on. If it is on already, restarting the app can help.";

    [Fact]
    public void Both_desktop_messages_name_the_setting_on_a_Mac_after_no_route_to_host()
    {
        var device = Failed(SocketError.HostUnreachable);

        Assert.Equal(
            $"Could not connect to '192.0.2.10'. Verify the device is powered on and reachable on this network.{OnMac}",
            ConnectionDialogViewModel.ManualWifiErrorFor("192.0.2.10", device, isOnMac: true));
        Assert.EndsWith($"Then click Connect again.{OnMac}", ConnectionDialogViewModel.WiFiConnectErrorFor(device, isOnMac: true));
        Assert.EndsWith("on this network.", ConnectionDialogViewModel.ManualWifiErrorFor("192.0.2.10", device, isOnMac: false));
        Assert.EndsWith("Then click Connect again.", ConnectionDialogViewModel.WiFiConnectErrorFor(device, isOnMac: false));
    }

    [Fact]
    public void A_refused_connection_reached_the_device_so_no_setting_is_named()
    {
        var device = Failed(SocketError.ConnectionRefused);

        Assert.DoesNotContain("Local Network", ConnectionDialogViewModel.ManualWifiErrorFor("192.0.2.10", device, isOnMac: true));
        Assert.DoesNotContain("Local Network", ConnectionDialogViewModel.WiFiConnectErrorFor(device, isOnMac: true));
        Assert.DoesNotContain("Local Network", MobileFailureText.NoConnection("Bench", device.LastConnectError, isOnIos: true));
    }

    [Fact]
    public void The_phone_message_names_the_setting_only_on_iOS()
    {
        var error = new IOException("outer", new SocketException((int)SocketError.HostUnreachable));
        const string text = "Could not connect to Bench — the address cannot be reached. " +
                            "Make sure that both devices are on the same WiFi network.";

        Assert.Equal(text + OnIos, MobileFailureText.NoConnection("Bench", error, isOnIos: true));
        Assert.Equal(text, MobileFailureText.NoConnection("Bench", error, isOnIos: false));
    }

    private static DaqifiStreamingDevice Failed(SocketError code)
    {
        // Nothing listens there, so the connect fails at once. The system of the test gives the error a code of its own.
        using var closed = new Socket(SocketType.Stream, ProtocolType.Tcp);
        closed.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var device = new FailingDevice(((IPEndPoint)closed.LocalEndPoint!).Port, code);
        Assert.False(device.Connect());
        return device;
    }

    private sealed class FailingDevice(int port, SocketError code) : DaqifiStreamingDevice(IPAddress.Loopback, port, "Bench")
    {
        protected override Exception ToConnectError(Exception ex) => new SocketException((int)code);
    }
}
