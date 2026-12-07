using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #835: the Live Graph empty states were text only, so from a fresh connect a user needed
/// the Channels tab, a channel tile, and the LOGGING switch to see a trace. The empty states now
/// offer the next step as a button. These tests pin what each button's command does.
/// </summary>
/// <remarks>
/// Which button shows in which state is pinned end to end by the HeadlessBench
/// <c>--scripted first-live-trace</c> state (row LIVE-FIRST), which CI runs: it clicks the real
/// buttons and checks each one is shown in its own state and hidden in the others.
/// <para>In <see cref="ConnectionManagerSingletonCollection"/> for the reason given on
/// <c>DroppedDeviceSessionStopTests</c>: the <see cref="DaqifiViewModel.IsLogging"/> setter writes
/// the process-wide <see cref="LoggingManager"/>, and <c>App.InitializeMobile()</c> gives it the
/// database it writes the session to.</para>
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class LiveGraphEmptyStateActionTests : IDisposable
{
    private readonly DaqifiViewModel _viewModel;

    public LiveGraphEmptyStateActionTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _viewModel = new DaqifiViewModel(new NullDialogService());
    }

    public void Dispose()
    {
        // LoggingManager is a process-wide singleton, so anything left behind here is handed to the
        // next test in this collection.
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        foreach (var channel in LoggingManager.Instance.SubscribedChannels.ToList())
        {
            LoggingManager.Instance.Unsubscribe(channel);
        }
    }

    /// <summary>A connected device with analog inputs at <paramref name="indexes"/>, all off.</summary>
    private RecordingStreamingDevice AConnectedDevice(string serial, params int[] indexes)
    {
        var device = new RecordingStreamingDevice(serial);
        foreach (var index in indexes)
        {
            device.DataChannels.Add(new FakeChannel($"AI{index}", serial, index) { Active = false });
        }

        _viewModel.ConnectedDevices.Add(device);
        return device;
    }

    [Fact]
    public void ChooseChannels_OpensTheChannelsTab()
    {
        _viewModel.SelectedIndex = DaqifiViewModel.LiveGraphTabIndex;

        _viewModel.ChooseChannelsCommand.Execute(null);

        Assert.Equal(DaqifiViewModel.ChannelsTabIndex, _viewModel.SelectedIndex);
    }

    /// <summary>
    /// START does what the header's START does (#845): the device streams to the live plot, and no
    /// session opens.
    /// </summary>
    [Fact]
    public void StartLiveView_StartsAPreviewThatRecordsNothing()
    {
        var device = AConnectedDevice("Nq1-START", 0);

        _viewModel.StartLiveViewCommand.Execute(null);

        Assert.True(_viewModel.IsLogging);
        Assert.True(_viewModel.IsPreviewing);
        Assert.False(_viewModel.IsRecording);
        Assert.True(LoggingManager.Instance.Active);
        Assert.False(LoggingManager.Instance.IsRecording);
        Assert.Contains("InitializeStreaming", device.Commands);
    }

    /// <summary>A second START while a session runs must not start the devices again.</summary>
    [Fact]
    public void StartLiveView_WhileLogging_DoesNotStartAgain()
    {
        var device = AConnectedDevice("Nq1-AGAIN", 0);
        _viewModel.IsLogging = true;
        var starts = device.Commands.Count(c => c == "InitializeStreaming");

        _viewModel.StartLiveViewCommand.Execute(null);

        Assert.True(_viewModel.IsLogging);
        Assert.Equal(starts, device.Commands.Count(c => c == "InitializeStreaming"));
    }

    /// <summary>
    /// The one-click path. AI0 alone is enabled on the device and subscribed, the way a click on its
    /// Channels tile does it, and then a live preview starts (#845) — so its samples reach the live
    /// plot and no session is recorded.
    /// </summary>
    [Fact]
    public void StartWithFirstChannel_TurnsOnAi0OnlyAndStarts()
    {
        var device = AConnectedDevice("Nq1-AI0", 1, 0, 2);
        var ai0 = device.DataChannels.Single(c => c.Index == 0);

        _viewModel.StartWithFirstChannelCommand.Execute(null);

        Assert.Equal([ai0], device.AddedChannels);
        Assert.Equal([ai0], LoggingManager.Instance.SubscribedChannels);
        Assert.True(_viewModel.IsLogging);
        Assert.True(_viewModel.IsPreviewing);
        Assert.True(LoggingManager.Instance.Active);
        Assert.False(LoggingManager.Instance.IsRecording);
        Assert.Contains("InitializeStreaming", device.Commands);
        Assert.Equal(DaqifiViewModel.LiveGraphTabIndex, _viewModel.SelectedIndex);
    }

    /// <summary>The first device with an AI0 is used; a device with none is skipped.</summary>
    [Fact]
    public void StartWithFirstChannel_SkipsADeviceWithNoAi0()
    {
        var noAi0 = AConnectedDevice("Nq1-NO-AI0", 3);
        var withAi0 = AConnectedDevice("Nq1-HAS-AI0", 0);

        _viewModel.StartWithFirstChannelCommand.Execute(null);

        Assert.Empty(noAi0.AddedChannels);
        Assert.Equal([withAi0.DataChannels[0]], withAi0.AddedChannels);
        Assert.True(_viewModel.IsLogging);
    }

    /// <summary>An AI0 that the device already reports on is subscribed, not enabled a second time.</summary>
    [Fact]
    public void StartWithFirstChannel_DoesNotEnableAnActiveAi0Again()
    {
        var device = AConnectedDevice("Nq1-ON", 0);
        var ai0 = (FakeChannel)device.DataChannels[0];
        ai0.Active = true;

        _viewModel.StartWithFirstChannelCommand.Execute(null);

        Assert.Empty(device.AddedChannels);
        Assert.Equal([ai0], LoggingManager.Instance.SubscribedChannels);
        Assert.True(_viewModel.IsLogging);
    }

    /// <summary>With no AI0 anywhere, the button cannot keep its promise, so it opens the Channels tab.</summary>
    [Fact]
    public void StartWithFirstChannel_WithNoAi0_OpensTheChannelsTabAndDoesNotStart()
    {
        var device = AConnectedDevice("Nq1-ONLY-AI5", 5);
        _viewModel.SelectedIndex = DaqifiViewModel.LiveGraphTabIndex;

        _viewModel.StartWithFirstChannelCommand.Execute(null);

        Assert.Empty(device.AddedChannels);
        Assert.Empty(LoggingManager.Instance.SubscribedChannels);
        Assert.False(_viewModel.IsLogging);
        Assert.Equal(DaqifiViewModel.ChannelsTabIndex, _viewModel.SelectedIndex);
    }

    /// <summary>
    /// The Channels pane refuses channel changes during a session; this button must too, or a click
    /// would add a channel to a run that is already recording.
    /// </summary>
    [Fact]
    public void StartWithFirstChannel_WhileLogging_ChangesNoChannel()
    {
        var device = AConnectedDevice("Nq1-BUSY", 0);
        _viewModel.IsLogging = true;

        _viewModel.StartWithFirstChannelCommand.Execute(null);

        Assert.Empty(device.AddedChannels);
        Assert.Empty(LoggingManager.Instance.SubscribedChannels);
        Assert.True(_viewModel.IsLogging);
    }

    /// <summary>
    /// A device the user set to Log to Device, with no session. The empty state's start buttons
    /// promise live data, which only Stream to App delivers (review of #839).
    /// </summary>
    private RecordingStreamingDevice ALogToDeviceDevice(string serial, params int[] indexes)
    {
        var device = AConnectedDevice(serial, indexes);
        _viewModel.SelectedLoggingMode = "Log to Device";
        Assert.True(_viewModel.IsLogToDeviceMode);
        device.Commands.Clear();
        return device;
    }

    /// <summary>The checks shared by both start buttons in Log to Device mode: the app switched to
    /// Stream to App the visible way, the device streams, and no SD recording started.</summary>
    private void AssertSwitchedToStreamAndStreaming(RecordingStreamingDevice device)
    {
        Assert.Equal(["SwitchMode(StreamToApp)", "InitializeStreaming"], device.Commands);
        Assert.False(_viewModel.IsLogToDeviceMode);
        Assert.Equal(DaqifiViewModel.StreamToAppMode, _viewModel.SelectedLoggingMode);
        Assert.Equal(LoggingMode.Stream, LoggingManager.Instance.CurrentMode);
        Assert.True(_viewModel.IsLogging);
        Assert.True(LoggingManager.Instance.Active);
    }

    [Fact]
    public void StartLiveView_InLogToDeviceMode_SwitchesToStreamToAppAndNeverStartsAnSdRecording()
    {
        var device = ALogToDeviceDevice("Nq1-SD-START", 0);

        _viewModel.StartLiveViewCommand.Execute(null);

        AssertSwitchedToStreamAndStreaming(device);
    }

    [Fact]
    public void StartWithFirstChannel_InLogToDeviceMode_SwitchesToStreamToAppAndNeverStartsAnSdRecording()
    {
        var device = ALogToDeviceDevice("Nq1-SD-AI0", 0);

        _viewModel.StartWithFirstChannelCommand.Execute(null);

        AssertSwitchedToStreamAndStreaming(device);
        Assert.Equal([device.DataChannels[0]], device.AddedChannels);
    }

    /// <summary>A device that refuses the switch: the app stays in Log to Device and nothing starts.</summary>
    [Fact]
    public void StartLiveView_WhenTheSwitchIsRefused_StartsNothing()
    {
        var device = ALogToDeviceDevice("Nq1-SD-REFUSES", 0);
        device.Refusals["SwitchMode(StreamToApp)"] = new InvalidOperationException("refused");

        _viewModel.StartLiveViewCommand.Execute(null);

        Assert.DoesNotContain("StartSdCardLogging", device.Commands);
        Assert.DoesNotContain("InitializeStreaming", device.Commands);
        Assert.True(_viewModel.IsLogToDeviceMode);
        Assert.False(_viewModel.IsLogging);
        Assert.False(LoggingManager.Instance.Active);
    }

    [Fact]
    public void StartWithFirstChannel_WhenTheSwitchIsRefused_ChangesNoChannelAndStartsNothing()
    {
        var device = ALogToDeviceDevice("Nq1-SD-REFUSES-AI0", 0);
        device.Refusals["SwitchMode(StreamToApp)"] = new InvalidOperationException("refused");

        _viewModel.StartWithFirstChannelCommand.Execute(null);

        Assert.Empty(device.AddedChannels);
        Assert.Empty(LoggingManager.Instance.SubscribedChannels);
        Assert.DoesNotContain("StartSdCardLogging", device.Commands);
        Assert.True(_viewModel.IsLogToDeviceMode);
        Assert.False(_viewModel.IsLogging);
    }

    /// <summary>With no AI0 the button only opens the Channels tab: it must not change the mode either.</summary>
    [Fact]
    public void StartWithFirstChannel_WithNoAi0_LeavesLogToDeviceAlone()
    {
        var device = ALogToDeviceDevice("Nq1-SD-AI5", 5);

        _viewModel.StartWithFirstChannelCommand.Execute(null);

        Assert.Empty(device.Commands);
        Assert.True(_viewModel.IsLogToDeviceMode);
        Assert.Equal(DaqifiViewModel.ChannelsTabIndex, _viewModel.SelectedIndex);
    }
}
