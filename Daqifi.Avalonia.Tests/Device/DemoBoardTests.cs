using System.Diagnostics;
using Daqifi.Core.Device;
using Daqifi.Avalonia.Views;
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

    /// <summary>The demo board has no connection of any kind, so no page says "WiFi" (#1737).</summary>
    [Fact]
    public void NoPage_SaysThatItIsConnectedOverWifi()
    {
        var device = DemoBoard.CreateDevice();
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());

            Assert.Equal("Demo board · Simulated signals", device.PickerLabel);
            Assert.Equal("Simulated signals", new DeviceLogsViewModel { SelectedDevice = device }.ConnectionTypeMessage);
            Assert.Null(WifiStatusMonitor.Describe(device));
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

    /// <summary>All 16 signals in one graph are an unreadable band, so the phone starts with those of the desktop.</summary>
    [Fact]
    public async Task OnThePhone_AConnectTurnsOnTheFirstThreeInputs()
    {
        var device = DemoBoard.CreateDevice();
        try
        {
            Assert.True(await Task.Run(device.Connect), device.LastConnectError?.ToString());
            var analog = device.DataChannels.Where(c => c.Type == ChannelType.Analog && !c.IsOutput).OrderBy(c => c.Index).ToList();

            new ConnectDefault(() => TimeProvider.System, action => action(), (_, _) => { }).Apply(device, analog, new ChannelSetMemory());

            await Eventually.True(() => device.DataChannels.Any(c => c.IsActive));
            Assert.Equal([0, 1, 2], device.DataChannels.Where(c => c.IsActive).Select(c => c.Index).Order());
        }
        finally { device.Disconnect(); }
    }

    /// <summary>One tap, as on the desktop. It must not record, also with the Record switch on.</summary>
    [Fact]
    public async Task OnThePhone_TheDemoStartsByItself()
    {
        using var shell = new MobileShellViewModel { PostToUiThread = action => action(), RecordStream = true };

        await shell.TryDemoCommand.ExecuteAsync(null);

        await Eventually.True(() => shell.IsStreaming);
        Assert.False(shell.IsRecording);
        shell.StreamToggleCommand.Execute(null);
        Assert.False(shell.IsStreaming);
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

    [Theory]
    [InlineData(86)]
    [InlineData(200)]
    [InlineData(8 * 3600)]
    [InlineData(3 * 24 * 3600)]
    public void A_recording_shows_how_long_the_computer_slept(int seconds)
    {
        const int Rate = 300;
        var decoder = new TimestampProcessor();
        decoder.SetTimestampFrequency("demo", SimulatedBoard.Status(isDemo: true).TimestampFreq);
        var next = SimulatedBoard.NextFrame(500, 500 + (long)seconds * Rate, Rate);

        var before = decoder.ProcessTimestamp("demo", SimulatedBoard.Stamp(499, Rate, isDemo: true)).Timestamp;
        var after = decoder.ProcessTimestamp("demo", SimulatedBoard.Stamp(next, Rate, isDemo: true)).Timestamp;

        Assert.Equal(seconds, (after - before).TotalSeconds, 0.001);
    }
}
