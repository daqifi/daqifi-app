using Daqifi.Core.Communication.Producers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Firmware 3.10.0 refuses <c>SYSTem:REboot</c> while the device streams. The app sent the reboot
/// first and the stop after it, so the device did not restart, and it left the list with no message.
/// </summary>
public sealed class RebootStopsTheStreamTests : IDisposable
{
    private static readonly string Stop = ScpiMessageProducer.StopStreaming.Data;
    private static readonly string Reboot = ScpiMessageProducer.RebootDevice.Data;

    private readonly CoreBackedBenchDevice _device = new(analogInputs: 1, answersErrorQueue: true);

    public void Dispose() => _device.Dispose();

    [Fact]
    public async Task A_reboot_of_a_streaming_device_sends_the_stop_first()
    {
        _device.Core.StartStreaming();
        _device.IsStreaming = true;

        await _device.RebootAsync();

        Assert.Equal([Stop, Reboot], _device.Sent.Where(command => command == Stop || command == Reboot));
        Assert.False(_device.IsStreaming);
    }

    /// <summary>A device that does not stream gets the reboot alone, as before.</summary>
    [Fact]
    public async Task A_reboot_of_an_idle_device_sends_no_stop()
    {
        await _device.RebootAsync();

        Assert.Equal([Reboot], _device.Sent.Where(command => command == Stop || command == Reboot));
    }
}
