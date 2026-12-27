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
    public void A_level_a_change_to_input_and_a_live_duty_cycle_each_send_one_command()
    {
        var pin = _device.AddDigitalChannel(0, "DIO0");

        Assert.Equal(["DIO:PORt:DIRection 0,0"], SentBy(() => _device.SetChannelDirection(pin, ChannelDirection.Input)));
        Assert.Equal(["DIO:PORt:STATe 0,1"], SentBy(() => _device.SetChannelOutputValue(pin, 0.5)));
        Assert.Equal(["DIO:PORt:STATe 0,0"], SentBy(() => _device.SetChannelOutputValue(pin, 0.4)));
        Assert.Equal(["PWM:CHannel:DUTY 0,30"], SentBy(() => _device.SetChannelPwmDutyCycle(pin, 30)));
    }

    /// <summary>
    /// The board keeps the level of a pin while the pin is an input, also when the app disconnects.
    /// After the next connect the app shows LOW, so the change to output must not drive the old HIGH.
    /// </summary>
    [Fact]
    public void A_pin_that_becomes_an_output_after_a_new_connect_has_the_level_that_the_app_shows()
    {
        var pin = _device.AddDigitalChannel(1, "DIO1");
        pin.IsOutput = true;
        pin.IsDigitalOn = true;
        pin.IsOutput = false;

        using var nextConnection = new CoreBackedBenchDevice(analogInputs: 1, digitalChannels: 2);
        var samePin = nextConnection.AddDigitalChannel(1, "DIO1");
        samePin.IsOutput = true;

        Assert.True(samePin.IsOutput);
        Assert.False(samePin.IsDigitalOn);
        Assert.Equal(["LOW"], LevelsDriven(_device.Sent, nextConnection.Sent, pin: 1));
    }

    /// <summary>The level goes first: the other order drives the old level for a moment.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_change_to_output_sends_the_level_that_the_app_shows_before_the_direction(bool high)
    {
        var pin = _device.AddDigitalChannel(0, "DIO0");
        pin.IsOutput = true;
        pin.IsDigitalOn = high;
        pin.IsOutput = false;

        Assert.Equal(
            [$"DIO:PORt:STATe 0,{(high ? 1 : 0)}", "DIO:PORt:DIRection 0,1"],
            SentBy(() => pin.IsOutput = true));
        Assert.Equal(high, pin.IsDigitalOn);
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

    /// <summary>
    /// The levels that the board drives during the last connection, by the rules of its firmware:
    /// it stores a level also for an input, keeps it between connections, and drives it as soon as
    /// the pin is an output.
    /// </summary>
    private static string[] LevelsDriven(IEnumerable<string> earlier, IEnumerable<string> last, int pin)
    {
        var (high, output) = (false, false);

        string[] Take(IEnumerable<string> commands) =>
        [
            .. commands.Where(command =>
            {
                var isLevel = command.StartsWith($"DIO:PORt:STATe {pin},", StringComparison.Ordinal);
                var isDirection = command.StartsWith($"DIO:PORt:DIRection {pin},", StringComparison.Ordinal);
                high = isLevel ? command.EndsWith('1') : high;
                output = isDirection ? command.EndsWith('1') : output;
                return output && (isLevel || isDirection);
            }).Select(_ => high ? "HIGH" : "LOW"),
        ];

        Take(earlier);
        return Take(last);
    }

    private IEnumerable<string> SentBy(Action change)
    {
        var before = _device.Sent.Count;
        change();
        return _device.Sent.Skip(before);
    }
}
