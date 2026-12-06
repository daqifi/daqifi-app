using System.ComponentModel;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #838: the phone had two channel selections that disagreed. The Live Graph's "Channels to stream"
/// picker decided what streamed, the Channels tab's ACTIVE state was ignored, and Start overwrote
/// it with the picker's set. Now both screens show and change the channels' own IsActive, and Start
/// streams exactly that set without changing it.
/// </summary>
/// <remarks>
/// Below the view-models everything is real, as in <c>MobileShellChannelIdentityTests</c>: the
/// app's device wrapper over a real Core device on a silent transport, with channels populated by
/// Core's own status handling. The Channels tab is the real <see cref="ChannelsPaneViewModel"/>,
/// opened after the connect so its constructor builds the tiles from the device the shell listed.
/// In the <c>ConnectionManager</c> singleton collection because the shell's adopt step registers
/// the device there.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellOneChannelSelectionTests : IDisposable
{
    private const int AnalogPorts = 4;
    private const string AdcEnableCommand = "ENAble:VOLTage:DC";

    private readonly CapturingTransport _transport = new();
    private readonly CoreStreamingDevice _core;
    private readonly ShellTestDevice _device;
    private readonly MobileShellViewModel _shell = new();
    private readonly ChannelsPaneViewModel _channelsTab;
    private ProfilesPaneViewModel? _profilesTab;

    public MobileShellOneChannelSelectionTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _shell.PostToUiThread = action => action();
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = AnalogPorts, AnalogInRes = 65535 });

        // A serial number, so a profile saved from this device matches it again on activation.
        _device = new ShellTestDevice("One selection test device") { DeviceSerialNo = "SHELL-838" };
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);
        // No dispatcher runs in the test project: announce each channel change inline.
        _device.MarshalChannelNotification = notify => notify();

        _transport.ClearSent();
        _device.AdoptInto(_shell);
        Assert.Equal(AnalogPorts, _shell.Channels.Count);
        _channelsTab = new ChannelsPaneViewModel();
        Assert.Equal(AnalogPorts, _channelsTab.AnalogInputs.Count);
    }

    public void Dispose()
    {
        // The profiles live in the process-wide LoggingManager; leave none for the next test.
        foreach (var profile in LoggingManager.Instance.SubscribedProfiles.ToList())
        {
            profile.IsProfileActive = false;
            try { LoggingManager.Instance.UnsubscribeProfile(profile); } catch { /* best-effort cleanup */ }
        }
        foreach (var channel in _device.DataChannels.Where(c => c.IsActive).ToList())
        {
            try { LoggingManager.Instance.Unsubscribe(channel); } catch { /* best-effort cleanup */ }
        }
        _profilesTab?.Cleanup();
        _channelsTab.Dispose();
        _shell.Dispose();
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
    }

    /// <summary>
    /// The connect default is the desktop's: the connect enables nothing, and both screens show the
    /// set the device has. The picker used to show every input checked while the Channels tab read
    /// 0 / 4 ACTIVE.
    /// </summary>
    [Fact]
    public void After_the_connect_both_screens_show_the_same_set_and_no_channel_was_enabled()
    {
        Assert.All(_shell.Channels, toggle => Assert.False(toggle.IsSelected));
        Assert.All(_channelsTab.AnalogInputs, tile => Assert.False(tile.IsActive));
        Assert.Equal(0, _channelsTab.ActiveAnalogCount);
        Assert.DoesNotContain(AdcEnableCommand, _transport.SentText, StringComparison.Ordinal);
    }

    /// <summary>The reported steps: tap AI1 on the Channels tab, then Start on the Live Graph.</summary>
    [Fact]
    public void A_tap_on_the_Channels_tab_shows_in_the_picker_and_is_what_Start_streams()
    {
        var announced = WatchSelection(_shell.Channels[1]);

        _channelsTab.ToggleChannelCommand.Execute(Tile(1));

        Assert.True(announced(), "The picker was not told that AI1 changed.");
        Assert.Equal([1], SelectedInPicker());
        Assert.Equal(1, _channelsTab.ActiveAnalogCount);

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
        Assert.Equal("AI1", Assert.Single(_shell.Series).Name);
        Assert.StartsWith("Streaming 1 channel(s)", _shell.Status, StringComparison.Ordinal);
    }

    [Fact]
    public void A_check_in_the_picker_shows_on_the_Channels_tab()
    {
        _shell.Channels[2].IsSelected = true;

        Assert.True(Tile(2).IsActive);
        Assert.Equal([2], ActiveAnalogIndexes());

        _shell.Channels[2].IsSelected = false;

        Assert.False(Tile(2).IsActive);
        Assert.Empty(ActiveAnalogIndexes());
    }

    [Fact]
    public void All_and_None_in_the_picker_change_the_Channels_tab_too()
    {
        _shell.SelectAllChannelsCommand.Execute(null);

        Assert.All(_channelsTab.AnalogInputs, tile => Assert.True(tile.IsActive));

        _shell.SelectNoChannelsCommand.Execute(null);

        Assert.All(_channelsTab.AnalogInputs, tile => Assert.False(tile.IsActive));
    }

    /// <summary>
    /// The reported overwrite: Start used to enable the picker's set, so the Channels tab read
    /// 4 / 4 ACTIVE after it. The set must be the same during the stream and after it.
    /// </summary>
    [Fact]
    public void Start_streams_the_active_set_and_does_not_change_it()
    {
        _channelsTab.ToggleChannelCommand.Execute(Tile(0));
        _channelsTab.ToggleChannelCommand.Execute(Tile(3));

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
        Assert.Equal([0, 3], ActiveAnalogIndexes());
        Assert.Equal(["AI0", "AI3"], _shell.Series.Select(s => s.Name));
        Assert.Equal([0, 3], SelectedInPicker());

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.Equal([0, 3], ActiveAnalogIndexes());
    }

    [Fact]
    public void Start_with_no_channel_active_enables_nothing_and_says_so()
    {
        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.Equal("Select at least one channel to stream.", _shell.Status);
        Assert.Empty(ActiveAnalogIndexes());
        Assert.DoesNotContain(AdcEnableCommand, _transport.SentText, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same defect through a profile, seen on the A16: a profile with AI0 and AI1 at 10 Hz set
    /// the rate, but the picker kept every input checked and Start streamed all of them at 10 Hz. An
    /// activated profile's channels are now exactly what the picker shows and what Start streams.
    /// </summary>
    [Fact]
    public async Task An_activated_profile_s_channels_are_what_the_picker_shows_and_Start_streams()
    {
        _profilesTab = new ProfilesPaneViewModel();
        _shell.Channels[0].IsSelected = true;
        _shell.Channels[1].IsSelected = true;
        _shell.SampleRate = 10;
        var before = LoggingManager.Instance.SubscribedProfiles.ToList();
        _profilesTab.NewProfileName = "AI0 and AI1 at 10 Hz";
        _profilesTab.SaveCurrentSettingsCommand.Execute(null);
        var profile = LoggingManager.Instance.SubscribedProfiles.Except(before).Single();
        // The phone's state in the report: every input checked, and another rate.
        _shell.SelectAllChannelsCommand.Execute(null);
        _shell.SampleRate = 100;

        await _profilesTab.ActivateProfileCommand.ExecuteAsync(profile);

        Assert.Equal([0, 1], SelectedInPicker());
        Assert.Equal([0, 1], _channelsTab.AnalogInputs.Where(t => t.IsActive).Select(t => t.Channel.Index));
        Assert.Equal(10, _shell.SampleRate);

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
        Assert.Equal(["AI0", "AI1"], _shell.Series.Select(s => s.Name));
        Assert.Equal("Streaming 2 channel(s) @ 10 Hz", _shell.Status);
    }

    /// <summary>The picker shows the channel's current name, so a rename on the Channels tab shows there too.</summary>
    [Fact]
    public void A_rename_on_the_Channels_tab_shows_in_the_picker()
    {
        Analog(3).Name = "Temp";

        Assert.Equal("Temp", _shell.Channels[3].Name);
    }

    /// <summary>
    /// Core holds a channel change behind another operation (right after a connect, behind its
    /// status read) and records it only when it goes out. The box shows the device's state, so it
    /// stays clear until then, and checks when the device announces the change.
    /// </summary>
    [Fact]
    public async Task A_check_that_Core_holds_shows_when_it_lands()
    {
        var toggle = _shell.Channels[0];
        var landed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        toggle.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChannelToggle.IsSelected) && toggle.IsSelected) { landed.TrySetResult(); }
        };
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = _core.RunExclusiveAsync(async _ =>
        {
            holding.TrySetResult();
            await release.Task.ConfigureAwait(false);
        });
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            toggle.IsSelected = true;
            Assert.False(toggle.IsSelected, "The enable went out at once, so nothing was held.");
        }
        finally
        {
            release.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await landed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Tile(0).IsActive);
    }

    private IChannel Analog(int index) =>
        _device.DataChannels.Single(c => c.Type == ChannelType.Analog && c.Index == index);

    private ChannelTileViewModel Tile(int index) =>
        _channelsTab.AnalogInputs.Single(t => ReferenceEquals(t.Channel, Analog(index)));

    private int[] SelectedInPicker() =>
        _shell.Channels.Where(t => t.IsSelected).Select(t => t.Index).ToArray();

    private int[] ActiveAnalogIndexes() =>
        _device.DataChannels
            .Where(c => c.Type == ChannelType.Analog && !c.IsOutput && c.IsActive)
            .Select(c => c.Index)
            .OrderBy(i => i)
            .ToArray();

    /// <summary>Returns a check that reads whether <paramref name="toggle"/> announced a selection change.</summary>
    private static Func<bool> WatchSelection(INotifyPropertyChanged toggle)
    {
        var raised = false;
        toggle.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(ChannelToggle.IsSelected);
        return () => raised;
    }
}
