using Daqifi.Core.Communication.Producers;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The button of the board puts it in standby, and over USB it stays connected. It refuses each
/// start until it gets a power-on. Only the phone sent one, so on the computer STOP and START, which
/// the Live Graph tells the user to do, never helped.
/// </summary>
public sealed class StartWakesTheBoardTests
{
    private static readonly string PowerOn = ScpiMessageProducer.TurnDeviceOn.Data;

    [Fact]
    public void Each_stream_start_sends_the_power_on_first()
    {
        // Not usb: over USB, Core asks about the SD card in the connect, which this device does not have.
        using var device = new CoreBackedBenchDevice(analogInputs: 1);

        device.InitializeStreaming();
        device.StopStreaming();
        device.InitializeStreaming();

        Assert.Equal([PowerOn, "start", PowerOn, "start"], PowerOnsAndStarts(device));
    }

    [Fact]
    public void A_log_on_the_SD_card_sends_the_power_on_first()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1, usb: true, answersErrorQueue: true);
        device.AddChannel(device.AddAnalogInput(0, "AI0"));
        device.SwitchMode(DeviceMode.LogToDevice);

        device.StartSdCardLogging();

        Assert.Equal([PowerOn, "start"], PowerOnsAndStarts(device));
    }

    private IEnumerable<string> PowerOnsAndStarts(CoreBackedBenchDevice device) => device.Sent
        .Select(command => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal) ? "start" : command)
        .Where(command => command == PowerOn || command == "start");
}
