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

    private readonly MobileShellViewModel _shell = new();
    private readonly CapturingTransport _transport = new();
    private readonly CoreStreamingDevice _core;
    private readonly ShellTestDevice _device;
    private ChannelsPaneViewModel? _channelsTab;
    private ProfilesPaneViewModel? _profilesTab;

    public MobileShellStreamChangeRestartTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _shell.PostToUiThread = action => action();
        _shell.WatchdogClock = new ManualClock();

        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = AnalogPorts,
            AnalogInRes = 65535,
            DigitalPortNum = 2,
        });
        _device = new ShellTestDevice("Stream change test device");
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);
        _device.DeviceSerialNo = Serial;   // after the sync, so a saved profile matches this device again
        _device.MarshalChannelNotification = notify => notify();
        _device.AdoptInto(_shell);
        Assert.Equal(AnalogPorts, _shell.Channels.Count);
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
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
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

        await WaitUntil(() => _shell.IsStreaming);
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

        await WaitUntil(() => _shell.IsStreaming);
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
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? hold = null;
        void HoldTheDevice()
        {
            if (hold != null || _shell.IsStreaming) { return; }   // only for this shell's stop
            hold = _core.RunExclusiveAsync(async _ =>
            {
                holding.TrySetResult();
                await release.Task.ConfigureAwait(false);
            });
            Assert.True(holding.Task.Wait(SendTimeout), "Arrangement: the device was not held.");
        }

        MobileShellViewModel.StreamingStopped += HoldTheDevice;
        try
        {
            ChannelsTab.ToggleChannelCommand.Execute(AnalogTile(1));

            Assert.NotNull(hold);
            Assert.False(_shell.IsStreaming, "The stream started again before the change went out.");
            Assert.StartsWith("Waiting for the device to take the channel change.", _shell.Status, StringComparison.Ordinal);
            whileWaiting();
        }
        finally
        {
            MobileShellViewModel.StreamingStopped -= HoldTheDevice;
            release.TrySetResult();
            if (hold != null) { await hold.WaitAsync(SendTimeout); }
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
        Assert.Equal("Select at least one channel to stream.", _shell.Status);
        Assert.True(_transport.WaitForSentText("SYSTem:StopStreamData", SendTimeout));
        Assert.DoesNotContain("SYSTem:StartStreamData", _transport.SentText, StringComparison.Ordinal);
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
            Assert.StartsWith("The channels did not change, because the stream did not stop.", _shell.Status, StringComparison.Ordinal);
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
        Assert.Equal("Select at least one channel to stream.", _shell.Status);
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

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + SendTimeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the condition.");
            await Task.Delay(20);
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
