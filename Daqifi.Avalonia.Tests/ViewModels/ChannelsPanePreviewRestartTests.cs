using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// #859: during a live preview (START, REC off) the Channels pane locked every tile, said "logging
/// is active", and gave no way out. The device refuses a channel change while it streams, so in a
/// preview the pane now asks the shell to stop the stream, apply the change and start the preview
/// again. While a run records, the lock stays and the footer offers STOP RECORDING.
/// </summary>
/// <remarks>
/// In <see cref="ConnectionManagerSingletonCollection"/>: the pane walks
/// <c>ConnectionManager.Instance</c>, and the tests write <c>LoggingManager.Instance.Active</c>.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ChannelsPanePreviewRestartTests : IDisposable
{
    private readonly RecordingStreamingDevice _device = new("Nq1-859");
    private readonly PaneTestChannel _ai0 = Analog("AI0", isActive: true);
    private readonly PaneTestChannel _ai1 = Analog("AI1");
    private readonly PaneTestChannel _ai2 = Analog("AI2");
    private readonly PaneTestChannel _ai3 = Analog("AI3");
    private readonly List<IDisposable> _disposables = [];

    public ChannelsPanePreviewRestartTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _device.DataChannels = [_ai0, _ai1, _ai2, _ai3];
        foreach (var channel in _device.DataChannels)
        {
            channel.DeviceSerialNo = _device.DeviceSerialNo;
        }
        ConnectionManager.Instance.RegisterConnectedDevice(_device);
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            try { disposable.Dispose(); } catch { /* best-effort cleanup */ }
        }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.IsPreview = false; } catch { /* best-effort cleanup */ }
        foreach (var channel in _device.DataChannels)
        {
            try { LoggingManager.Instance.Unsubscribe(channel); } catch { /* best-effort cleanup */ }
        }
        try { ConnectionManager.Instance.UnregisterConnectedDevice(_device); } catch { /* best-effort cleanup */ }
    }

    #region With a fake shell

    [Fact]
    public void In_a_preview_a_click_restarts_the_preview_once_around_the_change()
    {
        StartRun(preview: true);
        var host = new FakeHost(() => _device.AddedChannels.Count);
        var pane = Pane(host);

        Assert.False(pane.IsSelectionLocked);
        Assert.True(pane.ToggleChannelCommand.CanExecute(Tile(pane, "AI1")));

        pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));

        Assert.Equal(new[] { "stop", "apply 0->1", "start" }, host.Log);
        Assert.Equal(new[] { "AI1" }, AddedNames);
        Assert.Contains(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, _ai1));
    }

    [Fact]
    public void Select_all_in_a_preview_restarts_the_preview_one_time_only()
    {
        StartRun(preview: true);
        var host = new FakeHost(() => _device.AddedChannels.Count);
        var pane = Pane(host);

        pane.SelectAllCommand.Execute("AI");

        Assert.Equal(new[] { "stop", "apply 0->3", "start" }, host.Log);
        Assert.Equal(new[] { "AI1", "AI2", "AI3" }, AddedNames);
    }

    [Fact]
    public void Clear_all_with_nothing_active_does_not_restart_the_preview()
    {
        _ai0.Active = false;
        StartRun(preview: true);
        var host = new FakeHost(() => _device.AddedChannels.Count);
        var pane = Pane(host);

        pane.ClearAllCommand.Execute(null);

        Assert.Empty(host.Log);
    }

    [Fact]
    public void While_recording_the_selection_is_locked_and_the_footer_can_stop_the_recording()
    {
        StartRun(preview: false);
        var host = new FakeHost(() => _device.AddedChannels.Count);
        var pane = Pane(host);

        Assert.True(pane.IsSelectionLocked);
        Assert.False(pane.ToggleChannelCommand.CanExecute(Tile(pane, "AI1")));
        Assert.False(pane.SelectAllCommand.CanExecute("AI"));
        Assert.False(pane.ClearAllCommand.CanExecute(null));
        Assert.True(pane.CanStopRecording);

        pane.StopRecordingCommand.Execute(null);

        Assert.Equal(new[] { "stop recording" }, host.Log);
    }

    [Fact]
    public void Without_a_shell_a_preview_still_locks_the_selection()
    {
        StartRun(preview: true);
        var pane = Pane(host: null);

        Assert.True(pane.IsSelectionLocked);
        Assert.False(pane.ToggleChannelCommand.CanExecute(Tile(pane, "AI1")));
        Assert.False(pane.CanStopRecording);
        Assert.False(pane.StopRecordingCommand.CanExecute(null));
    }

    [Fact]
    public void When_idle_a_click_changes_the_channel_without_a_restart()
    {
        var host = new FakeHost(() => _device.AddedChannels.Count);
        var pane = Pane(host);

        Assert.False(pane.IsSelectionLocked);
        Assert.False(pane.CanStopRecording);

        pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));

        Assert.Empty(host.Log);
        Assert.Equal(new[] { "AI1" }, AddedNames);
    }

    /// <summary>
    /// The lock follows the run as it changes: START leaves it open, REC on closes it, REC off opens
    /// it again, STOP leaves it open.
    /// </summary>
    [Fact]
    public void The_lock_follows_the_run_from_preview_to_recording_and_back()
    {
        var pane = Pane(new FakeHost(() => _device.AddedChannels.Count));

        StartRun(preview: true);
        Assert.False(pane.IsSelectionLocked);

        LoggingManager.Instance.IsPreview = false; // REC on during the preview
        Assert.True(pane.IsSelectionLocked);
        Assert.True(pane.CanStopRecording);

        LoggingManager.Instance.IsPreview = true; // REC off
        Assert.False(pane.IsSelectionLocked);

        LoggingManager.Instance.Active = false; // STOP
        Assert.False(pane.IsSelectionLocked);
    }

    #endregion

    [Fact]
    public void An_open_input_drawer_blocks_both_writes_while_recording_and_unlocks_after_stop()
    {
        var pin = new PaneTestChannel("DIO0", ChannelType.Digital, ChannelDirection.Input, isActive: true);
        _device.DataChannels.Add(pin);
        var pane = Pane(new FakeHost(() => 0));
        pane.OpenSettingsCommand.Execute(Assert.Single(pane.DigitalInputs));
        var locks = new List<bool>();
        pane.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(pane.IsInputModeLocked)) locks.Add(pane.IsInputModeLocked);
        };

        StartRun(preview: true);
        Assert.False(pane.IsInputModeLocked);
        LoggingManager.Instance.IsPreview = false;
        Assert.True(pane.IsInputModeLocked);
        Assert.Contains(true, locks);
        Assert.StartsWith("Stop recording", pane.InputModeHint, StringComparison.Ordinal);
        pane.SelectedPinIsOutput = true;
        pane.SelectedPinUsesPwm = true;
        Assert.False(pin.IsOutput);
        Assert.Equal(0, pin.PwmWrites);

        LoggingManager.Instance.Active = false;
        Assert.False(pane.IsInputModeLocked);
        Assert.False(locks.Last());
        pane.SelectedPinIsOutput = true;
        Assert.True(pin.IsOutput);
        pane.SelectedPinUsesPwm = true;
        Assert.Equal(1, pin.PwmWrites);
    }

    [Fact]
    public void Recording_does_not_freeze_other_pins_or_existing_outputs()
    {
        var pin = new PaneTestChannel("DIO0", ChannelType.Digital, ChannelDirection.Input, isActive: false);
        var output = new PaneTestChannel("DIO1", ChannelType.Digital, ChannelDirection.Output, isActive: true)
        {
            IsOutput = true
        };
        _device.DataChannels.AddRange([pin, output]);
        var pane = Pane(new FakeHost(() => 0));
        StartRun(preview: false);
        pane.OpenSettingsCommand.Execute(Assert.Single(pane.DigitalInputs));
        Assert.False(pane.IsInputModeLocked);
        pane.SelectedPinIsOutput = true;
        Assert.True(pin.IsOutput);

        pane.OpenSettingsCommand.Execute(Assert.Single(pane.DigitalOutputs));
        Assert.False(pane.IsInputModeLocked);
        pane.SelectedPinUsesPwm = true;
        Assert.Equal(1, output.PwmWrites);
    }

    [Fact]
    public void A_phone_start_blocks_converting_the_selected_input_even_before_recording_begins()
    {
        var pin = new PaneTestChannel("DIO0", ChannelType.Digital, ChannelDirection.Input, isActive: true);
        _device.DataChannels.Add(pin);
        var pane = Pane(null);
        pane.OpenSettingsCommand.Execute(Assert.Single(pane.DigitalInputs));
        using (Daqifi.Desktop.Device.StreamStartInProgress.Begin())
        {
            Assert.True(pane.IsInputModeLocked);
            Assert.StartsWith("Wait for startup", pane.InputModeHint, StringComparison.Ordinal);
            pane.SelectedPinIsOutput = true;
            pane.SelectedPinUsesPwm = true;
            Assert.False(pin.IsOutput);
            Assert.Equal(0, pin.PwmWrites);
        }
        Assert.False(pane.IsInputModeLocked);
    }

    #region During the start of a phone preview (#1168)

    /// <summary>
    /// #1168: on the phone, a tap restarts the preview, and for the half second of that start the
    /// tiles were disabled, so a second quick tap was lost. The pane now keeps the taps, shows them
    /// on the tiles, and applies them in one restart when the start ends.
    /// </summary>
    [Fact]
    public void Taps_during_a_preview_start_wait_and_then_restart_the_preview_once()
    {
        StartRun(preview: true);
        var host = new FakeHost(() => _device.AddedChannels.Count) { IsStartingPreview = true };
        var posts = new List<Action>();
        var pane = Pane(host, posts);

        using (Daqifi.Desktop.Device.StreamStartInProgress.Begin())
        {
            Assert.True(pane.IsSelectionLocked);
            Assert.False(pane.ShowSelectionLockNotice);
            Assert.True(pane.ToggleChannelCommand.CanExecute(Tile(pane, "AI1")));

            pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI2"));
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI2")); // takes the AI2 tap back

            Assert.Empty(host.Log);
            Assert.Empty(_device.AddedChannels);
            Assert.True(Tile(pane, "AI1").IsActive);
            Assert.False(Tile(pane, "AI2").IsActive);
            Assert.Equal(2, pane.ActiveAnalogCount);
            Assert.Empty(posts);
        }

        Assert.Empty(host.Log);
        host.IsStartingPreview = false;
        Assert.Single(posts).Invoke();

        Assert.Equal(new[] { "stop", "apply 0->1", "start" }, host.Log);
        Assert.Equal(new[] { "AI1" }, AddedNames);
        Assert.False(pane.IsSelectionLocked);
        Assert.False(pane.ShowSelectionLockNotice);
    }

    /// <summary>
    /// Review of PR #1169: the start has ended, but the posted apply has not run yet. A tap then
    /// must join the kept taps. It used to take the immediate path, toggle the device state that the
    /// tile no longer showed, and restart the preview one more time.
    /// </summary>
    [Fact]
    public void A_tap_after_the_start_ends_but_before_the_apply_joins_the_kept_taps()
    {
        StartRun(preview: true);
        var host = new FakeHost(() => _device.AddedChannels.Count) { IsStartingPreview = true };
        var posts = new List<Action>();
        var pane = Pane(host, posts);

        using (Daqifi.Desktop.Device.StreamStartInProgress.Begin())
        {
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI2"));
        }
        host.IsStartingPreview = false;
        var apply = Assert.Single(posts);

        Assert.True(pane.ToggleChannelCommand.CanExecute(Tile(pane, "AI2")));
        pane.ToggleChannelCommand.Execute(Tile(pane, "AI2")); // takes the AI2 tap back

        Assert.Empty(host.Log);
        Assert.False(Tile(pane, "AI2").IsActive);
        apply();

        Assert.Equal(new[] { "stop", "apply 0->1", "start" }, host.Log);
        Assert.Equal(new[] { "AI1" }, AddedNames);
    }

    [Fact]
    public void Select_all_and_clear_all_during_a_preview_start_wait_too()
    {
        StartRun(preview: true);
        var host = new FakeHost(() => _device.AddedChannels.Count) { IsStartingPreview = true };
        var posts = new List<Action>();
        var pane = Pane(host, posts);

        using (Daqifi.Desktop.Device.StreamStartInProgress.Begin())
        {
            Assert.True(pane.SelectAllCommand.CanExecute("AI"));
            pane.SelectAllCommand.Execute("AI");
            Assert.Equal(4, pane.ActiveAnalogCount);
            pane.ClearAllCommand.Execute(null);
            Assert.Equal(0, pane.ActiveAnalogCount);
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI3"));
        }

        host.IsStartingPreview = false;
        Assert.Single(posts).Invoke();

        // AI0 was active and AI3 was not: the restart turns off AI0 and turns on AI3, and nothing else.
        Assert.Equal(new[] { "stop", "apply 0->1", "start" }, host.Log);
        Assert.Equal(new[] { "AI3" }, AddedNames);
    }

    /// <summary>
    /// A recording or a device log keeps one channel set, so its start keeps the lock, the banner and
    /// the disabled tiles, as before.
    /// </summary>
    [Fact]
    public void A_start_that_is_not_a_preview_keeps_the_lock_and_the_banner()
    {
        var host = new FakeHost(() => _device.AddedChannels.Count) { IsStartingPreview = false };
        var pane = Pane(host, []);

        using (Daqifi.Desktop.Device.StreamStartInProgress.Begin())
        {
            Assert.True(pane.IsSelectionLocked);
            Assert.True(pane.ShowSelectionLockNotice);
            Assert.Equal("STARTING · SELECTION LOCKED", pane.SelectionLockedText);
            Assert.False(pane.ToggleChannelCommand.CanExecute(Tile(pane, "AI1")));
            Assert.False(pane.SelectAllCommand.CanExecute("AI"));
            Assert.False(pane.ClearAllCommand.CanExecute(null));
        }

        Assert.False(pane.ShowSelectionLockNotice);
    }

    /// <summary>
    /// If the run that the start opened locks the selection after all, the kept taps are dropped and
    /// the tiles show the device's channels again. Nothing reaches the device.
    /// </summary>
    [Fact]
    public void Kept_taps_are_dropped_when_the_run_locks_the_selection()
    {
        StartRun(preview: true);
        var host = new FakeHost(() => _device.AddedChannels.Count) { IsStartingPreview = true };
        var posts = new List<Action>();
        var pane = Pane(host, posts);

        using (Daqifi.Desktop.Device.StreamStartInProgress.Begin())
        {
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));
            Assert.True(Tile(pane, "AI1").IsActive);
            StartRun(preview: false);
        }

        host.IsStartingPreview = false;
        Assert.Single(posts).Invoke();

        Assert.Empty(host.Log);
        Assert.Empty(_device.AddedChannels);
        Assert.False(Tile(pane, "AI1").IsActive);
        Assert.Equal(1, pane.ActiveAnalogCount);
        Assert.True(pane.ShowSelectionLockNotice);
    }

    #endregion

    #region With the real shell

    /// <summary>
    /// The issue's repro: START WITH AI0, then a click on AI1. The stream stops before the channel
    /// change and starts again after it, and the run is still a preview.
    /// </summary>
    [Fact]
    public void A_click_in_a_preview_stops_the_stream_changes_the_channel_and_streams_again()
    {
        var shell = Shell();
        shell.StartWithFirstChannelCommand.Execute(null);
        Assert.True(shell.IsPreviewing);
        var pane = Pane(shell);
        Assert.Equal(1, Starts);

        var streamingAtChange = (bool?)null;
        _device.OnAddChannel = _ => streamingAtChange = LoggingManager.Instance.Active;
        pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));

        Assert.False(streamingAtChange);
        Assert.Contains(_device.AddedChannels, c => ReferenceEquals(c, _ai1));
        Assert.Equal(1, Stops);
        Assert.Equal(2, Starts);
        Assert.True(shell.IsPreviewing);
        Assert.False(shell.IsRecording);
        Assert.True(LoggingManager.Instance.IsPreview);
        Assert.False(pane.IsSelectionLocked);
    }

    /// <summary>
    /// Review of #870: CLEAR ALL on the only selected input must not start a stream that no input
    /// feeds. The run stops and stays stopped.
    /// </summary>
    [Fact]
    public void Clearing_the_last_input_in_a_preview_leaves_the_run_stopped()
    {
        var shell = Shell();
        shell.StartWithFirstChannelCommand.Execute(null);
        var pane = Pane(shell);

        pane.ClearAllCommand.Execute(null);

        Assert.Empty(LoggingManager.Instance.SubscribedChannels);
        Assert.False(shell.IsLogging);
        Assert.False(shell.IsPreviewing);
        Assert.False(LoggingManager.Instance.Active);
        Assert.Equal(1, Stops);
        Assert.Equal(1, Starts);
    }

    /// <summary>
    /// #1340: the last input off stops the preview, and the next input on starts it again with that
    /// input. In between the pane says so.
    /// </summary>
    [Fact]
    public void The_next_input_after_the_last_one_went_off_starts_the_preview_again()
    {
        FollowTheDevice();
        var shell = Shell();
        shell.StartWithFirstChannelCommand.Execute(null);
        var pane = Pane(shell);
        Assert.False(pane.IsWaitingForInput);

        pane.ToggleChannelCommand.Execute(Tile(pane, "AI0"));

        Assert.False(shell.IsLogging);
        Assert.True(pane.IsWaitingForInput);

        pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));

        Assert.True(shell.IsPreviewing);
        Assert.False(shell.IsRecording);
        Assert.False(pane.IsWaitingForInput);
        Assert.Same(_ai1, Assert.Single(LoggingManager.Instance.SubscribedChannels));
        Assert.Equal(1, Stops);
        Assert.Equal(2, Starts);
    }

    /// <summary>
    /// #1340: a STOP or a change of the connected devices after the last input went off ends the
    /// wait, so the next input starts nothing. In Log to Device mode the start would log to the SD card.
    /// </summary>
    [Theory]
    [InlineData("stop")]
    [InlineData("devices")]
    [InlineData("log to device")]
    public void Nothing_starts_after_the_wait_for_an_input_ended(string end)
    {
        FollowTheDevice();
        var shell = Shell();
        shell.StartWithFirstChannelCommand.Execute(null);
        var pane = Pane(shell);
        pane.ToggleChannelCommand.Execute(Tile(pane, "AI0"));
        Assert.True(((IChannelSelectionHost)shell).IsPreviewWaitingForInput);

        switch (end)
        {
            case "stop": shell.IsLogging = false; break;
            case "devices": shell.UpdateUi(null, new("ConnectedDevices")); break;
            default: shell.SelectedLoggingMode = "Log to Device"; break;
        }
        _disposables.Add(new Cleanup(() => LoggingManager.Instance.CurrentMode = Daqifi.Desktop.Models.LoggingMode.Stream));
        pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));

        Assert.True(_ai1.IsActive);
        Assert.False(shell.IsLogging);
        Assert.False(pane.IsWaitingForInput);
        Assert.Equal(1, Starts);
    }

    /// <summary>#1340: fast clicks (off, on, off, on) end with a running preview of what the tiles show.</summary>
    [Theory]
    [InlineData("AI0", "AI0", "AI0", "AI0")]
    [InlineData("AI0", "AI1", "AI1", "AI2")]
    [InlineData("AI0", "AI1", "AI1", "AI1")]
    public void Fast_clicks_after_the_last_input_went_off_end_in_the_state_the_tiles_show(params string[] clicks)
    {
        using var noContext = new NoSynchronizationContext();
        FollowTheDevice();
        var shell = Shell();
        shell.StartWithFirstChannelCommand.Execute(null);
        var starts = new HeldStarts(shell);
        var posts = new List<Action>();
        var pane = Pane(shell, posts);

        foreach (var click in clicks)
        {
            Assert.True(pane.ToggleChannelCommand.CanExecute(Tile(pane, click)));
            pane.ToggleChannelCommand.Execute(Tile(pane, click));
        }
        var shown = pane.AnalogInputs.Where(t => t.IsActive).Select(t => t.Name).ToList();
        while (starts.Held > 0)
        {
            starts.EndNext();
            foreach (var post in posts.ToList()) { posts.Remove(post); post(); }
        }

        Assert.Equal(clicks[^1], Assert.Single(shown));
        Assert.Equal(shown, LoggingManager.Instance.SubscribedChannels.Select(c => c.Name));
        Assert.True(shell.IsPreviewing);
        Assert.False(pane.IsWaitingForInput);
        Assert.Equal(Starts, Stops + 1);
    }

    [Fact]
    public void Pwm_alone_cannot_start_but_selecting_an_input_alongside_it_can()
    {
        var shell = Shell();
        var pin = new PaneTestChannel("DIO0", ChannelType.Digital, ChannelDirection.Input, isActive: true)
        {
            DeviceSerialNo = _device.DeviceSerialNo,
            PwmOn = true
        };
        _device.DataChannels.Add(pin);
        var logger = LoggingManager.Instance;
        logger.Subscribe(pin);
        shell.UpdateUi(logger, new(nameof(logger.SubscribedChannels)));
        Assert.Empty(shell.ActiveInputChannels);
        Assert.False(shell.CanToggleLogging);
        Assert.False(shell.CanToggleRecording);

        logger.Subscribe(_ai0);
        shell.UpdateUi(logger, new(nameof(logger.SubscribedChannels)));
        Assert.Equal(2, shell.ActiveChannels.Count);
        Assert.Same(_ai0, Assert.Single(shell.ActiveInputChannels));
        Assert.True(shell.CanToggleLogging);
        Assert.True(shell.CanToggleRecording);
        Assert.True(pin.IsPwmEnabled);
    }

    /// <summary>
    /// Review of #870: a selected output feeds no point to the Live Graph, so turning off the last
    /// input must not start a preview that plots nothing. The output stays selected.
    /// </summary>
    [Fact]
    public void Turning_off_the_last_input_with_an_output_selected_leaves_the_run_stopped()
    {
        var output = new PaneTestChannel("DIO0", ChannelType.Digital, ChannelDirection.Output, isActive: true)
        {
            DeviceSerialNo = _device.DeviceSerialNo,
        };
        output.IsOutput = true;
        _device.DataChannels.Add(output);
        LoggingManager.Instance.Subscribe(output);
        var shell = Shell();
        shell.StartWithFirstChannelCommand.Execute(null);
        var pane = Pane(shell);

        pane.ToggleChannelCommand.Execute(Tile(pane, "AI0"));

        Assert.Contains(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, output));
        Assert.DoesNotContain(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, _ai0));
        Assert.False(shell.IsLogging);
        Assert.False(shell.IsPreviewing);
        Assert.Equal(1, Stops);
        Assert.Equal(1, Starts);
    }

    /// <summary>
    /// Review of #870: when the device refuses the stop it can still stream and ignore the change,
    /// so the change is not applied and the preview is not started again. The setter reports the
    /// refusal.
    /// </summary>
    [Fact]
    public void A_refused_stop_keeps_the_channel_selection_and_does_not_restart()
    {
        var shell = Shell();
        shell.StartWithFirstChannelCommand.Execute(null);
        var pane = Pane(shell);
        _device.Refusals["StopStreaming"] = new InvalidOperationException("the device refused the stop");

        pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));

        Assert.DoesNotContain(_device.AddedChannels, c => ReferenceEquals(c, _ai1));
        Assert.DoesNotContain(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, _ai1));
        Assert.Equal(1, Starts);
        Assert.False(shell.IsLogging);
    }

    [Fact]
    public void The_shell_does_not_restart_a_recording()
    {
        var shell = Shell();
        shell.IsRecording = true;
        var ran = false;

        ((IChannelSelectionHost)shell).RestartPreview(() => ran = true);

        Assert.False(ran);
        Assert.Equal(0, Stops);
        Assert.True(shell.IsRecording);
    }

    [Fact]
    public void Stop_recording_from_the_footer_goes_back_to_the_preview_and_unlocks_the_tiles()
    {
        var shell = Shell();
        shell.ToggleStreamCommand.Execute(null);
        shell.IsRecording = true;
        var pane = Pane(shell);
        Assert.True(pane.IsSelectionLocked);

        pane.StopRecordingCommand.Execute(null);

        Assert.False(shell.IsRecording);
        Assert.True(shell.IsPreviewing);
        Assert.False(pane.IsSelectionLocked);
        Assert.Equal(0, Stops);
    }

    #endregion

    #region During the desktop preview restart (#1255)

    /// <summary>
    /// #1255, the issue's repro: in a desktop preview, a click on AI1 restarts the stream. While that
    /// restart runs (0.46 s with 4 channels, 2.0 s with 16 on the bench board), a click on AI2 and a
    /// click on AI3 were refused with no sign. Now the tiles keep both clicks, show them at once, and
    /// apply both in one more restart when the start ends.
    /// </summary>
    [Fact]
    public void Clicks_on_two_tiles_during_the_desktop_restart_both_apply_in_one_more_restart()
    {
        using var noContext = new NoSynchronizationContext();
        FollowTheDevice();
        var shell = Shell();
        shell.StartWithFirstChannelCommand.Execute(null);
        var starts = new HeldStarts(shell);
        var posts = new List<Action>();
        var pane = Pane(shell, posts);

        pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));
        Assert.True(shell.IsStartingRun);
        Assert.Equal(1, starts.Held);

        Assert.True(pane.ToggleChannelCommand.CanExecute(Tile(pane, "AI2")));
        Assert.False(pane.ShowSelectionLockNotice);
        pane.ToggleChannelCommand.Execute(Tile(pane, "AI2"));
        pane.ToggleChannelCommand.Execute(Tile(pane, "AI3"));

        // The tiles show the clicks at once. Nothing reaches the device during the start.
        Assert.True(Tile(pane, "AI2").IsActive);
        Assert.True(Tile(pane, "AI3").IsActive);
        Assert.Equal(4, pane.ActiveAnalogCount);
        Assert.Equal(new[] { "AI1" }, AddedNames);
        Assert.Empty(posts);

        starts.EndNext();
        Assert.False(shell.IsStartingRun);
        Assert.True(shell.IsPreviewing);
        Assert.Single(posts).Invoke();

        // One restart for both clicks.
        Assert.Equal(1, starts.Held);
        starts.EndNext();
        Assert.Equal(0, starts.Held);
        Assert.Equal(new[] { "AI1", "AI2", "AI3" }, AddedNames);
        Assert.Contains(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, _ai2));
        Assert.Contains(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, _ai3));
        Assert.Equal(2, Stops);
        Assert.Equal(3, Starts);
        Assert.True(shell.IsPreviewing);
    }

    /// <summary>
    /// #1255: 30 clicks 80 ms apart on one tile during a preview lost 25 of them. Every click must
    /// count: the tile ends on for an odd number of clicks, and the device gets the final state in
    /// at most one more restart.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(29)]
    [InlineData(30)]
    public void Every_fast_click_on_one_tile_during_the_desktop_restart_counts(int clicksDuringRestart)
    {
        using var noContext = new NoSynchronizationContext();
        FollowTheDevice();
        var shell = Shell();
        shell.StartWithFirstChannelCommand.Execute(null);
        var starts = new HeldStarts(shell);
        var posts = new List<Action>();
        var pane = Pane(shell, posts);

        pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));
        for (var click = 0; click < clicksDuringRestart; click++)
        {
            Assert.True(pane.ToggleChannelCommand.CanExecute(Tile(pane, "AI1")));
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));
        }

        var on = (1 + clicksDuringRestart) % 2 == 1;
        Assert.Equal(on, Tile(pane, "AI1").IsActive);
        starts.EndNext();
        Assert.Single(posts).Invoke();
        // A change restarts the preview once more. No change, no restart.
        Assert.Equal(on ? 0 : 1, starts.Held);
        if (!on)
        {
            starts.EndNext();
        }

        Assert.Equal(on, _ai1.IsActive);
        Assert.Equal(on, Tile(pane, "AI1").IsActive);
        Assert.Equal(on, LoggingManager.Instance.SubscribedChannels.Any(c => ReferenceEquals(c, _ai1)));
        Assert.Equal(on ? 2 : 3, Starts);
        Assert.True(shell.IsPreviewing);
    }

    /// <summary>
    /// #1255: a REC during a desktop preview saves its session row before it records. The recording
    /// keeps one channel set, so the tiles cannot keep a click for later then. Before, they refused
    /// the click and still looked enabled. Now they show the lock while the row is saved.
    /// </summary>
    [Fact]
    public void A_rec_during_a_desktop_preview_shows_the_lock_while_the_recording_starts()
    {
        using var noContext = new NoSynchronizationContext();
        var shell = Shell();
        shell.StartWithFirstChannelCommand.Execute(null);
        var pane = Pane(shell, []);
        Action? save = null;
        var saveDone = new TaskCompletionSource();
        shell.RunSessionSave = work =>
        {
            save = work;
            return saveDone.Task;
        };

        shell.IsRecording = true;

        Assert.True(shell.IsStartingRun);
        Assert.True(pane.ShowSelectionLockNotice);
        Assert.Equal("STARTING · SELECTION LOCKED", pane.SelectionLockedText);
        Assert.False(pane.ToggleChannelCommand.CanExecute(Tile(pane, "AI1")));
        Assert.False(pane.SelectAllCommand.CanExecute("AI"));
        Assert.False(pane.ClearAllCommand.CanExecute(null));

        Assert.NotNull(save);
        save();
        saveDone.SetResult();

        Assert.True(shell.IsRecording);
        Assert.True(pane.ShowSelectionLockNotice);
        Assert.Equal("RECORDING · SELECTION LOCKED", pane.SelectionLockedText);
    }

    #endregion

    #region Helpers

    private string[] AddedNames => [.. _device.AddedChannels.Select(c => c.Name)];

    /// <summary>Makes each test channel active when the device enables it and inactive when it disables it.</summary>
    private void FollowTheDevice()
    {
        _device.OnAddChannel = channel => ((PaneTestChannel)channel).Active = true;
        _device.OnRemoveChannel = channel => ((PaneTestChannel)channel).Active = false;
    }

    // Channel equality is type and index, and every test channel has index 0, so the tests compare
    // channels by name or by reference.
    private int Starts => _device.Commands.Count(c => c == "InitializeStreaming");
    private int Stops => _device.Commands.Count(c => c == "StopStreaming");

    private static void StartRun(bool preview)
    {
        LoggingManager.Instance.IsPreview = preview;
        LoggingManager.Instance.Active = true;
    }

    private DaqifiViewModel Shell()
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        _disposables.Add(new Cleanup(() => shell.IsLogging = false));
        _disposables.Add(shell);
        shell.ConnectedDevices.Add(_device);
        return shell;
    }

    /// <summary>
    /// A pane whose lock updates run inline: the test project pumps no dispatcher, so a posted
    /// update would never run.
    /// </summary>
    private ChannelsPaneViewModel Pane(IChannelSelectionHost? host)
    {
        var pane = new ChannelsPaneViewModel(host);
        _disposables.Add(pane);
        var field = typeof(ChannelsPaneViewModel).GetField(
            "_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(pane, (Action<Action>)(action => action()));
        return pane;
    }

    /// <summary>A pane whose posted work waits in <paramref name="posts"/> until the test runs it.</summary>
    private ChannelsPaneViewModel Pane(IChannelSelectionHost host, List<Action> posts)
    {
        var pane = Pane(host);
        var field = typeof(ChannelsPaneViewModel).GetField(
            "_postToUiThread", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(pane, (Action<Action>)posts.Add);
        return pane;
    }

    private static ChannelTileViewModel Tile(ChannelsPaneViewModel pane, string name) =>
        pane.AnalogInputs.Single(t => t.Name == name);

    private static PaneTestChannel Analog(string name, bool isActive = false) =>
        new(name, ChannelType.Analog, ChannelDirection.Input, isActive);

    /// <summary>
    /// Records the restarts the pane asks for, and how many channel changes the device saw before
    /// and after the change ran, so a change made outside the restart cannot pass.
    /// </summary>
    private sealed class FakeHost(Func<int> changes) : IChannelSelectionHost
    {
        public List<string> Log { get; } = [];

        public void RestartPreview(Action applyChange)
        {
            Log.Add("stop");
            var before = changes();
            applyChange();
            Log.Add($"apply {before}->{changes()}");
            Log.Add("start");
        }

        public void StopRecording() => Log.Add("stop recording");

        public bool IsStartingPreview { get; set; }
    }

    private sealed class Cleanup(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    /// <summary>
    /// Holds each device start of a shell until the test ends it, as the bench board holds it for
    /// its capability read. The shell stays in <see cref="DaqifiViewModel.IsStartingRun"/> until then.
    /// </summary>
    private sealed class HeldStarts
    {
        private readonly Queue<(Func<FleetCommandResult> Work, TaskCompletionSource<FleetCommandResult> Done)> _held = new();

        public HeldStarts(DaqifiViewModel shell) =>
            shell.RunDeviceStart = work =>
            {
                var done = new TaskCompletionSource<FleetCommandResult>();
                _held.Enqueue((work, done));
                return done.Task;
            };

        public int Held => _held.Count;

        /// <summary>Runs the oldest held start and ends it. The shell completes the start inline.</summary>
        public void EndNext()
        {
            var (work, done) = _held.Dequeue();
            done.SetResult(work());
        }
    }

    /// <summary>
    /// No synchronization context, so the end of a held start runs inline in
    /// <see cref="HeldStarts.EndNext"/>, as it runs on the UI thread in the app. xUnit's own context
    /// would post it to another thread.
    /// </summary>
    private sealed class NoSynchronizationContext : IDisposable
    {
        private readonly SynchronizationContext? _previous = SynchronizationContext.Current;

        public NoSynchronizationContext() => SynchronizationContext.SetSynchronizationContext(null);

        public void Dispose() => SynchronizationContext.SetSynchronizationContext(_previous);
    }

    #endregion
}
