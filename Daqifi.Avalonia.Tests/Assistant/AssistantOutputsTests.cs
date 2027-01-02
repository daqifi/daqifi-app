using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Assistant;
using Daqifi.Desktop.Channel;
using Xunit;

namespace Daqifi.Avalonia.Tests.Assistant;

/// <summary>INV-AI-4: what the assistant switched gets its level for the end. INV-AI-12: it has it when the board says so.</summary>
public sealed class AssistantOutputsTests : IDisposable
{
    private readonly TalkingBoard _device = new(digitalChannels: 2) { DeviceSerialNo = "SN-AI" };
    private readonly ManualClock _clock = new();
    private readonly List<string> _told = [];
    private readonly AssistantOutputs _outputs;
    private readonly DigitalChannel _pin;

    public AssistantOutputsTests()
    {
        _outputs = new AssistantOutputs(() => _clock, _told.AddRange);
        _pin = _device.AddDigitalChannel(0, "DIO0");
        _pin.IsOutput = true;
    }

    public void Dispose() => _device.Dispose();

    /// <summary>Lets the time go on until the boards answered, or had their time.</summary>
    private async Task<T> EndOf<T>(Task<T> task)
    {
        while (!task.IsCompleted)
        {
            await Eventually.True(() => task.IsCompleted || _clock.LiveTimers > 0);
            _clock.Advance(TimeSpan.FromMilliseconds(100));
            _clock.FireDueTimers();
            await Task.Yield();
        }

        return await task;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task The_end_gives_the_level_that_the_question_showed(bool after, bool isInStream)
    {
        _device.IsInStream = isInStream;
        Assert.True(_outputs.Set(_pin, isHigh: true, after));
        Assert.True(_pin.IsDigitalOn);

        var end = _outputs.ReleaseAsync();

        // At once, and not after an answer.
        Assert.Equal(after, _pin.IsDigitalOn);
        Assert.Empty(await EndOf(end));
        Assert.Empty(_told);
        Assert.False(_outputs.HasAny);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task INV_AI_12_A_level_that_the_board_did_not_confirm_is_possibly_still_on(bool isInStream)
    {
        _device.IsInStream = isInStream;
        _outputs.Set(_pin, isHigh: true, after: false, "DIO0 of Bench");
        _device.Take();
        _device.IsDead = true;
        // The step of the test that switched it off. The app calls the board connected, and the command does not fail.
        Assert.True(_outputs.Set(_pin, isHigh: false, after: false, "DIO0 of Bench"));
        Assert.False(await EndOf(_outputs.HasLevelAsync(_pin, isHigh: false, TimeSpan.FromSeconds(5))));

        Assert.Equal(["DIO0 of Bench (HIGH)"], await EndOf(_outputs.ReleaseAsync()));

        Assert.Equal(["DIO0 of Bench (HIGH)"], _told);
        Assert.True(_pin.IsLevelUnknown);
    }

    /// <summary>A pause of the WiFi: the board measured LOW before the output went HIGH, and the app gets that after it sent LOW.</summary>
    [Fact]
    public async Task INV_AI_12_A_level_from_before_the_command_confirms_nothing()
    {
        _device.IsInStream = true;
        _device.Late = TimeSpan.FromSeconds(6);
        _outputs.Set(_pin, isHigh: false, after: false);

        Assert.False(await EndOf(_outputs.HasLevelAsync(_pin, isHigh: false, TimeSpan.FromSeconds(5))));

        // Held back for a shorter time, the frames from after the command count.
        _device.Late = TimeSpan.FromSeconds(1.4);
        var start = _clock.GetTimestamp();
        Assert.True(await EndOf(_outputs.HasLevelAsync(_pin, isHigh: false, TimeSpan.FromSeconds(5))));
        Assert.InRange(_clock.GetElapsedTime(start).TotalSeconds, 1.5, 1.8);
    }

    [Fact]
    public async Task INV_AI_12_An_output_that_stays_HIGH_at_the_end_is_confirmed_again()
    {
        _outputs.Set(_pin, isHigh: true, after: true, "DIO0 of Bench");
        Assert.True(await EndOf(_outputs.HasLevelAsync(_pin, isHigh: true, TimeSpan.FromSeconds(5))));
        _device.IsDead = true;

        Assert.Equal(["DIO0 of Bench (HIGH not confirmed)"], await EndOf(_outputs.ReleaseAsync()));

        Assert.Equal(["DIO0 of Bench (HIGH not confirmed)"], _told);
        Assert.True(_pin.IsLevelUnknown);
    }

    [Fact]
    public async Task INV_AI_12_The_app_shows_unknown_at_once_when_the_board_is_silent_and_the_level_when_it_answers()
    {
        _outputs.Set(_pin, isHigh: true, after: false);
        _device.IsSilent = true;
        var end = _outputs.ReleaseAsync();
        Assert.True(_pin.IsLevelUnknown);

        Assert.Empty(await EndOf(end));

        Assert.False(_pin.IsLevelUnknown);
        Assert.False(_pin.IsDigitalOn);
    }

    [Fact]
    public async Task Two_ends_of_one_output_have_the_same_answer_and_the_person_hears_it_once()
    {
        _outputs.Set(_pin, isHigh: true, after: false);
        _device.Take();
        _device.IsDead = true;

        var stop = _outputs.ReleaseAsync();
        var test = _outputs.ReleaseAsync([_pin]);

        Assert.Equal(["DIO0 (HIGH)"], await EndOf(stop));
        Assert.Equal(["DIO0 (HIGH)"], await EndOf(test));
        Assert.Equal(["DIO0 (HIGH)"], _told);
    }

    [Fact]
    public async Task A_level_that_the_person_replaced_has_no_answer()
    {
        _outputs.Set(_pin, isHigh: true, after: false);
        var level = _outputs.HasLevelAsync(_pin, isHigh: true, TimeSpan.FromSeconds(5));
        _pin.IsDigitalOn = false;
        Assert.Null(await EndOf(level));

        // Back to the level of the step: the output had the other one in between.
        level = _outputs.HasLevelAsync(_pin, isHigh: false, TimeSpan.FromSeconds(5));
        _pin.IsDigitalOn = true;
        _pin.IsDigitalOn = false;
        Assert.Null(await EndOf(level));
    }

    [Fact]
    public async Task An_output_that_the_person_switched_since_then_stays()
    {
        _outputs.Set(_pin, isHigh: false, after: true);
        _pin.IsDigitalOn = true;
        _pin.IsDigitalOn = false;
        _outputs.Set(_pin, isHigh: true, after: true);
        _pin.IsDigitalOn = false; // the person

        Assert.Empty(await EndOf(_outputs.ReleaseAsync()));

        Assert.False(_pin.IsDigitalOn);
    }

    [Fact]
    public async Task An_output_that_fails_does_not_keep_the_next_one_on()
    {
        var next = _device.AddDigitalChannel(1, "DIO1");
        next.IsOutput = true;
        _outputs.Set(_pin, isHigh: true, after: false, "DIO0 of Bench");
        _outputs.Set(next, isHigh: true, after: false);
        _pin.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DigitalChannel.IsDigitalOn)) { throw new InvalidOperationException(); } };

        Assert.Equal(["DIO0 of Bench (HIGH)"], await EndOf(_outputs.ReleaseAsync()));

        Assert.False(next.IsDigitalOn);
    }

    [Fact]
    public async Task A_pin_that_is_an_input_now_stays_one()
    {
        _outputs.Set(_pin, isHigh: true, after: false);
        _pin.IsOutput = false;
        var sent = _device.Sent.Count;

        Assert.Empty(await EndOf(_outputs.ReleaseAsync()));

        Assert.Equal(sent, _device.Sent.Count);
    }
}
