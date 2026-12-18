using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #358: the mobile shell's silent-stream watchdog. A device that stops delivering samples
/// while its socket stays open must be declared dead after 8 s of silence, so the user is not
/// left staring at "Streaming 16 channel(s) @ 100 Hz" over a frozen plot.
/// </summary>
/// <remarks>
/// Everything below the view-model is real: the app's device wrapper over a real Core
/// <c>DaqifiStreamingDevice</c>, a transport that accepts writes and never answers (which is
/// exactly what a silent device looks like from the app's side), and channels populated by Core's
/// own status handling. The render timer and the clock are the pieces replaced — the tests call
/// <see cref="MobileShellViewModel.PollActiveSamples"/> directly, and move a manual
/// <see cref="MobileShellViewModel.WatchdogClock"/> by one simulated tick before each poll.
/// <para>
/// In the <c>ConnectionManager</c> singleton collection because the shell's adopt step registers
/// the device with <c>ConnectionManager.Instance</c>, and its teardown unregisters it.
/// </para>
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellSilentStreamWatchdogTests : IDisposable
{
    /// <summary>
    /// The 8 s watchdog window in polls of the render timer's normal 50 ms tick
    /// (<see cref="Tick"/>).
    /// </summary>
    private const int WatchdogPolls = 160;

    /// <summary>The render timer's tick in the foreground.</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(50);

    private const int AnalogPorts = 16;

    private readonly CapturingTransport _transport = new();
    private readonly CoreStreamingDevice _core;
    private readonly ShellTestDevice _device;
    private readonly MobileShellViewModel _shell = new();
    private readonly ManualClock _clock = new();

    public MobileShellSilentStreamWatchdogTests()
    {
        _shell.WatchdogClock = _clock;
        // No dispatcher runs in the test project. Run the backstop timer's posted job inline.
        _shell.PostToUiThread = action => action();
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.PopulateChannelsFromStatus(Status(enabledMask: null));

        _device = new ShellTestDevice("Watchdog test device");
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);

        _device.AdoptInto(_shell);
        Assert.True(_shell.IsConnected);
        Assert.Equal(AnalogPorts, _shell.Channels.Count);
    }

    public void Dispose()
    {
        _shell.Dispose();
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
    }

    [Fact]
    public void A_stream_that_delivers_nothing_is_declared_dead_once_the_window_elapses()
    {
        StartStreaming();

        Poll(WatchdogPolls - 1);
        Assert.True(_shell.IsStreaming, "The watchdog tripped before its window had elapsed.");

        Poll(1);

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsConnected);
        Assert.StartsWith("Lost connection to", _shell.Status, StringComparison.Ordinal);
        Assert.EndsWith(". Tap Scan to reconnect.", _shell.Status, StringComparison.Ordinal);
    }

    [Fact]
    public void A_stream_that_keeps_delivering_is_never_declared_dead()
    {
        StartStreaming();
        var channel = ActiveAnalogChannels().First();

        for (var i = 0; i < WatchdogPolls * 3; i++)
        {
            channel.ActiveSample = new DataSample { Value = i, TimestampTicks = i + 1 };
            Poll(1);
        }

        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.IsConnected);
        Assert.True(_shell.TotalSamples > 0);
    }

    /// <summary>
    /// Issue #1152: before the watchdog drops the connection, the status line says that no data
    /// arrives, with the desktop's rule and words, and the run status comes back with the data.
    /// Issue #1183: the status line is amber while it says the warning, and grey again after.
    /// </summary>
    [Fact]
    public void A_stream_that_stops_shows_the_no_data_warning_before_the_trip_and_clears_when_data_resumes()
    {
        StartStreaming();
        Assert.Equal(TimeSpan.FromSeconds(5), Daqifi.Desktop.Device.StreamStallWatch.WarnAfter(_device.StreamingFrequency));
        var channel = ActiveAnalogChannels().First();
        channel.ActiveSample = new DataSample { Value = 1, TimestampTicks = 1 };
        Poll(1);
        var running = _shell.Status;
        Assert.StartsWith("Streaming", running, StringComparison.Ordinal);

        Poll(98);   // 4.95 s after the sample
        Assert.Equal(running, _shell.Status);
        Assert.False(_shell.StatusIsStallWarning);

        Poll(1);    // 5 s
        Assert.True(_shell.IsStreaming);
        // Without the device name, which the device bar shows (review of PR #1191).
        Assert.StartsWith("No data for ", _shell.Status, StringComparison.Ordinal);
        Assert.EndsWith(" for 5 s. Check the WiFi connection.", _shell.Status, StringComparison.Ordinal);
        // The plot's badge carries it too, for landscape, where the status line is hidden.
        Assert.Equal(_shell.Status, _shell.StallWarning);
        Assert.True(_shell.StatusIsStallWarning);

        channel.ActiveSample = new DataSample { Value = 2, TimestampTicks = 2 };
        Poll(1);
        Assert.Equal(running, _shell.Status);
        Assert.Equal("", _shell.StallWarning);
        Assert.False(_shell.StatusIsStallWarning);
        Assert.True(_shell.IsConnected);
    }

    /// <summary>
    /// Issue #1183: a profile can set 1 or 2 Hz, where the no-data warning comes after 20 or 10 s.
    /// The phone dropped the connection after 8 s, so the user was never warned. Now the warning
    /// shows first, and the drop comes at the window for the rate.
    /// </summary>
    [Theory]
    [InlineData(1, 20, 23)]
    [InlineData(2, 10, 13)]
    public void At_a_low_rate_the_no_data_warning_shows_before_the_connection_is_dropped(int rateHz, int warnS, int dropS)
    {
        // As a profile does: the device rate changes while no stream runs, and the start asks for it.
        _device.StreamingFrequency = rateHz;
        StartStreaming();
        Assert.Equal(rateHz, _device.StreamingFrequency);
        var channel = ActiveAnalogChannels().First();
        channel.ActiveSample = new DataSample { Value = 1, TimestampTicks = 1 };
        Poll(1);

        Poll(warnS - 1, TimeSpan.FromSeconds(1));
        Assert.Equal("", _shell.StallWarning);
        Poll(1, TimeSpan.FromSeconds(1));
        Assert.True(_shell.IsConnected, $"Dropped before the warning at {rateHz} Hz ({_shell.Status}).");
        Assert.EndsWith($" for {warnS} s. Check the WiFi connection.", _shell.StallWarning, StringComparison.Ordinal);

        Poll(dropS - warnS - 1, TimeSpan.FromSeconds(1));
        Assert.True(_shell.IsConnected, $"Dropped before {dropS} s at {rateHz} Hz ({_shell.Status}).");
        Poll(1, TimeSpan.FromSeconds(1));
        Assert.False(_shell.IsConnected);
        Assert.StartsWith("Lost connection to", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>
    /// #540 review: a scale expression with no valid result for any input (<c>x / 0</c>, or
    /// <c>Sqrt(x)</c> on a negative input) makes the channel drop every sample. The device is still
    /// sending data, so the watchdog must still see it arrive. It used to count only the samples
    /// the channel published to the loggers, saw none, and dropped a healthy connection after the
    /// window. The dropped samples must still never reach a logger.
    /// </summary>
    [Fact]
    public void A_stream_whose_every_sample_the_scale_expression_rejects_is_not_declared_dead()
    {
        StartStreaming();
        var channel = (AbstractChannel)ActiveAnalogChannels().First();
        channel.ScaleExpression = "x / 0";
        channel.IsScalingActive = true;
        Assert.True(channel.HasValidExpression, "Arrangement: the expression was not accepted.");
        var logged = new List<double>();
        channel.OnChannelUpdated += (_, sample) => logged.Add(sample.Value);

        const int samples = WatchdogPolls * 3;
        for (var i = 0; i < samples; i++)
        {
            channel.ActiveSample = new DataSample { Value = i + 1, TimestampTicks = i + 1 };
            Poll(1);
        }

        Assert.True(_shell.IsConnected, $"A device that kept sending data was disconnected ({_shell.Status}).");
        Assert.True(_shell.IsStreaming);
        Assert.Equal(samples, _shell.TotalSamples);
        Assert.Equal(samples, channel.RejectedScaleResultCount);
        Assert.Empty(logged);
    }

    /// <summary>
    /// The defect. A status frame arriving mid-stream carries the device's own enabled mask, and
    /// Core 1.8.0 resyncs every analog channel's <c>IsEnabled</c> from it IN PLACE — so the app's
    /// wrappers, which read <c>IsActive</c> straight through to Core, all report inactive. The
    /// shell's poll used to count zero monitored channels, take the "nothing to monitor" branch,
    /// and reset the silence counter on every tick: the watchdog was disarmed for the rest of the
    /// session while the screen still read "Streaming 16 channel(s)".
    /// </summary>
    /// <remarks>
    /// Driven through <c>PopulateChannelsFromStatus</c>, which is what Core's status handler calls
    /// for every status frame; a capturing transport cannot deliver a frame of its own.
    /// </remarks>
    [Fact]
    public void A_status_frame_that_clears_the_enabled_mask_mid_stream_does_not_disarm_the_watchdog()
    {
        StartStreaming();

        _core.PopulateChannelsFromStatus(Status(enabledMask: [0x00, 0x00]));

        // Guard the arrangement: if Core ever stops resyncing IsEnabled from the mask, this test
        // would pass without exercising the path it exists for.
        Assert.Empty(ActiveAnalogChannels());

        AssertStreamStoppedForNoEnabledChannels();
    }

    /// <summary>
    /// The app's side cannot reach that state any more. Up to Core 1.10.0 a channel could be
    /// deactivated under a running stream: the firmware refused the command, but the app recorded
    /// it, so samples could land on the wrong channel. Core 2.0 refuses the change while streaming,
    /// as the firmware does, so the channels stay on and the stream keeps running. Every channel
    /// going inactive mid-stream is now only a status frame's doing (the test above, and the
    /// tests below, which reach it that way).
    /// </summary>
    [Fact]
    public void Deactivating_channels_mid_stream_is_refused_and_the_stream_keeps_running()
    {
        StartStreaming();

        foreach (var channel in ActiveAnalogChannels())
        {
            _device.RemoveChannel(channel);
        }

        Assert.Equal(AnalogPorts, ActiveAnalogChannels().Count);
        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.IsConnected);
    }

    /// <summary>
    /// Silence banked while nothing was enabled is explained silence, and must not count toward
    /// declaring the transport dead once a channel comes back. Without this, a channel re-enabled
    /// late in the window tore the connection down on the very next poll, before the device had
    /// had a chance to send a single sample for it.
    /// </summary>
    [Fact]
    public void Silence_banked_with_no_channels_enabled_does_not_drop_the_connection_when_one_comes_back()
    {
        StartStreaming();
        _core.PopulateChannelsFromStatus(Status(enabledMask: NoneEnabled));
        Assert.Empty(ActiveAnalogChannels());

        Poll(WatchdogPolls - 1);
        _core.PopulateChannelsFromStatus(Status(enabledMask: FirstEnabled));
        Poll(1);

        Assert.True(_shell.IsConnected, "Silence banked while nothing was enabled dropped the connection.");
        Assert.True(_shell.IsStreaming);

        // The re-enabled channel still gets a full window of its own, and a device that really is
        // silent for all of it is still dropped.
        Poll(WatchdogPolls - 2);
        Assert.True(_shell.IsConnected, "The watchdog tripped before the re-enabled channel's window had elapsed.");
        Poll(1);
        Assert.False(_shell.IsConnected);
        Assert.StartsWith("Lost connection to", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>
    /// After the no-channels trip stops the stream, the user can pick channels and start again on
    /// the same connection, and gets a live, fully armed stream.
    /// </summary>
    [Fact]
    public void Streaming_restarts_cleanly_after_the_no_channels_trip()
    {
        StartStreaming();
        _core.PopulateChannelsFromStatus(Status(enabledMask: NoneEnabled));

        AssertStreamStoppedForNoEnabledChannels();

        // The device has nothing enabled now, and the picker says so (#838): Start streams the
        // active set and no longer re-enables a selection of its own. The user picks again.
        // (The connect default turned every input on; the status frame above turned them off.)
        Assert.All(_shell.Channels, toggle => Assert.False(toggle.IsSelected));
        _shell.SelectAllChannelsCommand.Execute(null);
        StartStreaming();
        Assert.StartsWith($"Streaming {AnalogPorts} channels @", _shell.Status, StringComparison.Ordinal);

        Poll(WatchdogPolls);
        Assert.False(_shell.IsConnected, "The restarted stream's watchdog was not re-armed.");
    }

    /// <summary>
    /// Issue #601, the first hole. The watchdog counted render polls, and 160 polls is 8 s only at
    /// the full 50 ms tick. A dispatcher timer does not make up the ticks that it misses while the UI
    /// thread is busy. At one poll per second the window was 160 s, so a stream that delivered
    /// nothing for 45 s still read "Streaming". The window is time, so it must close at 8 s however
    /// few polls ran in it.
    /// </summary>
    [Fact]
    public void A_silent_stream_is_declared_dead_after_eight_seconds_even_when_polls_are_one_second_apart()
    {
        var slowTick = TimeSpan.FromSeconds(1);
        StartStreaming();

        Poll(7, slowTick);
        Assert.True(_shell.IsStreaming, "The watchdog tripped before 8 s had elapsed.");

        Poll(1, slowTick);

        Assert.False(_shell.IsStreaming, "No sample for 8 s, and the stream still reads as live.");
        Assert.False(_shell.IsConnected);
        Assert.StartsWith("Lost connection to", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #601, the third hole. The watchdog ran only when the view's render timer called the
    /// poll. If that timer stops, nothing judged the stream. The view-model's own backstop timer
    /// must run the poll and trip the watchdog with no render poll at all.
    /// </summary>
    [Fact]
    public void A_silent_stream_is_declared_dead_when_the_render_timer_stops_polling()
    {
        StartStreaming();

        for (var second = 1; second < 8; second++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            _clock.FireTimers();
        }
        Assert.True(_shell.IsStreaming, "The backstop tripped the watchdog before 8 s had elapsed.");

        _clock.Advance(TimeSpan.FromSeconds(1));
        _clock.FireTimers();

        Assert.False(_shell.IsStreaming, "With no render poll, a silent stream was never judged.");
        Assert.False(_shell.IsConnected);
        Assert.StartsWith("Lost connection to", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>
    /// The backstop lives exactly as long as the stream: one timer while streaming, none after a
    /// stop, and a restart does not leave the previous one running.
    /// </summary>
    [Fact]
    public void The_backstop_timer_lives_only_as_long_as_the_stream()
    {
        StartStreaming();
        Assert.Equal(1, _clock.LiveTimers);

        _shell.StreamToggleCommand.Execute(null);   // stop
        Assert.False(_shell.IsStreaming);
        Assert.Equal(0, _clock.LiveTimers);

        StartStreaming();
        Assert.Equal(1, _clock.LiveTimers);
    }

    /// <summary>
    /// The backstop posts its check to the UI thread, so a check can still be queued when the user
    /// stops the stream. It must do nothing when it finally runs, however much silence is behind it.
    /// </summary>
    [Fact]
    public void A_backstop_check_queued_before_a_stop_does_nothing_after_it()
    {
        var queued = new List<Action>();
        _shell.PostToUiThread = queued.Add;
        StartStreaming();
        _clock.Advance(TimeSpan.FromSeconds(1));
        _clock.FireTimers();
        Assert.Single(queued);

        _shell.StreamToggleCommand.Execute(null);   // stop
        _clock.Advance(TimeSpan.FromSeconds(30));
        queued.ForEach(check => check());

        Assert.False(_shell.IsStreaming);
        Assert.True(_shell.IsConnected, $"A check queued by a stopped stream dropped the connection ({_shell.Status}).");
        Assert.Equal("Streaming stopped.", _shell.Status);
    }

    /// <summary>
    /// The same queued check, run after the user has started streaming again: it belongs to the old
    /// stream, whose silence must not count against the new one.
    /// </summary>
    [Fact]
    public void A_backstop_check_queued_by_the_previous_stream_does_not_trip_the_restarted_one()
    {
        var queued = new List<Action>();
        _shell.PostToUiThread = queued.Add;
        StartStreaming();
        _clock.Advance(TimeSpan.FromSeconds(7));
        _clock.FireTimers();
        Assert.Single(queued);

        _shell.StreamToggleCommand.Execute(null);   // stop
        _clock.Advance(TimeSpan.FromSeconds(30));
        StartStreaming();
        queued.ForEach(check => check());

        Assert.True(_shell.IsStreaming, $"The old stream's check tripped the restarted one ({_shell.Status}).");
        Assert.True(_shell.IsConnected);

        // And the restarted stream still has a full window of its own.
        Poll(WatchdogPolls - 1);
        Assert.True(_shell.IsStreaming);
        Poll(1);
        Assert.False(_shell.IsConnected);
    }

    /// <summary>
    /// While the render timer polls normally, the backstop must not judge the stream on its own.
    /// </summary>
    [Fact]
    public void The_backstop_does_not_trip_a_stream_that_the_render_timer_polls_and_that_delivers()
    {
        StartStreaming();
        var channel = ActiveAnalogChannels().First();

        for (var i = 0; i < WatchdogPolls * 3; i++)
        {
            channel.ActiveSample = new DataSample { Value = i, TimestampTicks = i + 1 };
            Poll(1);
            if (i % 20 == 0) { _clock.FireTimers(); }
        }

        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.IsConnected);
    }

    /// <summary>
    /// Review on #604: silence is measured from when the last sample arrived, not from the poll
    /// that first saw it. A sample arrives 1 s after the start, then the UI thread stalls and no
    /// poll runs for 9 s; the backstop timer still ticks, but the polls it posts wait. The poll
    /// that finally runs must find 9 s of silence and trip, not restart the window at its own time.
    /// </summary>
    [Fact]
    public void A_late_poll_measures_silence_from_when_the_last_sample_arrived()
    {
        StartStreaming();
        var channel = ActiveAnalogChannels().First();

        _clock.Advance(TimeSpan.FromSeconds(1));
        channel.ActiveSample = new DataSample { Value = 1, TimestampTicks = 1 };
        var stalled = new List<Action>();
        _shell.PostToUiThread = stalled.Add;
        for (var second = 0; second < 9; second++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            _clock.FireTimers();
        }
        Assert.NotEmpty(stalled);
        _shell.PostToUiThread = action => action();
        Poll(1, TimeSpan.Zero);

        Assert.Equal(1, _shell.TotalSamples);
        Assert.False(_shell.IsStreaming, "A sample 9 s old kept the stream live because the poll that saw it ran late.");
        Assert.StartsWith("Lost connection to", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #981, the defect. iOS suspended the app for 30 s while it streamed: no thread ran, and
    /// the socket stayed open with the samples waiting in it. On return the first poll dropped the
    /// good connection, and the recording stopped. The stream must go on, and the samples that
    /// waited must be counted.
    /// </summary>
    [Fact]
    public void A_good_stream_goes_on_after_the_app_was_suspended_in_the_background()
    {
        StartStreaming();
        var channel = ActiveAnalogChannels().First();
        var ticks = 0;
        void Deliver(int polls)
        {
            for (var i = 0; i < polls; i++)
            {
                channel.ActiveSample = new DataSample { Value = 1, TimestampTicks = ++ticks };
                Poll(1);
            }
        }
        Deliver(20);

        _clock.Advance(TimeSpan.FromSeconds(30));   // suspended: nothing runs
        _clock.FireTimers();                         // the backstop runs first on return

        Assert.True(_shell.IsStreaming, $"The suspended time counted as silence ({_shell.Status}).");
        Assert.True(_shell.IsConnected);

        Deliver(WatchdogPolls * 2);   // the samples that waited in the socket, then the live stream

        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.IsConnected);
        Assert.Equal(20 + WatchdogPolls * 2, _shell.TotalSamples);
    }

    /// <summary>
    /// Issue #981: a stream that really is dead after the return is still dropped, one window
    /// later, and the status says that the data stopped after the background, with the action that
    /// reconnects.
    /// </summary>
    [Fact]
    public void A_stream_silent_after_a_return_from_the_background_is_dropped_and_says_so()
    {
        StartStreaming();
        _clock.Advance(TimeSpan.FromSeconds(30));   // suspended: nothing runs

        // The first poll after the return ends the pause; the window runs from there.
        Poll(WatchdogPolls);
        Assert.True(_shell.IsStreaming, "The watchdog tripped before a window had passed after the return.");
        Poll(1);

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsConnected);
        Assert.EndsWith(
            " sent no data after the app came back from the background. Tap Scan to reconnect.",
            _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>
    /// The other side of the same rule: a late poll behind a FRESH sample is not silence.
    /// </summary>
    [Fact]
    public void A_late_poll_behind_a_fresh_sample_does_not_trip()
    {
        StartStreaming();
        var channel = ActiveAnalogChannels().First();

        _clock.Advance(TimeSpan.FromSeconds(9));
        channel.ActiveSample = new DataSample { Value = 1, TimestampTicks = 1 };
        Poll(1, TimeSpan.FromSeconds(1));

        Assert.True(_shell.IsStreaming, $"A sample 1 s old was judged silent ({_shell.Status}).");
    }

    /// <summary>
    /// The same slow tick must not make a live stream look dead: samples are counted on the receive
    /// thread, so a poll that runs late still sees every sample that arrived since the last one.
    /// </summary>
    [Fact]
    public void A_stream_that_keeps_delivering_is_not_declared_dead_when_polls_are_seconds_apart()
    {
        StartStreaming();
        var channel = ActiveAnalogChannels().First();

        for (var i = 0; i < 60; i++)
        {
            channel.ActiveSample = new DataSample { Value = i, TimestampTicks = i + 1 };
            Poll(1, TimeSpan.FromSeconds(5));
        }

        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.IsConnected);
    }

    /// <summary>
    /// Issue #601, the second hole. A channel that comes back after a stretch with none active opens
    /// a fresh window. So a channel set that changes at least once per window — here every 3 s —
    /// held the watchdog open forever, and not one sample ever arrived. The fresh window must not
    /// move the ceiling: twice the window after the last sample, the watchdog trips.
    /// </summary>
    [Fact]
    public void Channels_that_keep_coming_back_cannot_hold_a_silent_stream_open()
    {
        StartStreaming();
        var channels = ActiveAnalogChannels();
        const int pollsPerPhase = 60;   // 3 s at the 50 ms tick
        const int ceilingPolls = WatchdogPolls * 2;

        for (var poll = 1; poll < ceilingPolls; poll++)
        {
            if (poll % pollsPerPhase == 0) { ToggleEveryChannel(channels); }
            Poll(1);
            Assert.True(_shell.IsStreaming, $"The watchdog tripped at poll {poll}, before the ceiling.");
        }

        Poll(1);

        Assert.False(_shell.IsStreaming, "Channels that kept coming back held a silent stream open past the ceiling.");
    }

    /// <summary>
    /// Turns every channel off, or back on, the way it can happen under a running stream: by a
    /// status frame's enabled mask. Core 2.0 refuses the app's own channel commands while streaming.
    /// </summary>
    private void ToggleEveryChannel(List<IChannel> channels)
    {
        _core.PopulateChannelsFromStatus(Status(
            enabledMask: ActiveAnalogChannels().Count > 0 ? NoneEnabled : AllEnabled));
    }

    // AnalogInPortEnabled masks for the 16 inputs: bit n of byte n / 8 is input n.
    private static readonly byte[] NoneEnabled = [0x00, 0x00];
    private static readonly byte[] FirstEnabled = [0x01, 0x00];
    private static readonly byte[] AllEnabled = [0xFF, 0xFF];

    private void AssertStreamStoppedForNoEnabledChannels()
    {
        Assert.True(_shell.IsStreaming);

        Poll(WatchdogPolls - 1);
        Assert.True(_shell.IsStreaming, "The watchdog tripped before its window had elapsed.");

        Poll(1);

        Assert.False(_shell.IsStreaming, "The watchdog never fired after the channels went inactive.");
        Assert.True(_shell.IsConnected, "A stream with nothing enabled is not evidence of a dead transport.");
        Assert.StartsWith("Streaming stopped — no channels are enabled", _shell.Status, StringComparison.Ordinal);
    }

    private void StartStreaming()
    {
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStreaming, $"Arrangement: streaming did not start ({_shell.Status}).");
        Assert.Equal(AnalogPorts, ActiveAnalogChannels().Count);
        Assert.Equal(0, _shell.TotalSamples);
    }

    private void Poll(int count) => Poll(count, Tick);

    private void Poll(int count, TimeSpan interval)
    {
        for (var i = 0; i < count; i++)
        {
            _clock.Advance(interval);
            _shell.PollActiveSamples();
        }
    }

    private List<IChannel> ActiveAnalogChannels() =>
        _device.DataChannels
            .Where(c => c.Type == ChannelType.Analog && !c.IsOutput && c.IsActive)
            .ToList();

    private static DaqifiOutMessage Status(byte[]? enabledMask)
    {
        var message = new DaqifiOutMessage
        {
            AnalogInPortNum = AnalogPorts,
            AnalogInRes = 65535
        };
        if (enabledMask != null)
        {
            message.AnalogInPortEnabled = ByteString.CopyFrom(enabledMask);
        }

        return message;
    }
}
