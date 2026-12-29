using System.Diagnostics;
using Daqifi.Demo;
using Daqifi.Desktop;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>The demo board inside the app, over its real local link.</summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DemoBoardTests
{
    [Fact]
    public void Connect_FindsANyquist1ThatSaysItIsADemo()
    {
        var device = DemoBoard.CreateDevice();
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());

            Assert.Equal(DemoBoard.Name, device.ShortLabel);
            Assert.Equal(16, device.DataChannels.Count(c => c.Type == ChannelType.Analog && !c.IsOutput));
            Assert.Equal(16, device.DataChannels.Count(c => c.Type == ChannelType.Digital));
            Assert.Equal(SimulatedBoard.DemoMaximumHz, device.MaxStreamingFrequency);
            using var tile = new DeviceTileViewModel(device);
            Assert.Equal(("DEMO", "SOURCE", "Simulated signals"), (tile.ConnectionLabel, tile.IdentifierLabel, tile.Identifier));
        }
        finally { device.Disconnect(); }
    }

    [Fact]
    public void AfterADisconnect_TheDemoConnectsAgain()
    {
        for (var turn = 0; turn < 2; turn++)
        {
            var device = DemoBoard.CreateDevice();
            Assert.True(device.Connect(), $"turn {turn}: {device.LastConnectError}");
            device.Disconnect();
        }
    }

    [Fact]
    public void TheAppNeverOffersFirmwareForIt() =>
        Assert.False(FirmwareUpdateCoordinator.IsNyquist(DemoBoard.CreateDevice()));

    [Fact]
    public void TheNextWifiSearchDoesNotAskForIt()
    {
        var device = DemoBoard.CreateDevice();
        try
        {
            Assert.True(device.Connect());
            var settings = TestSettings.Private();

            ConnectionManager.RememberWifiDevice(device, settings);

            Assert.Empty(settings.RecentWifiDevices);
        }
        finally { device.Disconnect(); }
    }

    [Fact]
    public void EachSignalStaysInTheRangeOfTheInputs()
    {
        for (var channel = 0; channel < 16; channel++)
        {
            for (var step = 0; step < 20_000; step++)
            {
                Assert.InRange(DemoSignals.Volts(channel, step / 1000.0), 0, 5);
                Assert.InRange(DemoSignals.DemoVolts(channel, step / 1000.0), 0, 5);
            }
        }
    }

    [Theory]
    [InlineData(500, 510, 500)]
    [InlineData(500, 700, 500)]
    [InlineData(500, 2_880_500, 2_880_499)]
    public void After_a_pause_of_the_app_the_board_goes_on_with_the_present_and_does_not_send_what_was_missed(
        long sent, long due, long next) =>
        Assert.Equal(next, SimulatedBoard.NextFrame(sent, due, rate: 100));
}
