using System.ComponentModel;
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
/// #838: the phone had two channel selections that disagreed. The Live Graph's "Channels to stream"
/// picker decided what streamed, the Channels tab's ACTIVE state was ignored, and Start overwrote
/// it with the picker's set. Now both screens show and change the channels' own IsActive, the
/// connect turns every analog input on through that same state, and Start streams exactly the
/// active inputs without changing them.
/// </summary>
/// <remarks>
/// Below the view-models everything is real, as in <c>MobileShellChannelIdentityTests</c>: the
/// app's device wrapper over a real Core device on a silent transport, with channels populated by
/// Core's own status handling. The Channels tab is the real <see cref="ChannelsPaneViewModel"/>,
/// opened after the connect so its constructor builds the tiles from the device the shell listed,
/// and profiles go through the real <see cref="ProfilesPaneViewModel"/>. In the
/// <c>ConnectionManager</c> singleton collection because the shell's adopt step registers the
/// device there.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellOneChannelSelectionTests : IDisposable
{
    private const int AnalogPorts = 4;
    private const int DigitalPorts = 2;
    private const string Serial = "SHELL-838";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly List<(CapturingTransport Transport, CoreStreamingDevice Core)> _cores = [];
    private readonly MobileShellViewModel _shell = new() { StreamingFrequencyMemory = TestSettings.Private(), ChannelSets = new() };
    private readonly ManualClock _clock = new();
    private CoreStreamingDevice _core;
    private ShellTestDevice _device;
    private ChannelsPaneViewModel? _channelsTab;
    private ProfilesPaneViewModel? _profilesTab;

    public MobileShellOneChannelSelectionTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _shell.PostToUiThread = action => action();
        _shell.WatchdogClock = _clock;
        (_core, _device) = NewDevice();
    }

    public void Dispose()
    {
        // The profiles live in the process-wide LoggingManager; leave none for the next test.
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
        foreach (var (transport, core) in _cores)
        {
            transport.CloseStream();
            core.Dispose();
            transport.Dispose();
        }
    }

    /// <summary>
    /// The connect default: every analog input on, through the shared state. The Channels tab reads
    /// 4 / 4 ACTIVE and every picker box is checked, so a fresh connect plus Start streams at once.
    /// </summary>
    [Fact]
    public void A_fresh_connect_turns_every_analog_input_on_and_both_screens_show_it()
    {
        Connect();

        Assert.All(_shell.Channels, toggle => Assert.True(toggle.IsSelected));
        Assert.All(ChannelsTab.AnalogInputs, tile => Assert.True(tile.IsActive));
        Assert.Equal(AnalogPorts, ChannelsTab.ActiveAnalogCount);

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
        Assert.StartsWith($"Streaming {AnalogPorts} channels @", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>The reported steps: change the set on the Channels tab, then Start on the Live Graph.</summary>
    [Fact]
    public void A_tap_on_the_Channels_tab_shows_in_the_picker_and_is_what_Start_streams()
    {
        Connect();
        ChannelsTab.ClearAllCommand.Execute(null);
        var announced = WatchSelection(_shell.Channels[1]);

        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));

        Assert.True(announced(), "The picker was not told that AI1 changed.");
        Assert.Equal([1], SelectedInPicker());
        Assert.Equal(1, ChannelsTab.ActiveAnalogCount);

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
        Assert.Equal("AI1", Assert.Single(_shell.Series).Name);
        Assert.StartsWith("Streaming 1 channel @", _shell.Status, StringComparison.Ordinal);
    }

    [Fact]
    public void A_box_in_the_picker_shows_on_the_Channels_tab()
    {
        Connect();

        _shell.Channels[2].IsSelected = false;

        Assert.False(AnalogTile(2).IsActive);
        Assert.Equal([0, 1, 3], ActiveAnalogIndexes());

        _shell.Channels[2].IsSelected = true;

        Assert.True(AnalogTile(2).IsActive);
        Assert.Equal([0, 1, 2, 3], ActiveAnalogIndexes());
    }

    [Fact]
    public void None_and_All_in_the_picker_change_the_Channels_tab_too()
    {
        Connect();

        _shell.SelectNoChannelsCommand.Execute(null);

        Assert.All(ChannelsTab.AnalogInputs, tile => Assert.False(tile.IsActive));

        _shell.SelectAllChannelsCommand.Execute(null);

        Assert.All(ChannelsTab.AnalogInputs, tile => Assert.True(tile.IsActive));
    }

    /// <summary>
    /// The reported overwrite: Start used to enable the picker's set, so the Channels tab read
    /// 16 / 16 ACTIVE after it. The set must be the same during the stream and after it.
    /// </summary>
    [Fact]
    public void Start_streams_the_active_set_and_does_not_change_it()
    {
        Connect();
        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));
        ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(2));

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
        Assert.Equal([0, 3], ActiveAnalogIndexes());
        Assert.Equal(["AI0", "AI3"], _shell.Series.Select(s => s.Name));
        Assert.Equal([0, 3], SelectedInPicker());

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.Equal([0, 3], ActiveAnalogIndexes());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Empty_start_explains_the_missing_input_until_a_channel_is_selected(bool record)
    {
        // No device connected before, so the card holds the first-use steps (#1270).
        Assert.Equal("CONNECT A NEW NYQUIST", _shell.PlotPlaceholderTitle);
        Assert.Equal(MobileShellViewModel.NoDevicePlotDetail, _shell.PlotPlaceholderDetail);
        Connect();
        _shell.RecordStream = record;
        Assert.Equal("NO CHANNELS STREAMING", _shell.PlotPlaceholderTitle);
        Assert.NotEqual(MobileShellViewModel.NoDevicePlotDetail, _shell.PlotPlaceholderDetail);
        _shell.SelectNoChannelsCommand.Execute(null);

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.Equal("Select at least one input below or on the Channels tab.", _shell.Status);
        Assert.Empty(ActiveAnalogIndexes());
        Assert.True(_shell.ShowChannelSelectionHint);

        _shell.RefreshChannelSelectionHint();
        Assert.True(_shell.ShowChannelSelectionHint);

        _shell.Channels[1].IsSelected = true;
        Assert.False(_shell.ShowChannelSelectionHint);
        Assert.DoesNotContain("Select at least", _shell.Status, StringComparison.Ordinal);

        _shell.SelectNoChannelsCommand.Execute(null);
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.ShowChannelSelectionHint);
        ChannelsTab.ToggleChannelCommand.Execute(DigitalTile(0));
        _shell.RefreshChannelSelectionHint();
        Assert.False(_shell.ShowChannelSelectionHint);
    }

    [Fact]
    public void An_output_alone_cannot_record_and_leaves_the_pin_selected()
    {
        Connect();
        _shell.SelectNoChannelsCommand.Execute(null);
        ChannelsTab.ToggleChannelCommand.Execute(DigitalTile(0));
        var pin = Digital(0);
        pin.IsOutput = true;
        Assert.True(pin.IsActive);
        Assert.True(pin.IsOutput);
        _shell.RecordStream = true;
        _shell.StreamToggleCommand.Execute(null);
        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal("Select at least one input below or on the Channels tab.", _shell.Status);
        Assert.True(pin.IsActive);
        Assert.True(pin.IsOutput);
    }

    /// <summary>
    /// Review of PR #841: a digital input the Channels tab turned on is part of the active set. With
    /// every analog input off, Start said "Select at least one channel" over an ACTIVE DIO0. It
    /// must stream it, count its samples, and not judge the stream as having no channels.
    /// </summary>
    [Fact]
    public void A_digital_input_alone_streams()
    {
        Connect();
        _shell.SelectNoChannelsCommand.Execute(null);
        ChannelsTab.ToggleChannelCommand.Execute(DigitalTile(0));

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
        Assert.StartsWith("Streaming 1 channel @", _shell.Status, StringComparison.Ordinal);
        Assert.Equal("DIO0", Assert.Single(_shell.Series).Name);   // the live plot draws it too (#1313)
        Digital(0).ActiveSample = new DataSample { Value = 1, TimestampTicks = 1 };
        Assert.Equal(1, _shell.TotalSamples);

        // A whole silent window with DIO0 active is a dead link, not "no channels are enabled".
        for (var i = 0; i < 200 && _shell.IsConnected; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(50));
            _shell.PollActiveSamples();
        }
        Assert.DoesNotContain("no channels are enabled", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>Review of PR #841: with AI0 and DIO0 active, the start summary counts both.</summary>
    [Fact]
    public void An_analog_and_a_digital_input_both_stream_and_both_are_plotted()
    {
        Connect();
        _shell.SelectNoChannelsCommand.Execute(null);
        _shell.Channels[0].IsSelected = true;
        ChannelsTab.ToggleChannelCommand.Execute(DigitalTile(0));

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
        Assert.StartsWith("Streaming 2 channels @", _shell.Status, StringComparison.Ordinal);
        Assert.Equal(["AI0", "DIO0"], _shell.Series.Select(s => s.Name));
        Digital(0).ActiveSample = new DataSample { Value = 1, TimestampTicks = 1 };
        Analog(0).ActiveSample = new DataSample { Value = 2, TimestampTicks = 2 };
        Assert.Equal(2, _shell.TotalSamples);
    }

    /// <summary>
    /// DIO0 shares index 0 with AI0. With both streaming, a DIO0 sample is counted but must never
    /// be drawn on the AI0 trace: each series holds the values of its own input only.
    /// </summary>
    [Fact]
    public void With_AI0_and_DIO0_streaming_each_has_its_own_trace_and_both_are_counted()
    {
        Connect();
        _shell.SelectNoChannelsCommand.Execute(null);
        _shell.Channels[0].IsSelected = true;
        ChannelsTab.ToggleChannelCommand.Execute(DigitalTile(0));
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");

        Digital(0).ActiveSample = new DataSample { Value = 1, TimestampTicks = 1 };
        Analog(0).ActiveSample = new DataSample { Value = 2.5, TimestampTicks = 2 };
        _clock.Advance(TimeSpan.FromMilliseconds(50));
        _shell.PollActiveSamples();

        Assert.Equal(["AI0", "DIO0"], _shell.Series.Select(s => s.Name));
        Assert.Equal([2.5], Points(_shell.Series[0]));
        Assert.Equal([1], Points(_shell.Series[1]));
        Assert.Equal(2, _shell.TotalSamples);

        static double[] Points(Daqifi.Avalonia.Services.ChannelSeries series)
        {
            var points = new double[series.Capacity];
            return points[..series.CopyTo(points, new double[series.Capacity])];
        }
    }

    /// <summary>
    /// The same defect through a profile, seen on the A16: a profile with AI0 and AI1 at 10 Hz set
    /// the rate, but the picker kept every input checked and Start streamed all of them at 10 Hz. An
    /// activated profile's channels are now exactly what the picker shows and what Start streams.
    /// </summary>
    [Fact]
    public async Task An_activated_profile_s_channels_are_what_the_picker_shows_and_Start_streams()
    {
        Connect();
        var profile = CaptureAi0AndAi1At10Hz();
        // The phone's state in the report: every input checked, and another rate.
        _shell.SelectAllChannelsCommand.Execute(null);
        _shell.SampleRate = 100;

        await ProfilesTab.ActivateProfileCommand.ExecuteAsync(profile);

        Assert.Equal([0, 1], SelectedInPicker());
        Assert.Equal([0, 1], ChannelsTab.AnalogInputs.Where(t => t.IsActive).Select(t => t.Channel.Index));
        Assert.Equal(10, _shell.SampleRate);

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
        Assert.Equal(["AI0", "AI1"], _shell.Series.Select(s => s.Name));
        Assert.Equal("Streaming 2 channels @ 10 Hz", _shell.Status);
    }

    /// <summary>
    /// An active profile that applies when the board connects again (#829) wins over the connect
    /// default: the picker shows the profile's channels, not every input.
    /// </summary>
    [Fact]
    public async Task An_active_profile_that_applies_on_reconnect_wins_over_the_connect_default()
    {
        Connect();
        var profile = CaptureAi0AndAi1At10Hz();
        await ProfilesTab.ActivateProfileCommand.ExecuteAsync(profile);

        // The same board connects again: a new device object with the same serial number.
        (_core, _device) = NewDevice();
        _device.AdoptInto(_shell);

        Assert.Equal([0, 1], SelectedInPicker());
        Assert.Equal([0, 1], ActiveAnalogIndexes());

        _shell.StreamToggleCommand.Execute(null);

        Assert.Equal("Streaming 2 channels @ 10 Hz", _shell.Status);
    }

    /// <summary>
    /// Core holds the connect default behind another operation (on the bench, the connect's own
    /// status read) and records it only when it goes out. A tap on Start in that window must not
    /// stream a set that is not on yet: it waits, and the stream starts when the channels land.
    /// </summary>
    [Fact]
    public async Task Start_tapped_before_the_connect_default_lands_starts_when_it_lands()
    {
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = _core.RunExclusiveAsync(async _ =>
        {
            holding.TrySetResult();
            await release.Task.ConfigureAwait(false);
        });
        await holding.Task.WaitAsync(Patience);

        try
        {
            Connect();
            Assert.False(_shell.Channels[0].IsSelected, "The enable went out at once, so nothing was held.");

            _shell.StreamToggleCommand.Execute(null);

            Assert.False(_shell.IsStreaming, "Start streamed a set the connect default had not turned on yet.");
            Assert.Equal("Turning on the channels. Streaming starts when they are on.", _shell.Status);
        }
        finally
        {
            release.TrySetResult();
            await operation.WaitAsync(Patience);
        }

        // The start sets the status last.
        await Eventually.True(() => _shell.IsStreaming && _shell.Status.StartsWith("Streaming", StringComparison.Ordinal));
        Assert.All(_shell.Channels, toggle => Assert.True(toggle.IsSelected));
        Assert.StartsWith($"Streaming {AnalogPorts} channels @", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>
    /// Review of PR #841: a board that holds the connect default and announces nothing more left a
    /// queued Start saying "Streaming starts when they are on" for ever. When the window ends, the
    /// queued Start runs with what is active, and here nothing is, so it says so.
    /// </summary>
    [Fact]
    public async Task A_queued_Start_runs_when_the_window_ends_even_if_the_default_never_lands()
    {
        var release = await HoldTheDeviceAsync(_core);
        try
        {
            Connect();
            _shell.StreamToggleCommand.Execute(null);
            Assert.Equal("Turning on the channels. Streaming starts when they are on.", _shell.Status);

            _clock.Advance(ConnectDefault.Window);
            _clock.FireTimers();

            Assert.False(_shell.IsStreaming);
            Assert.Equal("Select at least one input below or on the Channels tab.", _shell.Status);
        }
        finally
        {
            await release();
        }
    }

    /// <summary>The demo starts by itself, so a start that waits must not become a recording. A tap on Start can.</summary>
    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 0)]
    public async Task A_queued_preview_never_records(bool tapsStart, bool logsToDevice, int recordings)
    {
        var recorder = new MobileShellStartOffUiThreadTests.CountingRecorder();
        _shell.Recorder = recorder;
        var release = await HoldTheDeviceAsync(_core);
        try
        {
            Connect();
            _shell.RecordStream = true;
            _shell.RestartStreamAsPreview();
            Assert.Equal("Turning on the channels. Streaming starts when they are on.", _shell.Status);
            if (tapsStart) { _shell.StreamToggleCommand.Execute(null); }
            if (logsToDevice)
            {
                // The way of the app needs a device on USB.
                typeof(Daqifi.Desktop.Device.AbstractStreamingDevice).GetProperty(nameof(_device.Mode))!
                    .GetSetMethod(nonPublic: true)!.Invoke(_device, [Daqifi.Desktop.Device.DeviceMode.LogToDevice]);
            }
        }
        finally
        {
            await release();
        }

        await Eventually.True(() => SelectedInPicker().Length == AnalogPorts);
        if (!logsToDevice)
        {
            // The start sets the status last.
            await Eventually.True(() => _shell.IsStreaming
                && _shell.Status.StartsWith(tapsStart ? "Waiting for the first sample" : "Streaming", StringComparison.Ordinal));
        }
        Assert.Equal(!logsToDevice, _shell.IsStreaming);
        Assert.False(_shell.IsLoggingToDevice);
        Assert.Equal(recordings, recorder.Starts);
    }

    /// <summary>
    /// Review of PR #841: a Start queued for one connection must not run on the next. A reconnect
    /// before the window ends cancels it.
    /// </summary>
    [Fact]
    public async Task A_reconnect_before_the_window_ends_cancels_the_queued_Start()
    {
        var release = await HoldTheDeviceAsync(_core);
        try
        {
            Connect();
            _shell.StreamToggleCommand.Execute(null);
            Assert.False(_shell.IsStreaming);

            (_core, _device) = NewDevice();
            Connect();
            _clock.Advance(ConnectDefault.Window);
            _clock.FireTimers();

            Assert.False(_shell.IsStreaming, "The Start queued on the first connection ran on the second.");
            Assert.StartsWith("Connected:", _shell.Status, StringComparison.Ordinal);
        }
        finally
        {
            await release();
        }
    }

    /// <summary>A box the user changes replaces the connect default, so the Start that waited for it does not run.</summary>
    [Fact]
    public async Task A_box_changed_by_hand_cancels_the_queued_Start()
    {
        var release = await HoldTheDeviceAsync(_core);
        try
        {
            Connect();
            _shell.StreamToggleCommand.Execute(null);

            _shell.Channels[0].IsSelected = true;   // still off: Core holds the default

            // No start comes any more, so the status must not promise one.
            Assert.Equal("The channels changed. Tap Start to stream.", _shell.Status);
        }
        finally
        {
            await release();
        }
        await Eventually.True(() => SelectedInPicker().Length == AnalogPorts);
        _clock.Advance(ConnectDefault.Window);
        _clock.FireTimers();

        Assert.False(_shell.IsStreaming, "The queued Start ran after the user changed the set.");
    }

    [Fact]
    public async Task A_disconnect_cancels_the_queued_Start_and_its_timer()
    {
        var release = await HoldTheDeviceAsync(_core);
        try
        {
            Connect();
            _shell.StreamToggleCommand.Execute(null);
            Assert.Equal(1, _clock.LiveTimers);

            _shell.DisconnectCommand.Execute(null);

            Assert.Equal(0, _clock.LiveTimers);
        }
        finally
        {
            await release();
        }
        Assert.False(_shell.IsStreaming);
        Assert.StartsWith("Disconnected from", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>The timer can be late. A tap after the window does not wait for it.</summary>
    [Fact]
    public async Task Start_tapped_after_the_window_does_not_wait()
    {
        var release = await HoldTheDeviceAsync(_core);
        try
        {
            Connect();
            _clock.Advance(ConnectDefault.Window);

            _shell.StreamToggleCommand.Execute(null);

            Assert.Equal("Select at least one input below or on the Channels tab.", _shell.Status);
        }
        finally
        {
            await release();
        }
    }

    /// <summary>
    /// The Start runs in a posted callback. A device that leaves between the post and the callback
    /// must not be started, and neither must the one that replaced it.
    /// </summary>
    [Fact]
    public async Task A_posted_Start_does_not_run_on_the_next_device()
    {
        var posted = await PostTheQueuedStartAsync();

        (_core, _device) = NewDevice();
        Connect();
        while (posted.TryDequeue(out var action)) { action(); }

        Assert.False(_shell.IsStreaming, "The Start of the first device ran on the second.");
    }

    /// <summary>Review of PR #1363: a box changed between the post and the callback cancels the Start too.</summary>
    [Fact]
    public async Task A_box_changed_by_hand_cancels_a_posted_Start()
    {
        var posted = await PostTheQueuedStartAsync();
        await Eventually.True(() => SelectedInPicker().Length == AnalogPorts);

        _shell.Channels[0].IsSelected = false;
        while (posted.TryDequeue(out var action)) { action(); }

        Assert.False(_shell.IsStreaming, $"A set the user changed started with no new tap ({_shell.Status}).");
        Assert.Equal([1, 2, 3], SelectedInPicker());
    }

    /// <summary>
    /// Review of PR #1370: Core syncs the channel list on its own thread, also while Start reads it.
    /// With a list that was cleared and filled, about 1 start in 25 failed here. Each start asks the
    /// board first, which takes 0.3 s.
    /// </summary>
    [Fact]
    public async Task Start_streams_all_channels_while_Core_syncs_the_list()
    {
        Connect();
        using var stop = new CancellationTokenSource();
        var syncing = Task.Run(() => { while (!stop.IsCancellationRequested) { _device.SyncFromCore(_core); } });
        try
        {
            for (var i = 0; i < 100; i++)
            {
                _shell.StreamToggleCommand.Execute(null);
                Assert.StartsWith($"Streaming {AnalogPorts} channels @", _shell.Status, StringComparison.Ordinal);
                _shell.StreamToggleCommand.Execute(null);
            }
        }
        finally
        {
            stop.Cancel();
            await syncing.WaitAsync(Patience);
        }
    }

    /// <summary>Taps Start while Core holds the default, lets the default land, and returns the posted callbacks, not run yet.</summary>
    private async Task<System.Collections.Concurrent.ConcurrentQueue<Action>> PostTheQueuedStartAsync()
    {
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var release = await HoldTheDeviceAsync(_core);
        try
        {
            Connect();
            _shell.StreamToggleCommand.Execute(null);
            _shell.PostToUiThread = posted.Enqueue;
        }
        finally
        {
            await release();
        }
        await Eventually.True(() => !posted.IsEmpty);
        return posted;
    }

    /// <summary>The picker shows the channel's current name, so a rename on the Channels tab shows there too.</summary>
    [Fact]
    public void A_rename_on_the_Channels_tab_shows_in_the_picker()
    {
        Connect();

        Analog(3).Name = "Temp";

        Assert.Equal("Temp", _shell.Channels[3].Name);
    }

    private ChannelsPaneViewModel ChannelsTab => _channelsTab ??= new ChannelsPaneViewModel();

    private ProfilesPaneViewModel ProfilesTab => _profilesTab ??= new ProfilesPaneViewModel();

    private (CoreStreamingDevice Core, ShellTestDevice Device) NewDevice()
    {
        var transport = new CapturingTransport();
        var core = new TestCoreDevice("core", transport, NullLogger.Instance);
        _cores.Add((transport, core));
        core.Connect();
        core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = AnalogPorts,
            AnalogInRes = 65535,
            DigitalPortNum = DigitalPorts,
        });

        // A serial number, so a profile saved from this device matches it again on activation.
        var device = new ShellTestDevice("One selection test device");
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        device.AttachCore(core);
        device.SyncFromCore(core);
        device.DeviceSerialNo = Serial;   // after the sync, which takes Core's (empty) serial
        return (core, device);
    }

    private void Connect()
    {
        _device.AdoptInto(_shell);
        Assert.Equal(AnalogPorts, _shell.Channels.Count);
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

    private IChannel Digital(int index) =>
        _device.DataChannels.Single(c => c.Type == ChannelType.Digital && c.Index == index);

    private ChannelTileViewModel AnalogTile(int index) =>
        ChannelsTab.AnalogInputs.Single(t => ReferenceEquals(t.Channel, Analog(index)));

    private ChannelTileViewModel DigitalTile(int index) =>
        ChannelsTab.DigitalInputs.Single(t => ReferenceEquals(t.Channel, Digital(index)));

    private int[] SelectedInPicker() =>
        _shell.Channels.Where(t => t.IsSelected).Select(t => t.Index).ToArray();

    private int[] ActiveAnalogIndexes() =>
        _device.DataChannels
            .Where(c => c.Type == ChannelType.Analog && !c.IsOutput && c.IsActive)
            .Select(c => c.Index)
            .OrderBy(i => i)
            .ToArray();

    /// <summary>Holds <paramref name="core"/> with an exclusive operation, the kind Core parks other commands behind.</summary>
    /// <returns>A call that ends the hold and waits for the operation to finish.</returns>
    private static async Task<Func<Task>> HoldTheDeviceAsync(CoreStreamingDevice core)
    {
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = core.RunExclusiveAsync(async _ =>
        {
            holding.TrySetResult();
            await release.Task.ConfigureAwait(false);
        });
        await holding.Task.WaitAsync(Patience);
        return async () =>
        {
            release.TrySetResult();
            await operation.WaitAsync(Patience);
        };
    }

    /// <summary>Returns a check that reads whether <paramref name="toggle"/> announced a selection change.</summary>
    private static Func<bool> WatchSelection(INotifyPropertyChanged toggle)
    {
        var raised = false;
        toggle.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(ChannelToggle.IsSelected);
        return () => raised;
    }
}
