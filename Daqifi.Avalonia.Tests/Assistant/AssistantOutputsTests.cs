using Daqifi.Avalonia.Tests.Channels;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Assistant;
using Daqifi.Desktop.Channel;
using Xunit;

namespace Daqifi.Avalonia.Tests.Assistant;

/// <summary>INV-AI-4: what the assistant switched gets its level for the end.</summary>
public sealed class AssistantOutputsTests : IDisposable
{
    private readonly CoreBackedBenchDevice _device = new(analogInputs: 1, digitalChannels: 2) { DeviceSerialNo = "SN-AI" };
    private readonly AssistantOutputs _outputs = new();
    private readonly DigitalChannel _pin;

    public AssistantOutputsTests()
    {
        _pin = _device.AddDigitalChannel(0, "DIO0");
        _pin.IsOutput = true;
    }

    public void Dispose() => _device.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_end_gives_the_level_that_the_question_showed(bool after)
    {
        Assert.True(_outputs.Set(_pin, isHigh: true, after));
        Assert.True(_pin.IsDigitalOn);

        Assert.Empty(_outputs.Release());

        Assert.Equal(after, _pin.IsDigitalOn);
        Assert.False(_outputs.HasAny);
    }

    [Fact]
    public void An_output_that_the_person_switched_since_then_stays()
    {
        _outputs.Set(_pin, isHigh: false, after: true);
        _pin.IsDigitalOn = true;
        _pin.IsDigitalOn = false;
        _outputs.Set(_pin, isHigh: true, after: true);
        _pin.IsDigitalOn = false; // the person

        _outputs.Release();

        Assert.False(_pin.IsDigitalOn);
    }

    [Fact]
    public void An_output_that_fails_does_not_keep_the_next_one_on()
    {
        var next = _device.AddDigitalChannel(1, "DIO1");
        next.IsOutput = true;
        _outputs.Set(_pin, isHigh: true, after: false, "DIO0 of Bench");
        _outputs.Set(next, isHigh: true, after: false);
        _pin.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DigitalChannel.IsDigitalOn)) { throw new InvalidOperationException(); } };

        Assert.Equal(["DIO0 of Bench (HIGH)"], _outputs.Release());

        Assert.False(next.IsDigitalOn);
    }

    [Fact]
    public void A_pin_that_is_an_input_now_stays_one()
    {
        _outputs.Set(_pin, isHigh: true, after: false);
        _pin.IsOutput = false;
        var sent = _device.Sent.Count;

        Assert.Empty(_outputs.Release());

        Assert.Equal(sent, _device.Sent.Count);
    }
}
