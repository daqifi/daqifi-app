using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Assistant;
using Daqifi.SignalLab;
using Xunit;

namespace Daqifi.Avalonia.Tests.Assistant;

/// <summary>INV-AI-12: a board that sends nothing ends the test, also while the app calls it connected.</summary>
public sealed class BoardSilenceTests
{
    private readonly ManualClock _clock = new();
    private readonly RecordingStreamingDevice _first = new("SN-1");
    private readonly RecordingStreamingDevice _second = new("SN-2");

    [Fact]
    public void INV_AI_12_One_silent_board_of_two_is_found()
    {
        var silence = new BoardSilence([_first, _second, _first], _clock);
        for (var i = 0; i < 49; i++) { Pass(); }
        Assert.Null(silence.Find());
        Pass();
        Assert.Same(_second, silence.Find());
        _second.ReceivedStreamFrameCount++;
        Assert.Null(silence.Find());

        void Pass()
        {
            _clock.Advance(TimeSpan.FromMilliseconds(100));
            _first.ReceivedStreamFrameCount++;
            _ = silence.Find();
        }
    }

    [Fact]
    public void INV_AI_12_A_board_that_is_late_at_the_end_is_found_without_a_wait()
    {
        (_first.StreamingFrequency, _second.StreamingFrequency) = (100, 100);
        var silence = new BoardSilence([_first, _second], _clock);
        _clock.Advance(TimeSpan.FromSeconds(0.9));
        Assert.False(silence.IsLate());
        _first.ReceivedStreamFrameCount++;
        _clock.Advance(TimeSpan.FromSeconds(0.2));
        Assert.True(silence.IsLate());
        _second.ReceivedStreamFrameCount++;
        Assert.False(silence.IsLate());
    }

    [Fact]
    public void The_start_of_a_test_needs_data_of_each_board()
    {
        var silence = new BoardSilence([_first, _second], _clock);
        var hasStart = silence.SentSinceNow();
        _first.ReceivedStreamFrameCount++;
        Assert.False(hasStart());
        _second.ReceivedStreamFrameCount++;
        Assert.True(hasStart());
    }

    /// <summary>10 samples a second. The other board of the recording can go on, so the length of the recording says nothing.</summary>
    [Theory]
    [InlineData(20, 20.0, true)]
    [InlineData(20, 19.0, true)]
    [InlineData(20, 9.5, false)]
    [InlineData(20, 18.0, false)]
    [InlineData(1, 1.0, true)]
    [InlineData(1, 0.5, false)]
    [InlineData(20, 0.0, false)]
    public void INV_AI_12_Each_input_has_to_be_as_long_as_the_test(double test, double recorded, bool isCovered)
    {
        var first = new DateTime(2027, 1, 1).Ticks;
        var ticks = Enumerable.Range(0, recorded > 0 ? (int)(recorded * 10) + 1 : 0).Select(i => first + i * TimeSpan.TicksPerSecond / 10).ToArray();
        Assert.Equal(isCovered, AssistantTools.IsCovered(new OneInput(ticks), new SignalKey("SN-1", "AI0"), test));
    }

    /// <summary>Over WiFi an output can switch more than a second after the command. A real board did it after 1.4 s.</summary>
    [Theory]
    [InlineData(5.01, 0.0, 6.41, true, 6.41)]
    [InlineData(0.25, 0.0, 0.31, true, 0.31)]  // a step in the first half second
    [InlineData(0.25, 0.0, 0.0, true, null)]   // the output had the level from the first frame on
    [InlineData(5.01, 4.9, 4.9, true, null)]   // something else switched it right before
    [InlineData(5.01, null, 6.41, true, null)] // no frame before the command, so nobody knows if it changed
    [InlineData(5.01, 0.0, null, true, null)]
    [InlineData(5.01, 0.0, 6.41, false, null)]
    public void A_step_has_the_time_of_the_recording_at_which_its_output_got_the_level(double sent, double? before, double? since, bool isConfirmed, double? seen)
    {
        var origin = new DateTime(2027, 1, 2);
        var step = new SwitchedOutput("DIO0", OutputLevel.High, sent, isConfirmed);

        var timed = AssistantTools.WithTime(step, At(before), At(since), origin.Ticks);

        Assert.Equal(step with { SeenAtSeconds = seen }, timed);

        DateTime? At(double? seconds) => seconds is { } value ? origin.AddSeconds(value) : null;
    }

    private sealed class OneInput(long[] ticks) : IRecording
    {
        public Guid? Id => null;

        public RecordedSamples? Read(SignalKey signal, long fromTicks, long toTicks, int most, CancellationToken cancellationToken)
        {
            var part = ticks.Where(t => t >= fromTicks && t <= toTicks).ToArray();
            return new RecordedSamples(new double[Math.Min(most, part.Length)], [.. part.Take(most)], part.Length > most);
        }

        public bool ReadAll(SignalKey signal, long fromTicks, long toTicks, Action<RecordedSamples> take, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
