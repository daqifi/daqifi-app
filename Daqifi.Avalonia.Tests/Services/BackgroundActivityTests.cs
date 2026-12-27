using Daqifi.Avalonia.Services;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>
/// #1018: the Android notification said only "Connected to 1 device", also during a recording.
/// These tests pin the words it now shows for each state, and the once-a-second update limit.
/// </summary>
public class BackgroundActivityTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 11, 16, 33, 0, TimeSpan.Zero);

    [Fact]
    public void A_recording_says_recording_with_the_device_channels_and_rate()
    {
        var activity = new BackgroundActivity(BackgroundActivityKind.Recording, "Nyquist 1", 8, 100, Start, 1);

        Assert.Equal("Recording from Nyquist 1", activity.Title);
        Assert.Equal("8 channels at 100 Hz · saved in this app", activity.Text);
        Assert.Equal("Stop recording", activity.StopLabel);
        Assert.True(activity.IsRunning);
    }

    /// <summary>
    /// #1144 review: Stop in the notification stops the stream. For a recording that REC started
    /// during a stream it says so, as the app's stream button does; the recording is still named.
    /// </summary>
    [Fact]
    public void A_recording_that_REC_started_during_a_stream_offers_Stop_streaming()
    {
        var activity = new BackgroundActivity(BackgroundActivityKind.Recording, "Nyquist 1", 8, 100, Start, 1)
        {
            RecordingStartedDuringStream = true,
        };

        Assert.Equal("Recording from Nyquist 1", activity.Title);
        Assert.Equal("Stop streaming", activity.StopLabel);
        Assert.NotEqual(activity, activity with { RecordingStartedDuringStream = false });
    }

    [Fact]
    public void A_stream_says_streaming()
    {
        var activity = new BackgroundActivity(BackgroundActivityKind.Streaming, "Nyquist 1", 1, 1000, Start, 1);

        Assert.Equal("Streaming from Nyquist 1", activity.Title);
        Assert.Equal("1 channel at 1000 Hz", activity.Text);
        Assert.Equal("Stop streaming", activity.StopLabel);
        Assert.True(activity.IsRunning);
    }

    [Fact]
    public void A_log_to_the_sd_card_says_where_the_data_goes()
    {
        var activity = new BackgroundActivity(BackgroundActivityKind.LoggingToDevice, "Nyquist 1", 4, 10, Start, 1);

        Assert.Equal("Logging to the SD card on Nyquist 1", activity.Title);
        Assert.Equal("4 channels at 10 Hz", activity.Text);
        Assert.Equal("Stop logging", activity.StopLabel);
        Assert.True(activity.IsRunning);
    }

    [Fact]
    public void A_connection_names_the_device_and_has_no_stop()
    {
        var activity = new BackgroundActivity(BackgroundActivityKind.Connected, "Nyquist 1", 0, 0, Start, 1);

        Assert.Equal("Connected to Nyquist 1", activity.Title);
        Assert.Equal("Not streaming. Tap to open DAQiFi.", activity.Text);
        Assert.Equal("", activity.StopLabel);
        Assert.False(activity.IsRunning);
    }

    [Fact]
    public void A_device_with_no_name_yet_is_the_device()
    {
        var activity = new BackgroundActivity(BackgroundActivityKind.Streaming, " ", 2, 100, Start, 1);

        Assert.Equal("Streaming from the device", activity.Title);
    }

    [Fact]
    public void Nothing_connected_is_not_running()
    {
        Assert.False(BackgroundActivity.None.IsRunning);
        Assert.Equal("", BackgroundActivity.None.StopLabel);
    }

    [Fact]
    public void The_throttle_lets_the_first_update_out_at_once()
    {
        var throttle = new UpdateThrottle(TimeSpan.FromSeconds(1));

        Assert.Equal(TimeSpan.Zero, throttle.DelayAt(Start));
    }

    [Fact]
    public void The_throttle_holds_the_next_update_to_one_a_second()
    {
        var throttle = new UpdateThrottle(TimeSpan.FromSeconds(1));
        throttle.MarkSent(Start);

        Assert.Equal(TimeSpan.FromMilliseconds(700), throttle.DelayAt(Start.AddMilliseconds(300)));
        Assert.Equal(TimeSpan.Zero, throttle.DelayAt(Start.AddSeconds(1)));
        Assert.Equal(TimeSpan.Zero, throttle.DelayAt(Start.AddSeconds(5)));
    }

    /// <summary>
    /// The user, or the network, can set the phone's clock back. The next update then waited until
    /// the clock reached the time of the last one again, and the notification kept its old text.
    /// </summary>
    [Fact]
    public void The_throttle_does_not_wait_for_a_clock_that_went_back()
    {
        var throttle = new UpdateThrottle(TimeSpan.FromSeconds(1));
        throttle.MarkSent(Start);

        Assert.Equal(TimeSpan.Zero, throttle.DelayAt(Start.AddHours(-1)));
    }

    [Fact]
    public void The_throttle_after_a_reset_lets_the_next_update_out_at_once()
    {
        var throttle = new UpdateThrottle(TimeSpan.FromSeconds(1));
        throttle.MarkSent(Start);

        throttle.Reset();

        Assert.Equal(TimeSpan.Zero, throttle.DelayAt(Start.AddMilliseconds(10)));
    }
}
