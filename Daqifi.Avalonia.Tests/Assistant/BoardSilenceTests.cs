using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Assistant;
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
    public void The_end_of_a_test_needs_data_of_each_board()
    {
        var silence = new BoardSilence([_first, _second], _clock);
        var hasEnd = silence.SentSinceNow();
        _first.ReceivedStreamFrameCount++;
        Assert.False(hasEnd());
        _second.ReceivedStreamFrameCount++;
        Assert.True(hasEnd());
    }

    [Theory]
    [InlineData(1, 0.74)]
    [InlineData(20, 18.8)]
    [InlineData(3600, 3563)]
    public void INV_AI_12_A_recording_has_to_be_as_long_as_its_test(double test, double shortest) =>
        Assert.Equal(shortest, AssistantTools.ShortestFor(test), 2);
}
