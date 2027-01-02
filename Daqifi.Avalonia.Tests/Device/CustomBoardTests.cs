using System.Net;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A board that DAQiFi built for one customer, over a real local link. The app has no code for it: what is special
/// about it comes from the board.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class CustomBoardTests : IAsyncLifetime
{
    private readonly CustomBoard _board = new();
    private DaqifiStreamingDevice _device = null!;

    public async Task InitializeAsync()
    {
        _device = new DaqifiStreamingDevice(IPAddress.Loopback, _board.Port, "custom");
        Assert.True(await Task.Run(_device.Connect), _device.LastConnectError?.ToString());
    }

    public async Task DisposeAsync()
    {
        ConnectionManager.Instance.ConnectedDevices.Remove(_device);
        _device.Disconnect();
        await _board.DisposeAsync();
    }

    private IChannel Input(int index) =>
        _device.DataChannels.Single(c => c.Type == ChannelType.Analog && c.Index == index);

    [Fact]
    public void The_app_shows_what_the_board_calls_itself()
    {
        using var tile = new DeviceTileViewModel(_device);

        Assert.Equal("Pump rig", tile.DeviceTypeDisplay);
        Assert.Equal("Pump rig 004D", _device.ShortLabel);
        Assert.Equal(20, _device.DataChannels.Count(c => c.Type == ChannelType.Analog));
        Assert.Equal([1, 2], _device.DataChannels.Where(c => c.IsPwmCapable).Select(c => c.Index));
    }

    [Fact]
    public void An_input_with_a_sensor_has_its_name_and_its_scaling()
    {
        ConnectionManager.Instance.RegisterConnectedDevice(_device);

        var pressure = Input(19);
        Assert.Equal(("Pump pressure", "psi", true), (pressure.Name, pressure.ScaledUnit, pressure.IsScalingActive));
        Assert.Equal("x * 25 - 12.5", pressure.ScaleExpression);
        Assert.True(pressure.AppliesScaling);
        // The others are as on every board.
        Assert.Equal(("AI0", "", false), (Input(0).Name, Input(0).ScaledUnit, Input(0).IsScalingActive));
    }

    /// <summary>AI0 has the coarse converter of the board and AI19 the fine one with the sensor. Both read the same wave.</summary>
    [Fact]
    public async Task A_stream_gives_volts_and_the_unit_of_the_sensor()
    {
        ConnectionManager.Instance.RegisterConnectedDevice(_device);
        var (volts, pressure) = (Input(0), Input(19));
        _device.AddChannel(volts);
        _device.AddChannel(pressure);

        _device.InitializeStreaming();
        await Eventually.True(() => pressure.ActiveSample is not null && volts.ActiveSample is not null);
        var (voltSample, pressureSample) = (volts.ActiveSample!, pressure.ActiveSample!);
        _device.StopStreaming();

        // 1.5 to 3.5 V are 25 to 75 psi.
        Assert.InRange(voltSample.Value, 1.49, 3.51);
        Assert.InRange(pressureSample.Value, 24.7, 75.3);
        Assert.Equal("psi", pressureSample.ScaledUnit);
    }

    [Fact]
    public void Only_what_the_user_changed_is_remembered()
    {
        ConnectionManager.Instance.RegisterConnectedDevice(_device);
        var pressure = Input(19);

        Assert.Null(ConnectionManager.ChannelSettingsOf(pressure));

        pressure.IsScalingActive = false;

        var remembered = ConnectionManager.ChannelSettingsOf(pressure);
        Assert.NotNull(remembered);
        Assert.Equal(("Pump pressure", false), (remembered.Name, remembered.IsScalingActive));

        // As the board states it, so nothing is remembered. The settings are shared with the other tests.
        pressure.IsScalingActive = true;
        Assert.Null(ConnectionManager.ChannelSettingsOf(pressure));
    }

    [Fact]
    public void An_analog_output_has_the_name_of_the_board()
    {
        var output = new AnalogOutputViewModel(_device, 1, DeviceLabels.InPieces(_device), showDeviceLabel: false);

        Assert.Equal("AO1 Valve 2", output.Name);
    }
}
