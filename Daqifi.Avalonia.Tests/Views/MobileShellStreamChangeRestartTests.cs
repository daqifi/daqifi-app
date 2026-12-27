using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #898: on the phone, a stream with no recording left the Channels and Profiles tabs open, but a
/// change there did not reach the device. A channel tap was ignored with only a log line, and a
/// profile read ACTIVE while the device kept its old channels and rate. The tabs now change the
/// stream through the shell, as the desktop does in a live preview (#859): stop, apply, start.
/// </summary>
/// <remarks>
/// The same rig as <c>MobileShellOneChannelSelectionTests</c>: the app's device wrapper over a real
/// Core device on a capturing transport, so the stop and the start are read off the wire. Both tabs
/// get the shell as their host, as <c>MobileMainView</c> gives it to them.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellStreamChangeRestartTests : IDisposable
{
    private const int AnalogPorts = 4;
    private const string Serial = "SHELL-898";
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);

    private readonly MobileShellViewModel _shell = new() { StreamingFrequencyMemory = TestSettings.Private(), ChannelSets = new() };
    private readonly List<(CapturingTransport Transport, CoreStreamingDevice Core)> _boards = [];
    private readonly CapturingTransport _transport;
    private readonly CoreStreamingDevice _core;
    private readonly ShellTestDevice _device;
    private ChannelsPaneViewModel? _channelsTab;
    private ProfilesPaneViewModel? _profilesTab;

    public MobileShellStreamChangeRestartTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _shell.PostToUiThread = action => action();
        _shell.WatchdogClock = new ManualClock();

        (_transport, _core, _device) = NewBoard(Serial);
        _device.AdoptInto(_shell);
        Assert.Equal(AnalogPorts, _shell.Channels.Count);
    }

    /// <summary>The app's device wrapper over a real Core device on a capturing transport.</summary>
    private (CapturingTransport Transport, CoreStreamingDevice Core, ShellTestDevice Device) NewBoard(string serial)
    {
        var transport = new CapturingTransport();
        var core = new TestCoreDevice("core", transport, NullLogger.Instance);
        _boards.Add((transport, core));
        core.Connect();
        core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = AnalogPorts,
            AnalogInRes = 65535,
            DigitalPortNum = 2,
        });
        var device = new ShellTestDevice("Stream change test device " + serial);
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        device.AttachCore(core);
        device.SyncFromCore(core);
        device.DeviceSerialNo = serial;   // after the sync, so a saved profile matches this device again
        return (transport, core, device);
    }

    public void Dispose()
    {
        foreach (var profile in LoggingManager.Instance.SubscribedProfiles.ToList())
        {
            profile.IsProfileActive = false;
            try { LoggingManager.Instance.UnsubscribeProfile(profile); } catch { /* best-effort cleanup */ }
        }
        foreach (var channel in LoggingManager.Instance.SubscribedChannels.ToList())
        {
            try { LoggingManager.Instance.Unsubscribe(channel); } catch { /* best-effort cleanup */ }
        }
        _profilesTab?.Cleanup();
        _channelsTab?.Dispose();
        _shell.Dispose();
        foreach (var (transport, core) in _boards)
        {
            transport.CloseStream();
            core.Dispose();
            transport.Dispose();
        }
    }

    /// <summary>
    /// The reported Channels steps: Record off, Start, then a tap on an inactive tile. The stream
    /// stops one time, AI1 is turned on, and the stream starts again with it.
    /// </summary>
    [Fact]
    public void A_channel_tap_during_a_stream_restarts_it_with_the_new_channel()
    {
        OnlyAi0Active();
        StartStream();

        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));

        Assert.True(_shell.IsStreaming, $"The stream did not start again ({_shell.Status}).");
        Assert.Equal([0, 1], ActiveAnalogIndexes());
        Assert.True(AnalogTile(1).IsActive, "The tile does not show the change.");
        Assert.Equal(["AI0", "AI1"], _shell.Series.Select(s => s.Name));
        Assert.StartsWith("Streaming 2 channels @", _shell.Status, StringComparison.Ordinal);
        AssertOneStopThenOneStart();
    }

    /// <summary>
    /// Review of PR #913: Core can park the enable behind another operation that starts when the
    /// stream stops (a DEVICE LOGS listing, #780). The restart must wait for it and stream AI0 and
    /// AI1, not start again with AI0 alone.
    /// </summary>
    [Fact]
    public async Task A_channel_change_that_Core_parks_is_streamed_once_it_goes_out()
    {
        OnlyAi0Active();
        StartStream();

        await TapAi1WhileCoreParksTheEnableAsync(whileWaiting: () => { });

        // The start sets the status last.
        await Eventually.True(() => _shell.IsStreaming && _shell.Status.StartsWith("Streaming", StringComparison.Ordinal));
        Assert.Equal([0, 1], ActiveAnalogIndexes());
        Assert.Equal(["AI0", "AI1"], _shell.Series.Select(s => s.Name));
        Assert.StartsWith("Streaming 2 channels @", _shell.Status, StringComparison.Ordinal);
        AssertOneStopThenOneStart();
    }

    /// <summary>
    /// Second review of PR #913: a Start tapped while the restart waits read the active inputs
    /// before Core sent the parked enable, so the plot showed AI0 alone over an active AI1. Start is
    /// disabled during the wait, and a tap then does nothing: one stream starts, with both inputs.
    /// </summary>
    [Fact]
    public async Task A_Start_tapped_while_the_restart_waits_does_not_start_a_second_stream()
    {
        OnlyAi0Active();
        StartStream();

        await TapAi1WhileCoreParksTheEnableAsync(whileWaiting: () =>
        {
            Assert.True(_shell.IsWaitingForChannelChange);
            Assert.False(_shell.StreamToggleCommand.CanExecute(null), "Start is enabled while the restart waits.");
            Assert.Equal("Starting…", _shell.StreamButtonText);

            _shell.StreamToggleCommand.Execute(null);

            Assert.False(_shell.IsStreaming, "The tap started a stream before the change went out.");
        });

        // The start sets the status last.
        await Eventually.True(() => _shell.IsStreaming && _shell.Status.StartsWith("Streaming", StringComparison.Ordinal));
        Assert.False(_shell.IsWaitingForChannelChange);
        Assert.True(_shell.StreamToggleCommand.CanExecute(null));
        Assert.Equal(["AI0", "AI1"], _shell.Series.Select(s => s.Name));
        Assert.StartsWith("Streaming 2 channels @", _shell.Status, StringComparison.Ordinal);
        AssertOneStopThenOneStart();
    }

    /// <summary>
    /// Taps AI1 on the Channels tab during the stream while an exclusive operation, begun when the
    /// stream stops, holds Core: the enable is parked and the restart waits. Runs
    /// <paramref name="whileWaiting"/>, then ends the hold.
    /// </summary>
    private async Task TapAi1WhileCoreParksTheEnableAsync(Action whileWaiting)
    {
        var hold = new HoldOnStop(_core, _shell);
        try
        {
            ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));

            Assert.True(hold.IsHolding, "Arrangement: the stop did not start the hold.");
            Assert.False(_shell.IsStreaming, "The stream started again before the change went out.");
            Assert.StartsWith("Waiting for the device to take the channel change.", _shell.Status, StringComparison.Ordinal);
            whileWaiting();
        }
        finally
        {
            await hold.ReleaseAsync();
        }
    }

    /// <summary>
    /// Third review of PR #913: the wait belonged to the shell, and only the old board's late
    /// completion cleared it. A board connected in the meantime read "Starting…" with Start
    /// disabled. Another device now ends the wait, and the old wait, ending late, does not end a
    /// newer wait on the new board.
    /// </summary>
    [Fact]
    public async Task A_new_board_can_start_during_the_old_board_s_wait_and_the_old_wait_does_not_end_a_new_one()
    {
        OnlyAi0Active();
        StartStream();
        var holdA = new HoldOnStop(_core, _shell);
        HoldOnStop? holdB = null;
        try
        {
            ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));
            holdA.StopWatching();
            Assert.True(_shell.IsWaitingForChannelChange, "Arrangement: board A's change is not waiting.");

            // Board B connects while board A's operation still holds A.
            var (_, coreB, deviceB) = NewBoard("SHELL-898-B");
            deviceB.AdoptInto(_shell);

            Assert.False(_shell.IsWaitingForChannelChange, "Board A's wait still holds Start on board B.");
            Assert.True(_shell.StreamToggleCommand.CanExecute(null));
            Assert.Equal("Start streaming", _shell.StreamButtonText);

            // Board B streams AI0, then a change on B waits for its own parked enable.
            _shell.SelectNoChannelsCommand.Execute(null);
            _shell.Channels[0].IsSelected = true;
            _shell.StreamToggleCommand.Execute(null);
            Assert.True(_shell.IsStreaming, $"Board B did not start ({_shell.Status}).");
            holdB = new HoldOnStop(coreB, _shell);
            var ai1B = deviceB.DataChannels.Single(c => c.Type == ChannelType.Analog && c.Index == 1);
            ((IChannelSelectionHost)_shell).RestartPreview(() => deviceB.AddChannel(ai1B));
            holdB.StopWatching();
            Assert.True(holdB.IsHolding, "Arrangement: board B's stop did not start the hold.");
            Assert.True(_shell.IsWaitingForChannelChange, "Arrangement: board B's change is not waiting.");

            // Board A's operation ends, so A's wait ends late. B's wait must go on.
            await holdA.ReleaseAsync();
            await _device.WhenChannelChangesSentAsync().WaitAsync(SendTimeout);
            await Task.Delay(200);
            Assert.True(_shell.IsWaitingForChannelChange, "Board A's late completion ended board B's wait.");
            Assert.False(_shell.IsStreaming);

            await holdB.ReleaseAsync();
            await Eventually.True(() => _shell.IsStreaming);
            Assert.False(_shell.IsWaitingForChannelChange);
            Assert.Equal(["AI0", "AI1"], _shell.Series.Select(s => s.Name));
        }
        finally
        {
            await holdA.ReleaseAsync();
            if (holdB != null) { await holdB.ReleaseAsync(); }
        }
    }

    /// <summary>A tap that turns off the last input leaves the stream stopped and says why.</summary>
    [Fact]
    public void A_tap_that_turns_off_the_last_input_leaves_the_stream_stopped()
    {
        OnlyAi0Active();
        StartStream();

        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(0));

        Assert.False(_shell.IsStreaming);
        Assert.Empty(ActiveAnalogIndexes());
        Assert.Equal("Select at least one input below or on the Channels tab.", _shell.Status);
        Assert.True(_transport.WaitForSentText("SYSTem:StopStreamData", SendTimeout));
        Assert.DoesNotContain("SYSTem:StartStreamData", _transport.SentText, StringComparison.Ordinal);
        Assert.True(ChannelsTab.IsWaitingForInput, "The Channels tab does not say why the stream stopped.");
    }

    /// <summary>
    /// #1340: AI0 off, then AI1 on. AI1 showed ACTIVE with no value, because the stream did not start
    /// again. It starts as a stream with no recording, also when the Record switch is on by then.
    /// </summary>
    [Fact]
    public void The_next_input_after_the_last_one_went_off_starts_the_stream_again()
    {
        OnlyAi0Active();
        StartStream();
        _shell.RecordStream = true;

        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(0));
        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));

        Assert.True(_shell.IsStreaming, $"The stream did not start again ({_shell.Status}).");
        Assert.False(_shell.IsRecording);
        Assert.False(ChannelsTab.IsWaitingForInput);
        Assert.Equal([1], ActiveAnalogIndexes());
        Assert.Equal("AI1", Assert.Single(_shell.Series).Name);
        AssertOneStopThenOneStart();
    }

    /// <summary>#1340: a profile turned on after the last input went off starts the stream again too.</summary>
    [Fact]
    public async Task A_profile_after_the_last_input_went_off_starts_the_stream_again()
    {
        var profile = CaptureAi0AndAi1At10Hz();
        OnlyAi0Active();
        StartStream();
        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(0));

        await ProfilesTab.ActivateProfileCommand.ExecuteAsync(profile);

        Assert.True(_shell.IsStreaming, $"The stream did not start again ({_shell.Status}).");
        Assert.Equal([0, 1], ActiveAnalogIndexes());
    }

    /// <summary>
    /// #1340: Start or a pick on Live Graph after the last input went off ends the wait, so the next
    /// tap in Channels only turns the channel on. In Log to Device mode too: a start would log to the
    /// SD card then.
    /// </summary>
    [Theory]
    [InlineData("start")]
    [InlineData("pick")]
    [InlineData("log to device")]
    public void Nothing_starts_after_the_wait_for_an_input_ended(string end)
    {
        _device.Connection = Daqifi.Desktop.Device.ConnectionType.Usb;
        OnlyAi0Active();
        StartStream();
        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(0));

        if (end == "start") { _shell.StreamToggleCommand.Execute(null); }
        else if (end == "pick") { _shell.Channels[2].IsSelected = true; }
        else { Assert.Null(_shell.SetLoggingMode(logToDevice: true)); }
        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));

        Assert.True(AnalogTile(1).IsActive);
        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsLoggingToDevice);
        Assert.False(ChannelsTab.IsWaitingForInput);
        Assert.DoesNotContain("SYSTem:StartStreamData", _transport.SentText, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1340: fast taps (off, on, off, on) end with a running stream of what the tiles show. The
    /// device start is held, as a real board holds it, so the taps after the first start wait (#1168).
    /// </summary>
    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(0, 1, 1, 2)]
    [InlineData(0, 1, 1, 1)]
    public void Fast_taps_after_the_last_input_went_off_end_in_the_state_the_tiles_show(params int[] taps)
    {
        OnlyAi0Active();
        StartStream();
        var held = new Queue<Action>();
        _shell.RunDeviceStart = work =>
        {
            var done = new TaskCompletionSource<Exception?>();
            held.Enqueue(() => done.SetResult(work()));
            return done.Task;
        };
        var ui = new TestUiThread { IsThisThread = true };
        ChannelsTab.UiThread = ui;

        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null); // so that the end of a held start runs inline
        try
        {
            foreach (var tap in taps)
            {
                Assert.True(ChannelsTab.ToggleChannelCommand.CanExecute(AnalogTile(tap)));
                ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(tap));
            }
            var shown = ChannelsTab.AnalogInputs.Where(t => t.IsActive).Select(t => t.Channel.Index).ToArray();
            while (held.TryDequeue(out var endStart))
            {
                endStart();
                ui.RunPosted();
            }

            Assert.Equal([taps[^1]], shown);
            Assert.Equal(shown, ActiveAnalogIndexes());
            Assert.True(_shell.IsStreaming, $"The stream does not run ({_shell.Status}).");
            Assert.Equal($"AI{taps[^1]}", Assert.Single(_shell.Series).Name);
            Assert.False(ChannelsTab.IsWaitingForInput);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>The test project pumps no dispatcher, so the pane's posted work runs through the test.</summary>
    /// <summary>#1340: Stop after the stream started again stays a stop.</summary>
    [Fact]
    public void Nothing_starts_after_Stop()
    {
        OnlyAi0Active();
        StartStream();
        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(0));
        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));
        Assert.True(_shell.IsStreaming);

        _shell.StreamToggleCommand.Execute(null);
        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));
        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(2));

        Assert.Equal([2], ActiveAnalogIndexes());
        Assert.False(_shell.IsStreaming);
    }

    /// <summary>#1340: a disconnect ends the wait, so a channel tap on the next board starts nothing.</summary>
    [Fact]
    public void Nothing_starts_on_the_next_board_after_a_disconnect()
    {
        OnlyAi0Active();
        StartStream();
        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(0));

        _shell.DisconnectCommand.Execute(null);
        Assert.False(((IChannelSelectionHost)_shell).IsPreviewWaitingForInput);
        var (transport, _, next) = NewBoard("SHELL-1340-B");
        next.AdoptInto(_shell);
        _shell.SelectNoChannelsCommand.Execute(null);
        _channelsTab?.Dispose();
        _channelsTab = null;
        ChannelsTab.ToggleChannelCommand.Execute(ChannelsTab.AnalogInputs[1]);

        Assert.True(ChannelsTab.AnalogInputs[1].IsActive);
        Assert.False(_shell.IsStreaming);
        Assert.DoesNotContain("SYSTem:StartStreamData", transport.SentText, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1340: Core parks AI1's enable behind the DEVICE LOGS listing that the stop starts. The stream
    /// still starts, one time, when the enable goes out.
    /// </summary>
    [Fact]
    public async Task An_input_that_Core_parks_after_the_last_one_went_off_starts_the_stream_once_it_goes_out()
    {
        OnlyAi0Active();
        StartStream();
        var hold = new HoldOnStop(_core, _shell);
        try
        {
            ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(0));
            ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));
            Assert.False(_shell.IsStreaming, "The stream started before the change went out.");
        }
        finally
        {
            await hold.ReleaseAsync();
        }

        await Eventually.True(() => _shell.IsStreaming);
        Assert.Equal([1], ActiveAnalogIndexes());
        Assert.Equal("AI1", Assert.Single(_shell.Series).Name);
        AssertOneStopThenOneStart();
    }

    /// <summary>
    /// A device that refuses the stop still streams and would refuse the change. Nothing changes:
    /// the stream runs on with its old channels, and the status says why.
    /// </summary>
    [Fact]
    public void A_refused_stop_keeps_the_stream_and_its_channels_and_says_so()
    {
        OnlyAi0Active();
        StartStream();
        _device.DetachCore();
        try
        {
            ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));

            Assert.True(_shell.IsStreaming);
            // In plain words with a next step, never the exception's own text (#1177).
            Assert.Equal(
                "The channels did not change, because the stream did not stop. " +
                "The connection to the device closed. Connect to the device again.",
                _shell.Status);
            Assert.Equal("AI0", Assert.Single(_shell.Series).Name);
        }
        finally
        {
            _device.AttachCore(_core);
        }

        Assert.Equal([0], ActiveAnalogIndexes());
        Assert.False(AnalogTile(1).IsActive);
    }

    /// <summary>
    /// A pane with no host cannot restart the stream, and the device refuses the change. The logger's
    /// subscriptions must not change either, or they no longer match what the device streams.
    /// </summary>
    [Fact]
    public void Without_a_host_a_tap_during_a_stream_leaves_the_subscriptions_as_they_are()
    {
        OnlyAi0Active();
        StartStream();
        _channelsTab = new ChannelsPaneViewModel();
        var subscribedBefore = LoggingManager.Instance.SubscribedChannels.ToList();

        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));

        Assert.True(_shell.IsStreaming);
        Assert.Equal([0], ActiveAnalogIndexes());
        Assert.Equal(subscribedBefore, LoggingManager.Instance.SubscribedChannels.ToList());
    }

    /// <summary>
    /// The reported Profiles steps: activate a profile with other channels and another rate during
    /// the stream. The stream starts again with the profile's channels at the profile's rate, and
    /// the next start after a stop keeps both.
    /// </summary>
    [Fact]
    public async Task A_profile_activated_during_a_stream_restarts_it_with_its_channels_and_rate()
    {
        var profile = CaptureAi0AndAi1At10Hz();
        _shell.SelectAllChannelsCommand.Execute(null);
        _shell.SampleRate = 100;
        StartStream();

        await ProfilesTab.ActivateProfileCommand.ExecuteAsync(profile);

        Assert.True(profile.IsProfileActive);
        Assert.True(_shell.IsStreaming, $"The stream did not start again ({_shell.Status}).");
        Assert.Equal([0, 1], ActiveAnalogIndexes());
        Assert.Equal(["AI0", "AI1"], _shell.Series.Select(s => s.Name));
        Assert.Equal("Streaming 2 channels @ 10 Hz", _shell.Status);
        Assert.True(
            _transport.WaitForSentText("SYSTem:StartStreamData 10", SendTimeout),
            "The device was never told to stream at the profile's rate.");
        AssertOneStopThenOneStart();

        _shell.StreamToggleCommand.Execute(null);
        _shell.StreamToggleCommand.Execute(null);

        Assert.Equal("Streaming 2 channels @ 10 Hz", _shell.Status);
    }

    /// <summary>
    /// The picker follows the profile's rate in a post to the UI thread, which runs after the
    /// restart. The plot must hold the time for the profile's rate, not for the rate before it.
    /// </summary>
    [Fact]
    public async Task A_profile_activated_during_a_stream_sizes_the_plot_for_its_own_rate()
    {
        var profile = CaptureAi0AndAi1At10Hz();
        _shell.SampleRate = 1000;
        StartStream();
        Assert.Equal(15_000, _shell.Series[0].Capacity);
        List<Action> queued = [];
        _shell.PostToUiThread = queued.Add;

        await ProfilesTab.ActivateProfileCommand.ExecuteAsync(profile);

        Assert.True(_shell.IsStreaming, $"The stream did not start again ({_shell.Status}).");
        Assert.Equal("Streaming 2 channels @ 10 Hz", _shell.Status);
        Assert.All(_shell.Series, series => Assert.Equal(600, series.Capacity));

        foreach (var action in queued.ToList()) { action(); }

        Assert.Equal(10, _shell.SampleRate);
        Assert.True(_shell.IsStreaming);
    }

    /// <summary>
    /// The phone gives back the name and the scaling of a channel as the desktop does (#999), before
    /// the stream starts again, so the graph shows the name that the profile holds.
    /// </summary>
    [Fact]
    public async Task A_profile_activated_during_a_stream_gives_the_channel_names_and_scaling_back()
    {
        Analog(1).Name = "Oven";
        Analog(1).ScaleExpression = "x * 100";
        Analog(1).IsScalingActive = true;
        var profile = CaptureAi0AndAi1At10Hz();
        Analog(1).Name = "Fridge";
        Analog(1).IsScalingActive = false;
        StartStream();

        await ProfilesTab.ActivateProfileCommand.ExecuteAsync(profile);

        Assert.True(_shell.IsStreaming, $"The stream did not start again ({_shell.Status}).");
        Assert.Equal(["AI0", "Oven"], _shell.Series.Select(s => s.Name));
        Assert.True(Analog(1).AppliesScaling);
    }

    /// <summary>A profile turned off during the stream clears the device, so the stream stays stopped.</summary>
    [Fact]
    public async Task A_profile_turned_off_during_a_stream_clears_the_device_and_stops_the_stream()
    {
        var profile = CaptureAi0AndAi1At10Hz();
        await ProfilesTab.ActivateProfileCommand.ExecuteAsync(profile);
        StartStream();

        await ProfilesTab.ActivateProfileCommand.ExecuteAsync(profile);

        Assert.False(profile.IsProfileActive);
        Assert.False(_shell.IsStreaming);
        Assert.Empty(ActiveAnalogIndexes());
        Assert.Equal("Select at least one input below or on the Channels tab.", _shell.Status);
    }

    /// <summary>A refused stop leaves the profile off and the device as it was, and the tab says why.</summary>
    [Fact]
    public async Task A_refused_stop_does_not_activate_the_profile_and_says_so()
    {
        var profile = CaptureAi0AndAi1At10Hz();
        _shell.SelectAllChannelsCommand.Execute(null);
        StartStream();
        _device.DetachCore();
        try
        {
            await ProfilesTab.ActivateProfileCommand.ExecuteAsync(profile);

            Assert.False(profile.IsProfileActive);
            Assert.Equal(ProfilesPaneViewModel.StreamDidNotStopNotice, ProfilesTab.Notice);
            Assert.True(_shell.IsStreaming);
        }
        finally
        {
            _device.AttachCore(_core);
        }

        Assert.Equal([0, 1, 2, 3], ActiveAnalogIndexes());
    }

    private ChannelsPaneViewModel ChannelsTab => _channelsTab ??= new ChannelsPaneViewModel(_shell);

    private ProfilesPaneViewModel ProfilesTab => _profilesTab ??= new ProfilesPaneViewModel(_shell);

    private void OnlyAi0Active()
    {
        _shell.SelectNoChannelsCommand.Execute(null);
        _shell.Channels[0].IsSelected = true;
        Assert.Equal([0], ActiveAnalogIndexes());
    }

    private void StartStream()
    {
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStreaming, $"Arrangement: streaming did not start ({_shell.Status}).");
        Assert.True(
            _transport.WaitForSentText("SYSTem:StartStreamData", SendTimeout),
            "Arrangement: the device was never told to stream.");
        _transport.ClearSent();
    }

    private void AssertOneStopThenOneStart()
    {
        Assert.True(_transport.WaitForSentText("SYSTem:StartStreamData", SendTimeout));
        var sent = _transport.SentText;
        Assert.Equal(1, Occurrences(sent, "SYSTem:StopStreamData"));
        Assert.Equal(1, Occurrences(sent, "SYSTem:StartStreamData"));
        Assert.True(
            sent.IndexOf("SYSTem:StopStreamData", StringComparison.Ordinal)
            < sent.IndexOf("SYSTem:StartStreamData", StringComparison.Ordinal),
            "The stream started again before the old stream stopped.");
    }

    private Profile CaptureAi0AndAi1At10Hz()
    {
        _shell.SelectNoChannelsCommand.Execute(null);
        _shell.Channels[0].IsSelected = true;
        _shell.Channels[1].IsSelected = true;
        _shell.SampleRate = 10;
        var before = LoggingManager.Instance.SubscribedProfiles.ToList();
        ProfilesTab.NewProfileName = "AI0 and AI1 at 10 Hz";
        ProfilesTab.SaveCurrentSettingsCommand.Execute(null);
        return LoggingManager.Instance.SubscribedProfiles.Except(before).Single();
    }

    private IChannel Analog(int index) =>
        _device.DataChannels.Single(c => c.Type == ChannelType.Analog && c.Index == index);

    private ChannelTileViewModel AnalogTile(int index) =>
        ChannelsTab.AnalogInputs.Single(t => ReferenceEquals(t.Channel, Analog(index)));

    private int[] ActiveAnalogIndexes() =>
        _device.DataChannels
            .Where(c => c.Type == ChannelType.Analog && !c.IsOutput && c.IsActive)
            .Select(c => c.Index)
            .OrderBy(i => i)
            .ToArray();

    /// <summary>
    /// Holds <paramref name="core"/> with an exclusive operation that starts when the shell's stream
    /// stops, so Core parks the channel change that follows, as it does behind a DEVICE LOGS listing.
    /// </summary>
    private sealed class HoldOnStop
    {
        private readonly CoreStreamingDevice _core;
        private readonly MobileShellViewModel _shell;
        private readonly TaskCompletionSource _holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _hold;

        public HoldOnStop(CoreStreamingDevice core, MobileShellViewModel shell)
        {
            _core = core;
            _shell = shell;
            MobileShellViewModel.StreamingStopped += OnStreamingStopped;
        }

        public bool IsHolding => _hold != null;

        public void StopWatching() => MobileShellViewModel.StreamingStopped -= OnStreamingStopped;

        public async Task ReleaseAsync()
        {
            StopWatching();
            _release.TrySetResult();
            if (_hold != null) { await _hold.WaitAsync(SendTimeout); }
        }

        private void OnStreamingStopped()
        {
            if (_hold != null || _shell.IsStreaming) { return; }   // only for this shell's stop
            _hold = _core.RunExclusiveAsync(async _ =>
            {
                _holding.TrySetResult();
                await _release.Task.ConfigureAwait(false);
            });
            Assert.True(_holding.Task.Wait(SendTimeout), "Arrangement: the device was not held.");
        }
    }

    private static int Occurrences(string text, string fragment)
    {
        var count = 0;
        for (var at = text.IndexOf(fragment, StringComparison.Ordinal); at >= 0;
             at = text.IndexOf(fragment, at + fragment.Length, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }
}
