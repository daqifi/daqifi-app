using Daqifi.Core.Channel;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// What a change of a digital pin sends to the board, in order. <see cref="PwmFrequencyFloorTests"/>
/// covers the frequency floor, and <see cref="ParkedChannelChangeTests"/> a command that waits.
/// </summary>
public sealed class DigitalOutputsTests : IDisposable
{
    private readonly CoreBackedBenchDevice _device = new(analogInputs: 1, digitalChannels: 2);

    public void Dispose() => _device.Dispose();

    /// <summary>
    /// The order is Core's rule: duty cycle, frequency, enable. Core leaves the frequency out when it
    /// already sent the same one since the connect.
    /// </summary>
    [Fact]
    public void A_PWM_enable_sends_the_duty_cycle_and_the_frequency_first()
    {
        var pin = _device.AddDigitalChannel(0, "DIO0");
        pin.PwmDutyCyclePercent = 25;

        Assert.Equal(
            ["PWM:CHannel:DUTY 0,25", "PWM:CHannel:FREQuency 0,1000", "PWM:CHannel:ENable 0,1"],
            SentBy(() => _device.SetChannelPwmEnabled(pin, true)));
        Assert.Equal(["PWM:CHannel:ENable 0,0"], SentBy(() => _device.SetChannelPwmEnabled(pin, false)));
        Assert.Equal(
            ["PWM:CHannel:DUTY 0,25", "PWM:CHannel:ENable 0,1"],
            SentBy(() => _device.SetChannelPwmEnabled(pin, true)));
    }

    /// <summary>The text box must go back to the value in use, also when that value did not change.</summary>
    [Fact]
    public void A_frequency_is_sent_when_it_changes_and_announced_each_time()
    {
        var announced = 0;
        _device.PropertyChanged += (_, e) => announced += e.PropertyName == nameof(_device.PwmFrequencyHz) ? 1 : 0;
        Assert.Equal(1000, _device.PwmFrequencyHz);

        Assert.Equal(["PWM:CHannel:FREQuency 0,2000"], SentBy(() => _device.PwmFrequencyHz = 2000));
        Assert.Empty(SentBy(() => _device.PwmFrequencyHz = 2000));
        Assert.Equal(2, announced);

        _device.PwmFrequencyHz = int.MaxValue;
        Assert.Equal(Daqifi.Core.Device.DaqifiStreamingDevice.MaximumPwmFrequencyHz, _device.PwmFrequencyHz);
    }

    [Fact]
    public void A_level_a_direction_and_a_live_duty_cycle_each_send_one_command()
    {
        var pin = _device.AddDigitalChannel(0, "DIO0");

        Assert.Equal(["DIO:PORt:DIRection 0,1"], SentBy(() => _device.SetChannelDirection(pin, ChannelDirection.Output)));
        Assert.Equal(["DIO:PORt:STATe 0,1"], SentBy(() => _device.SetChannelOutputValue(pin, 0.5)));
        Assert.Equal(["DIO:PORt:STATe 0,0"], SentBy(() => _device.SetChannelOutputValue(pin, 0.4)));
        Assert.Equal(["PWM:CHannel:DUTY 0,30"], SentBy(() => _device.SetChannelPwmDutyCycle(pin, 30)));
    }

    [Fact]
    public void An_analog_input_sends_nothing()
    {
        var input = _device.AddAnalogInput(0, "AI0");

        Assert.Empty(SentBy(() =>
        {
            _device.SetChannelDirection(input, ChannelDirection.Output);
            _device.SetChannelOutputValue(input, 1);
            _device.SetChannelPwmEnabled(input, true);
            _device.SetChannelPwmDutyCycle(input, 30);
        }));
    }

    private IEnumerable<string> SentBy(Action change)
    {
        var before = _device.Sent.Count;
        change();
        return _device.Sent.Skip(before);
    }
}
